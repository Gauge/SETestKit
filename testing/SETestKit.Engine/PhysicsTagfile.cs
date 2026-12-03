using System;
using System.Collections.Generic;
using System.Text;
using VRageMath;

namespace SETestKit.Testing
{
    /// <summary>Loads Havok binary tagfile collision shapes embedded in game models.</summary>
    public static unsafe partial class Physics
    {
        public static bool HkShapeLoader_LoadShapesListFromBuffer(int count, byte[] buffer, IntPtr shapeBuffer, out bool containsScene, out bool containsDestruction)
        {
            containsScene = false;
            containsDestruction = false;
            if (buffer == null || count < 12)
            {
                WriteBuffer<IntPtr>(shapeBuffer, ReadOnlySpan<IntPtr>.Empty);
                return false;
            }
            try
            {
                var reader = new TagfileReader(buffer, Math.Min(count, buffer.Length));
                List<IntPtr> loaded = reader.ReadShapes(out containsScene, out containsDestruction);
                WriteBuffer<IntPtr>(shapeBuffer, loaded.ToArray());
                return loaded.Count > 0;
            }
            catch
            {
                WriteBuffer<IntPtr>(shapeBuffer, ReadOnlySpan<IntPtr>.Empty);
                return false;
            }
        }

        sealed class TagfileReader
        {
            sealed class FieldInfo
            {
                public string Name;
                public int Type;
                public int TupleSize;
                public string ClassName;
            }

            sealed class TypeInfo
            {
                public string Name;
                public int Parent;
                public FieldInfo[] OwnFields;
                public FieldInfo[] AllFields;
            }

            readonly byte[] data;
            readonly int length;
            int position;
            readonly List<string> strings = new List<string> { null, "" };
            readonly List<TypeInfo> types = new List<TypeInfo> { null };
            readonly Dictionary<string, TypeInfo> typesByName = new Dictionary<string, TypeInfo>();
            readonly List<Dictionary<string, object>> objects = new List<Dictionary<string, object>> { null };

            public TagfileReader(byte[] data, int length)
            {
                this.data = data;
                this.length = length;
            }

            public List<IntPtr> ReadShapes(out bool hasScene, out bool hasDestruction)
            {
                hasScene = false;
                hasDestruction = false;
                var result = new List<IntPtr>();
                if (length < 12 || data[0] != 0x1E || data[1] != 0x0D || data[2] != 0xB0 || data[3] != 0xCA)
                    return result;

                position = 8;
                int fileTag = ReadInt();
                if (fileTag != 1)
                    return result;
                int version = ReadInt();
                ReadString();
                if (version >= 5)
                    position += 6;

                while (position < length)
                {
                    int tag = ReadInt();
                    if (tag == 2)
                        ReadType();
                    else if (tag == 4)
                    {
                        int typeId = ReadInt();
                        objects.Add(ReadStruct(types[typeId]));
                    }
                    else if (tag == 7)
                        break;
                    else
                        break;
                }

                if (objects.Count <= 1)
                    return result;

                var root = objects[1];
                object variantsValue;
                if (root.TryGetValue("namedVariants", out variantsValue) && variantsValue is List<Dictionary<string, object>> variants)
                {
                    var shapeCache = new Dictionary<int, IntPtr>();
                    for (int i = 0; i < variants.Count; i++)
                    {
                        var variant = variants[i];
                        string className = GetString(variant, "className");
                        if (className == "hkxScene")
                            hasScene = true;
                        else if (className != null && className.Contains("Destruction"))
                            hasDestruction = true;
                        else if (className == "hkpPhysicsData")
                        {
                            int dataIndex = GetInt(variant, "variant");
                            CollectPhysicsData(dataIndex, shapeCache, result);
                        }
                    }
                }
                return result;
            }

            void CollectPhysicsData(int dataIndex, Dictionary<int, IntPtr> cache, List<IntPtr> output)
            {
                if (dataIndex <= 0 || dataIndex >= objects.Count)
                    return;
                var physicsData = objects[dataIndex];
                var systems = GetIntList(physicsData, "systems");
                if (systems == null)
                    return;
                for (int s = 0; s < systems.Count; s++)
                {
                    int systemIndex = systems[s];
                    if (systemIndex <= 0 || systemIndex >= objects.Count)
                        continue;
                    var bodies = GetIntList(objects[systemIndex], "rigidBodies");
                    if (bodies == null)
                        continue;
                    for (int b = 0; b < bodies.Count; b++)
                    {
                        int bodyIndex = bodies[b];
                        if (bodyIndex <= 0 || bodyIndex >= objects.Count)
                            continue;
                        object collidableObject;
                        if (!objects[bodyIndex].TryGetValue("collidable", out collidableObject) || !(collidableObject is Dictionary<string, object> collidable))
                            continue;
                        int shapeIndex = GetInt(collidable, "shape");
                        IntPtr handle = BuildShape(shapeIndex, cache);
                        if (handle != IntPtr.Zero)
                            output.Add(handle);
                    }
                }
            }

            IntPtr BuildShape(int index, Dictionary<int, IntPtr> cache)
            {
                if (index <= 0 || index >= objects.Count)
                    return IntPtr.Zero;
                IntPtr existing;
                if (cache.TryGetValue(index, out existing))
                    return existing;
                var obj = objects[index];
                string kind = GetString(obj, "_type");
                IntPtr made = IntPtr.Zero;

                if (kind == "hkpBoxShape")
                {
                    Vector3 half = GetVector3(obj, "halfExtents");
                    float radius = GetFloat(obj, "radius", DefaultConvexRadius);
                    made = HkBoxShape_CreateWithConvexRadius(half, radius);
                }
                else if (kind == "hkpSphereShape")
                {
                    float radius = GetFloat(obj, "radius", 0.5f);
                    made = HkSphereShape_Create(radius);
                }
                else if (kind == "hkpCapsuleShape")
                {
                    Vector3 a = GetVector3(obj, "vertexA");
                    Vector3 b = GetVector3(obj, "vertexB");
                    float radius = GetFloat(obj, "radius", DefaultConvexRadius);
                    made = HkCapsuleShape_Create(a, b, radius);
                }
                else if (kind == "hkpCylinderShape")
                {
                    Vector3 a = GetVector3(obj, "vertexA");
                    Vector3 b = GetVector3(obj, "vertexB");
                    float cylinderRadius = GetFloat(obj, "cylRadius", 0.1f);
                    float radius = GetFloat(obj, "radius", DefaultConvexRadius);
                    made = HkCylinderShape_CreateWithConvexRadius(a, b, cylinderRadius, radius);
                }
                else if (kind == "hkpConvexVerticesShape")
                {
                    float radius = GetFloat(obj, "radius", DefaultConvexRadius);
                    int vertexCount = GetInt(obj, "numVertices");
                    object rotatedObject;
                    if (vertexCount > 0 && obj.TryGetValue("rotatedVertices", out rotatedObject) && rotatedObject is List<float[]> packed && packed.Count > 0)
                    {
                        var vertices = new Vector3[vertexCount];
                        for (int i = 0; i < vertexCount; i++)
                        {
                            int block = i / 4;
                            int lane = i % 4;
                            if (block < packed.Count && packed[block].Length >= 12)
                                vertices[i] = new Vector3(packed[block][lane], packed[block][4 + lane], packed[block][8 + lane]);
                        }
                        made = HkConvexVerticesShape_CreateWithRadius(vertices, vertices.Length, false, radius);
                    }
                    else
                    {
                        Vector3 half = GetVector3(obj, "aabbHalfExtents");
                        Vector3 center = GetVector3(obj, "aabbCenter");
                        IntPtr box = HkBoxShape_CreateWithConvexRadius(half, radius);
                        made = center.LengthSquared() > 1e-8f ? HkConvexTranslateShape_CreateWithChild(box, center, 0) : box;
                    }
                }
                else if (kind == "hkpConvexTranslateShape")
                {
                    int childIndex = GetSingleChild(obj, "childShape");
                    IntPtr child = BuildShape(childIndex, cache);
                    if (child != IntPtr.Zero)
                        made = HkConvexTranslateShape_CreateWithChild(child, GetVector3(obj, "translation"), 0);
                }
                else if (kind == "hkpConvexTransformShape")
                {
                    int childIndex = GetSingleChild(obj, "childShape");
                    IntPtr child = BuildShape(childIndex, cache);
                    if (child != IntPtr.Zero)
                    {
                        float[] raw = GetFloatArray(obj, "transform");
                        if (raw != null && raw.Length >= 12)
                        {
                            Vector3 translation = new Vector3(raw[0], raw[1], raw[2]);
                            Quaternion rotation = new Quaternion(raw[4], raw[5], raw[6], raw[7]);
                            Vector3 scale = new Vector3(raw[8], raw[9], raw[10]);
                            if (scale == Vector3.Zero)
                                scale = Vector3.One;
                            if (rotation.LengthSquared() < 1e-6f)
                                rotation = Quaternion.Identity;
                            made = HkConvexTransformShape_CreateTranslated(child, translation, rotation, scale, 0);
                        }
                        else
                        {
                            made = child;
                        }
                    }
                }
                else if (kind == "hkpTransformShape")
                {
                    int childIndex = GetSingleChild(obj, "childShape");
                    IntPtr child = BuildShape(childIndex, cache);
                    if (child != IntPtr.Zero)
                    {
                        float[] raw = GetFloatArray(obj, "transform");
                        Matrix transform = raw != null && raw.Length >= 16 ? MatrixFromColumnFloats(raw) : Matrix.Identity;
                        made = HkTransformShape_Create(child, transform);
                    }
                }
                else if (kind == "hkpListShape")
                {
                    object childInfoObject;
                    if (obj.TryGetValue("childInfo", out childInfoObject) && childInfoObject is List<Dictionary<string, object>> entries)
                    {
                        var children = new List<IntPtr>();
                        for (int i = 0; i < entries.Count; i++)
                        {
                            IntPtr child = BuildShape(GetInt(entries[i], "shape"), cache);
                            if (child != IntPtr.Zero)
                                children.Add(child);
                        }
                        if (children.Count > 0)
                        {
                            IntPtr[] array = children.ToArray();
                            fixed (IntPtr* pointer = array)
                                made = HkListShape_Create((IntPtr)pointer, array.Length, 0);
                        }
                    }
                }
                else if (kind == "hkpMoppBvTreeShape")
                {
                    int childIndex = GetSingleChild(obj, "child");
                    IntPtr child = BuildShape(childIndex, cache);
                    if (child != IntPtr.Zero)
                        made = HkMoppBvTreeShape_Create(child);
                }

                cache[index] = made;
                return made;
            }

            static Matrix MatrixFromColumnFloats(float[] v)
            {
                return new Matrix(
                    v[0], v[1], v[2], 0,
                    v[4], v[5], v[6], 0,
                    v[8], v[9], v[10], 0,
                    v[12], v[13], v[14], 1);
            }

            static int GetSingleChild(Dictionary<string, object> obj, string field)
            {
                object value;
                if (obj.TryGetValue(field, out value) && value is Dictionary<string, object> container)
                    return GetInt(container, "childShape");
                return 0;
            }

            static string GetString(Dictionary<string, object> obj, string name)
            {
                object value;
                return obj.TryGetValue(name, out value) ? value as string : null;
            }

            static int GetInt(Dictionary<string, object> obj, string name)
            {
                object value;
                return obj.TryGetValue(name, out value) && value is int number ? number : 0;
            }

            static float GetFloat(Dictionary<string, object> obj, string name, float fallback)
            {
                object value;
                return obj.TryGetValue(name, out value) && value is float number ? number : fallback;
            }

            static float[] GetFloatArray(Dictionary<string, object> obj, string name)
            {
                object value;
                return obj.TryGetValue(name, out value) ? value as float[] : null;
            }

            static Vector3 GetVector3(Dictionary<string, object> obj, string name)
            {
                float[] raw = GetFloatArray(obj, name);
                return raw != null && raw.Length >= 3 ? new Vector3(raw[0], raw[1], raw[2]) : Vector3.Zero;
            }

            static List<int> GetIntList(Dictionary<string, object> obj, string name)
            {
                object value;
                return obj.TryGetValue(name, out value) ? value as List<int> : null;
            }

            int ReadInt()
            {
                byte first = data[position++];
                bool negative = (first & 1) != 0;
                int value = (first >> 1) & 0x3F;
                int shift = 6;
                byte current = first;
                while ((current & 0x80) != 0)
                {
                    current = data[position++];
                    value |= (current & 0x7F) << shift;
                    shift += 7;
                }
                return negative ? -value : value;
            }

            string ReadString()
            {
                int count = ReadInt();
                if (count <= 0)
                    return strings[-count];
                string text = Encoding.UTF8.GetString(data, position, count);
                position += count;
                strings.Add(text);
                return text;
            }

            float ReadFloat()
            {
                float value = BitConverter.ToSingle(data, position);
                position += 4;
                return value;
            }

            float[] ReadFloats(int count)
            {
                var values = new float[count];
                for (int i = 0; i < count; i++)
                    values[i] = ReadFloat();
                return values;
            }

            byte[] ReadMask(int fieldCount)
            {
                int byteCount = (fieldCount + 7) >> 3;
                var mask = new byte[byteCount];
                Buffer.BlockCopy(data, position, mask, 0, byteCount);
                position += byteCount;
                return mask;
            }

            static bool MaskBit(byte[] mask, int index)
            {
                return (mask[index >> 3] & (1 << (index & 7))) != 0;
            }

            void ReadType()
            {
                string name = ReadString();
                ReadInt(); // type version
                int parent = ReadInt();
                int fieldCount = ReadInt();
                var own = new FieldInfo[fieldCount];
                for (int i = 0; i < fieldCount; i++)
                {
                    string fieldName = ReadString();
                    int fieldType = ReadInt();
                    int tupleSize = (fieldType & 0x20) != 0 ? ReadInt() : 0;
                    int baseType = fieldType & 0x0F;
                    string className = baseType == 8 || baseType == 9 ? ReadString() : null;
                    own[i] = new FieldInfo { Name = fieldName, Type = fieldType, TupleSize = tupleSize, ClassName = className };
                }
                var all = new List<FieldInfo>();
                if (parent > 0 && parent < types.Count)
                    all.AddRange(types[parent].AllFields);
                all.AddRange(own);
                var info = new TypeInfo { Name = name, Parent = parent, OwnFields = own, AllFields = all.ToArray() };
                types.Add(info);
                typesByName[name] = info;
            }

            Dictionary<string, object> ReadStruct(TypeInfo type)
            {
                var fields = type.AllFields;
                byte[] mask = ReadMask(fields.Length);
                var result = new Dictionary<string, object> { ["_type"] = type.Name };
                for (int i = 0; i < fields.Length; i++)
                    if (MaskBit(mask, i))
                        result[fields[i].Name] = ReadValue(fields[i].Type, fields[i].ClassName, fields[i].TupleSize);
                return result;
            }

            List<Dictionary<string, object>> ReadStructArray(TypeInfo type, int count)
            {
                var items = new List<Dictionary<string, object>>(count);
                for (int i = 0; i < count; i++)
                    items.Add(new Dictionary<string, object> { ["_type"] = type.Name });
                if (count == 0)
                    return items;
                var fields = type.AllFields;
                byte[] mask = ReadMask(fields.Length);
                for (int i = 0; i < fields.Length; i++)
                {
                    if (!MaskBit(mask, i))
                        continue;
                    var values = ReadFieldArray(fields[i], count);
                    for (int c = 0; c < count; c++)
                        items[c][fields[i].Name] = values[c];
                }
                return items;
            }

            List<object> ReadFieldArray(FieldInfo field, int count)
            {
                int type = field.Type;
                var list = new List<object>(count);
                if ((type & 0x30) != 0)
                {
                    for (int i = 0; i < count; i++)
                        list.Add(ReadValue(type, field.ClassName, field.TupleSize));
                    return list;
                }
                int baseType = type & 0x0F;
                if (baseType == 1)
                {
                    for (int i = 0; i < count; i++)
                        list.Add(data[position++]);
                }
                else if (baseType == 2)
                {
                    if (count > 0)
                        ReadInt();
                    for (int i = 0; i < count; i++)
                        list.Add(ReadInt());
                }
                else if (baseType == 3)
                {
                    for (int i = 0; i < count; i++)
                        list.Add(ReadFloat());
                }
                else if (baseType >= 4 && baseType <= 7)
                {
                    int floats = baseType == 4 ? (count > 0 ? ReadInt() : 4) : (baseType - 3) * 4;
                    for (int i = 0; i < count; i++)
                        list.Add(ReadFloats(floats));
                }
                else if (baseType == 8)
                {
                    for (int i = 0; i < count; i++)
                        list.Add(ReadInt());
                }
                else if (baseType == 9)
                {
                    var structs = ReadStructArray(typesByName[field.ClassName], count);
                    for (int i = 0; i < count; i++)
                        list.Add(structs[i]);
                }
                else if (baseType == 10)
                {
                    for (int i = 0; i < count; i++)
                        list.Add(ReadString());
                }
                return list;
            }

            List<int> ReadIntArray(int count)
            {
                var list = new List<int>(count);
                if (count == 0)
                    return list;
                ReadInt();
                for (int i = 0; i < count; i++)
                    list.Add(ReadInt());
                return list;
            }

            List<float[]> ReadVectorArray(int baseType, int count)
            {
                var list = new List<float[]>(count);
                if (count == 0)
                    return list;
                int floats = baseType == 4 ? ReadInt() : (baseType - 3) * 4;
                for (int i = 0; i < count; i++)
                    list.Add(ReadFloats(floats));
                return list;
            }

            object ReadValue(int type, string className, int tupleSize)
            {
                int baseType = type & 0x0F;
                bool isArray = (type & 0x10) != 0;
                bool isTuple = (type & 0x20) != 0;

                if (isArray)
                {
                    int count = ReadInt();
                    if (isTuple)
                    {
                        var outer = new List<object>(count);
                        for (int i = 0; i < count; i++)
                            outer.Add(ReadValue(baseType | 0x20, className, tupleSize));
                        return outer;
                    }
                    if (baseType == 1)
                    {
                        var bytes = new byte[count];
                        Buffer.BlockCopy(data, position, bytes, 0, count);
                        position += count;
                        return bytes;
                    }
                    if (baseType == 2)
                        return ReadIntArray(count);
                    if (baseType == 3)
                        return ReadFloats(count);
                    if (baseType >= 4 && baseType <= 7)
                        return ReadVectorArray(baseType, count);
                    if (baseType == 8)
                    {
                        var refs = new List<int>(count);
                        for (int i = 0; i < count; i++)
                            refs.Add(ReadInt());
                        return refs;
                    }
                    if (baseType == 9)
                        return ReadStructArray(typesByName[className], count);
                    if (baseType == 10)
                    {
                        var texts = new List<string>(count);
                        for (int i = 0; i < count; i++)
                            texts.Add(ReadString());
                        return texts;
                    }
                    return null;
                }

                if (isTuple)
                {
                    if (baseType == 9)
                        return ReadStructArray(typesByName[className], tupleSize);
                    if (baseType == 1)
                    {
                        var bytes = new byte[tupleSize];
                        Buffer.BlockCopy(data, position, bytes, 0, tupleSize);
                        position += tupleSize;
                        return bytes;
                    }
                    if (baseType == 2)
                        return ReadIntArray(tupleSize);
                    if (baseType >= 4 && baseType <= 7)
                        return ReadVectorArray(baseType, tupleSize);
                    var items = new List<object>(tupleSize);
                    for (int i = 0; i < tupleSize; i++)
                        items.Add(ReadValue(baseType, className, 0));
                    return items;
                }

                if (baseType == 1)
                    return data[position++];
                if (baseType == 2)
                    return ReadInt();
                if (baseType == 3)
                    return ReadFloat();
                if (baseType >= 4 && baseType <= 7)
                    return ReadFloats((baseType - 3) * 4);
                if (baseType == 8)
                    return ReadInt();
                if (baseType == 9)
                    return ReadStruct(typesByName[className]);
                if (baseType == 10)
                    return ReadString();
                return null;
            }
        }
    }
}
