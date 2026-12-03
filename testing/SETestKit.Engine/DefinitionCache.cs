using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using Sandbox.Definitions;
using VRage.FileSystem;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.Utils;

namespace SETestKit.Testing
{
    /// <summary>
    /// Caches the base game's deserialized definition builders in the temporary folder, keyed by the game's version,
    /// binaries, and data files, so later starts skip parsing the game's XML and prefab files.
    /// </summary>
    internal static class DefinitionCache
    {
        const int FormatVersion = 1;

        static string cachePath;
        static bool loadedFromDisk;
        static bool savedToDisk;

        internal static MyObjectBuilder_ScenarioDefinitions BaseScenarios;

        internal static void TryLoad(MyDefinitionManager manager)
        {
            if (loadedFromDisk || manager.m_preloadedDefinitionBuilders.Count > 0)
                return;
            string path = CacheFile();
            if (!File.Exists(path))
                return;
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                using (var stream = new MemoryStream(bytes, false))
                {
                    var reader = new GraphReader(stream);
                    if (reader.ReadInt32() != FormatVersion)
                        return;
                    int count = reader.ReadInt32();
                    string content = MyFileSystem.ContentPath;
                    TypePlan definitionsPlan = GetPlan(typeof(MyObjectBuilder_Definitions));
                    var loaded = new List<KeyValuePair<string, MyObjectBuilder_Definitions>>(count);
                    for (int i = 0; i < count; i++)
                    {
                        string relative = reader.ReadStringEntry();
                        var builder = (MyObjectBuilder_Definitions)reader.ReadValue(definitionsPlan);
                        loaded.Add(new KeyValuePair<string, MyObjectBuilder_Definitions>(Path.Combine(content, relative), builder));
                    }
                    var scenarios = (MyObjectBuilder_ScenarioDefinitions)reader.ReadValue(GetPlan(typeof(MyObjectBuilder_ScenarioDefinitions)));
                    foreach (var pair in loaded)
                        manager.m_preloadedDefinitionBuilders.TryAdd(pair.Key, pair.Value);
                    BaseScenarios = scenarios;
                    loadedFromDisk = true;
                    savedToDisk = true;
                }
            }
            catch (Exception error)
            {
                MyLog.Default.WriteLine("DefinitionCache.TryLoad: " + error);
                manager.m_preloadedDefinitionBuilders.Clear();
                BaseScenarios = null;
            }
        }

        internal static void TrySave(MyDefinitionManager manager)
        {
            if (savedToDisk || manager.m_preloadedDefinitionBuilders.Count == 0)
                return;
            savedToDisk = true;
            string path = CacheFile();
            if (File.Exists(path))
                return;
            string folder = Path.GetDirectoryName(path);
            Directory.CreateDirectory(folder);
            string temporary = path + "." + Environment.ProcessId;
            try
            {
                string content = MyFileSystem.ContentPath;
                var entries = manager.m_preloadedDefinitionBuilders
                    .Select(pair => new KeyValuePair<string, MyObjectBuilder_Definitions>(Path.GetRelativePath(content, pair.Key), pair.Value))
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToList();

                using (var stream = new MemoryStream(4 << 20))
                {
                    var writer = new GraphWriter();
                    TypePlan definitionsPlan = GetPlan(typeof(MyObjectBuilder_Definitions));
                    writer.WriteInt32(FormatVersion);
                    writer.WriteInt32(entries.Count);
                    foreach (var pair in entries)
                    {
                        writer.WriteStringEntry(pair.Key);
                        writer.WriteValue(pair.Value, definitionsPlan);
                    }
                    writer.WriteValue(BaseScenarios, GetPlan(typeof(MyObjectBuilder_ScenarioDefinitions)));
                    writer.SaveTo(stream);
                    File.WriteAllBytes(temporary, stream.ToArray());
                }
                try { File.Move(temporary, path); }
                catch (IOException) { TryDelete(temporary); }
            }
            catch (Exception error)
            {
                MyLog.Default.WriteLine("DefinitionCache.TrySave: " + error);
                TryDelete(temporary);
            }
        }

        static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
        }

        static string CacheFile()
        {
            if (cachePath != null)
                return cachePath;
            using (var sha = SHA256.Create())
            {
                var buffer = new StringBuilder(16384);
                buffer.Append(FormatVersion).Append('|').Append(MyFinalBuildConstants.APP_VERSION.Version).Append('\n');
                foreach (string binary in new[] { "Sandbox.Game.dll", "VRage.Game.dll", "SpaceEngineers.Game.dll", "SpaceEngineers.ObjectBuilders.dll" })
                    AppendFileStamp(buffer, Path.Combine(Natives.Game, binary));

                string content = MyFileSystem.ContentPath;
                string data = Path.Combine(content, "Data");
                var files = new List<string>();
                if (Directory.Exists(data))
                    files.AddRange(Directory.EnumerateFiles(data, "*.sbc", SearchOption.AllDirectories));
                string scenarios = Path.Combine(data, "Scenarios.sbx");
                if (File.Exists(scenarios))
                    files.Add(scenarios);
                string platformData = Path.Combine(content, "DataPlatform");
                if (Directory.Exists(platformData))
                    files.AddRange(Directory.EnumerateFiles(platformData, "*.sbc", SearchOption.AllDirectories));
                files.Sort(StringComparer.Ordinal);
                foreach (string file in files)
                {
                    var info = new FileInfo(file);
                    buffer.Append(Path.GetRelativePath(content, file)).Append('|')
                        .Append(info.Length).Append('|')
                        .Append(info.LastWriteTimeUtc.Ticks).Append('\n');
                }
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(buffer.ToString()));
                string stamp = BitConverter.ToString(hash, 0, 8).Replace("-", "").ToLowerInvariant();
                cachePath = Path.Combine(Path.GetTempPath(), "setk-engine-" + Environment.UserName, "definitions-" + stamp + ".bin");
            }
            return cachePath;
        }

        static void AppendFileStamp(StringBuilder buffer, string file)
        {
            if (!File.Exists(file))
                return;
            var info = new FileInfo(file);
            buffer.Append(Path.GetFileName(file)).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
        }

        enum Kind : byte
        {
            Boolean,
            Byte,
            SByte,
            Int16,
            UInt16,
            Int32,
            UInt32,
            Int64,
            UInt64,
            Single,
            Double,
            Decimal,
            Char,
            String,
            Enum,
            TypeRef,
            StringHash,
            StringId,
            ObjectBuilderType,
            DateTime,
            TimeSpan,
            Guid,
            Nullable,
            Array,
            List,
            Dictionary,
            HashSet,
            XmlNode,
            Object,
        }

        sealed class TypePlan
        {
            internal readonly Type Type;
            internal readonly Kind Kind;
            internal readonly Type ElementType;
            internal readonly Type KeyType;
            internal readonly Type ValueType;
            internal readonly Type UnderlyingEnumType;
            internal readonly FieldEntry[] Fields;
            internal readonly bool ExactGenericCollection;
            internal readonly bool IsValueType;
            internal readonly bool IsSealed;

            TypePlan elementPlan;
            TypePlan keyPlan;
            TypePlan valuePlan;
            TypePlan enumPlan;

            internal TypePlan Element => elementPlan ?? (elementPlan = GetPlan(ElementType));
            internal TypePlan Key => keyPlan ?? (keyPlan = GetPlan(KeyType));
            internal TypePlan Value => valuePlan ?? (valuePlan = GetPlan(ValueType));
            internal TypePlan UnderlyingEnum => enumPlan ?? (enumPlan = GetPlan(UnderlyingEnumType));

            internal TypePlan(Type type)
            {
                Type = type;
                IsValueType = type.IsValueType;
                IsSealed = type.IsSealed;
                if (type == typeof(bool)) Kind = Kind.Boolean;
                else if (type == typeof(byte)) Kind = Kind.Byte;
                else if (type == typeof(sbyte)) Kind = Kind.SByte;
                else if (type == typeof(short)) Kind = Kind.Int16;
                else if (type == typeof(ushort)) Kind = Kind.UInt16;
                else if (type == typeof(int)) Kind = Kind.Int32;
                else if (type == typeof(uint)) Kind = Kind.UInt32;
                else if (type == typeof(long)) Kind = Kind.Int64;
                else if (type == typeof(ulong)) Kind = Kind.UInt64;
                else if (type == typeof(float)) Kind = Kind.Single;
                else if (type == typeof(double)) Kind = Kind.Double;
                else if (type == typeof(decimal)) Kind = Kind.Decimal;
                else if (type == typeof(char)) Kind = Kind.Char;
                else if (type == typeof(string)) Kind = Kind.String;
                else if (type.IsEnum)
                {
                    Kind = Kind.Enum;
                    UnderlyingEnumType = Enum.GetUnderlyingType(type);
                }
                else if (typeof(Type).IsAssignableFrom(type)) Kind = Kind.TypeRef;
                else if (type == typeof(MyStringHash)) Kind = Kind.StringHash;
                else if (type == typeof(MyStringId)) Kind = Kind.StringId;
                else if (type == typeof(MyObjectBuilderType)) Kind = Kind.ObjectBuilderType;
                else if (type == typeof(DateTime)) Kind = Kind.DateTime;
                else if (type == typeof(TimeSpan)) Kind = Kind.TimeSpan;
                else if (type == typeof(Guid)) Kind = Kind.Guid;
                else if (Nullable.GetUnderlyingType(type) != null)
                {
                    Kind = Kind.Nullable;
                    ElementType = Nullable.GetUnderlyingType(type);
                }
                else if (type.IsArray)
                {
                    Kind = Kind.Array;
                    ElementType = type.GetElementType();
                }
                else if (IsGenericBase(type, typeof(List<>), out Type listBase))
                {
                    Kind = Kind.List;
                    ElementType = listBase.GetGenericArguments()[0];
                    ExactGenericCollection = type == listBase;
                    if (!ExactGenericCollection)
                        Fields = CollectFields(type, listBase);
                }
                else if (IsGenericBase(type, typeof(Dictionary<,>), out Type dictBase))
                {
                    Kind = Kind.Dictionary;
                    KeyType = dictBase.GetGenericArguments()[0];
                    ValueType = dictBase.GetGenericArguments()[1];
                    ExactGenericCollection = type == dictBase;
                    if (!ExactGenericCollection)
                        Fields = CollectFields(type, dictBase);
                }
                else if (IsGenericBase(type, typeof(HashSet<>), out Type setBase))
                {
                    Kind = Kind.HashSet;
                    ElementType = setBase.GetGenericArguments()[0];
                    ExactGenericCollection = type == setBase;
                    if (!ExactGenericCollection)
                        Fields = CollectFields(type, setBase);
                }
                else if (typeof(XmlNode).IsAssignableFrom(type)) Kind = Kind.XmlNode;
                else
                {
                    Kind = Kind.Object;
                    Fields = CollectFields(type, typeof(object));
                }
            }
        }

        sealed class FieldEntry
        {
            internal readonly FieldInfo Field;
            internal TypePlan Plan;

            internal FieldEntry(FieldInfo field)
            {
                Field = field;
            }
        }

        static readonly ConcurrentDictionary<Type, TypePlan> Plans = new ConcurrentDictionary<Type, TypePlan>();

        static TypePlan GetPlan(Type type)
        {
            return Plans.GetOrAdd(type, t => new TypePlan(t));
        }

        static bool IsGenericBase(Type type, Type openGeneric, out Type matched)
        {
            for (Type current = type; current != null && current != typeof(object); current = current.BaseType)
            {
                if (current.IsGenericType && current.GetGenericTypeDefinition() == openGeneric)
                {
                    matched = current;
                    return true;
                }
            }
            matched = null;
            return false;
        }

        static FieldEntry[] CollectFields(Type type, Type stopAt)
        {
            var chain = new List<Type>();
            for (Type current = type; current != null && current != stopAt; current = current.BaseType)
                chain.Add(current);
            chain.Reverse();
            var list = new List<FieldEntry>();
            foreach (Type layer in chain)
            {
                var fields = layer.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                Array.Sort(fields, (a, b) => string.CompareOrdinal(a.Name, b.Name));
                foreach (FieldInfo field in fields)
                {
                    if (field.FieldType.IsPointer || field.FieldType == typeof(IntPtr) || field.FieldType == typeof(UIntPtr))
                        continue;
                    list.Add(new FieldEntry(field));
                }
            }
            return list.ToArray();
        }

        static bool IsDefault(object value, Kind kind)
        {
            if (value == null)
                return true;
            switch (kind)
            {
                case Kind.Boolean: return !(bool)value;
                case Kind.Byte: return (byte)value == 0;
                case Kind.SByte: return (sbyte)value == 0;
                case Kind.Int16: return (short)value == 0;
                case Kind.UInt16: return (ushort)value == 0;
                case Kind.Int32: return (int)value == 0;
                case Kind.UInt32: return (uint)value == 0;
                case Kind.Int64: return (long)value == 0;
                case Kind.UInt64: return (ulong)value == 0;
                case Kind.Single: return BitConverter.SingleToInt32Bits((float)value) == 0;
                case Kind.Double: return BitConverter.DoubleToInt64Bits((double)value) == 0;
                case Kind.Decimal: return (decimal)value == 0m;
                case Kind.Char: return (char)value == '\0';
                case Kind.StringHash: return ((MyStringHash)value) == MyStringHash.NullOrEmpty;
                case Kind.StringId: return ((MyStringId)value) == MyStringId.NullOrEmpty;
                case Kind.ObjectBuilderType: return ((MyObjectBuilderType)value).IsNull;
                case Kind.DateTime: return ((DateTime)value).ToBinary() == 0;
                case Kind.TimeSpan: return ((TimeSpan)value).Ticks == 0;
                case Kind.Guid: return ((Guid)value) == Guid.Empty;
                case Kind.Enum: return Convert.ToInt64(value) == 0;
                default: return false;
            }
        }

        static byte ComparerTag(object comparer)
        {
            if (comparer == null) return 0;
            if (ReferenceEquals(comparer, StringComparer.Ordinal)) return 1;
            if (ReferenceEquals(comparer, StringComparer.OrdinalIgnoreCase)) return 2;
            if (ReferenceEquals(comparer, StringComparer.InvariantCulture)) return 3;
            if (ReferenceEquals(comparer, StringComparer.InvariantCultureIgnoreCase)) return 4;
            if (ReferenceEquals(comparer, StringComparer.CurrentCulture)) return 5;
            if (ReferenceEquals(comparer, StringComparer.CurrentCultureIgnoreCase)) return 6;
            return 0;
        }

        static object ComparerFromTag(byte tag)
        {
            switch (tag)
            {
                case 1: return StringComparer.Ordinal;
                case 2: return StringComparer.OrdinalIgnoreCase;
                case 3: return StringComparer.InvariantCulture;
                case 4: return StringComparer.InvariantCultureIgnoreCase;
                case 5: return StringComparer.CurrentCulture;
                case 6: return StringComparer.CurrentCultureIgnoreCase;
                default: return null;
            }
        }

        sealed class GraphWriter
        {
            readonly MemoryStream body = new MemoryStream(4 << 20);
            readonly BinaryWriter writer;
            readonly List<string> strings = new List<string>();
            readonly Dictionary<string, int> stringIds = new Dictionary<string, int>(StringComparer.Ordinal);
            readonly List<Type> types = new List<Type>();
            readonly Dictionary<Type, int> typeIds = new Dictionary<Type, int>();

            internal GraphWriter()
            {
                writer = new BinaryWriter(body, Encoding.UTF8, true);
            }

            internal void WriteInt32(int value) { writer.Write(value); }

            int StringId(string text)
            {
                if (text == null)
                    return 0;
                int id;
                if (!stringIds.TryGetValue(text, out id))
                {
                    id = strings.Count + 1;
                    strings.Add(text);
                    stringIds[text] = id;
                }
                return id;
            }

            int TypeId(Type type)
            {
                if (type == null)
                    return 0;
                int id;
                if (!typeIds.TryGetValue(type, out id))
                {
                    id = types.Count + 1;
                    types.Add(type);
                    typeIds[type] = id;
                }
                return id;
            }

            internal void WriteStringEntry(string text) { writer.Write7BitEncodedInt(StringId(text)); }

            internal void WriteValue(object value, TypePlan plan)
            {
                if (plan.Kind == Kind.Nullable)
                {
                    if (value == null)
                    {
                        writer.Write((byte)0);
                        return;
                    }
                    writer.Write((byte)1);
                    WriteKnown(value, plan.Element);
                    return;
                }
                if (plan.IsValueType)
                {
                    WriteKnown(value, plan);
                    return;
                }
                if (value == null)
                {
                    writer.Write7BitEncodedInt(0);
                    return;
                }
                if (plan.Kind == Kind.String)
                {
                    writer.Write7BitEncodedInt(StringId((string)value));
                    return;
                }
                if (plan.Kind == Kind.TypeRef)
                {
                    writer.Write7BitEncodedInt(TypeId((Type)value));
                    return;
                }
                Type actual = value.GetType();
                if (plan.IsSealed)
                {
                    writer.Write((byte)1);
                    WriteKnown(value, plan);
                }
                else
                {
                    writer.Write7BitEncodedInt(TypeId(actual));
                    WriteKnown(value, actual == plan.Type ? plan : GetPlan(actual));
                }
            }

            void WriteKnown(object value, TypePlan plan)
            {
                switch (plan.Kind)
                {
                    case Kind.Boolean: writer.Write((bool)value); break;
                    case Kind.Byte: writer.Write((byte)value); break;
                    case Kind.SByte: writer.Write((sbyte)value); break;
                    case Kind.Int16: writer.Write((short)value); break;
                    case Kind.UInt16: writer.Write((ushort)value); break;
                    case Kind.Int32: writer.Write((int)value); break;
                    case Kind.UInt32: writer.Write((uint)value); break;
                    case Kind.Int64: writer.Write((long)value); break;
                    case Kind.UInt64: writer.Write((ulong)value); break;
                    case Kind.Single: writer.Write((float)value); break;
                    case Kind.Double: writer.Write((double)value); break;
                    case Kind.Decimal: writer.Write((decimal)value); break;
                    case Kind.Char: writer.Write((char)value); break;
                    case Kind.String: writer.Write7BitEncodedInt(StringId((string)value)); break;
                    case Kind.Enum: WriteKnown(Convert.ChangeType(value, plan.UnderlyingEnumType), plan.UnderlyingEnum); break;
                    case Kind.TypeRef: writer.Write7BitEncodedInt(TypeId((Type)value)); break;
                    case Kind.StringHash: writer.Write7BitEncodedInt(StringId(((MyStringHash)value).String)); break;
                    case Kind.StringId: writer.Write7BitEncodedInt(StringId(((MyStringId)value).String)); break;
                    case Kind.ObjectBuilderType: writer.Write7BitEncodedInt(TypeId((Type)(MyObjectBuilderType)value)); break;
                    case Kind.DateTime: writer.Write(((DateTime)value).ToBinary()); break;
                    case Kind.TimeSpan: writer.Write(((TimeSpan)value).Ticks); break;
                    case Kind.Guid: writer.Write(((Guid)value).ToByteArray()); break;
                    case Kind.Array: WriteArray((Array)value, plan); break;
                    case Kind.List: WriteList((IList)value, plan); break;
                    case Kind.Dictionary: WriteDictionary((IDictionary)value, plan); break;
                    case Kind.HashSet: WriteHashSet((IEnumerable)value, plan); break;
                    case Kind.XmlNode: writer.Write7BitEncodedInt(StringId(((XmlNode)value).OuterXml)); break;
                    case Kind.Object: WriteFields(value, plan.Fields); break;
                }
            }

            void WriteArray(Array array, TypePlan plan)
            {
                int rank = array.Rank;
                writer.Write((byte)rank);
                for (int d = 0; d < rank; d++)
                    writer.Write7BitEncodedInt(array.GetLength(d));
                if (rank == 1 && plan.ElementType == typeof(byte))
                {
                    writer.Write((byte[])array);
                    return;
                }
                if (rank == 1 && plan.ElementType == typeof(int))
                {
                    var items = (int[])array;
                    for (int i = 0; i < items.Length; i++)
                        writer.Write(items[i]);
                    return;
                }
                if (rank == 1 && plan.ElementType == typeof(float))
                {
                    var items = (float[])array;
                    for (int i = 0; i < items.Length; i++)
                        writer.Write(items[i]);
                    return;
                }
                if (rank == 1 && plan.ElementType == typeof(string))
                {
                    var items = (string[])array;
                    for (int i = 0; i < items.Length; i++)
                        writer.Write7BitEncodedInt(StringId(items[i]));
                    return;
                }
                TypePlan element = plan.Element;
                foreach (object item in array)
                    WriteValue(item, element);
            }

            void WriteList(IList list, TypePlan plan)
            {
                TypePlan element = plan.Element;
                writer.Write7BitEncodedInt(list.Count);
                for (int i = 0; i < list.Count; i++)
                    WriteValue(list[i], element);
                if (!plan.ExactGenericCollection)
                    WriteFields(list, plan.Fields);
            }

            void WriteDictionary(IDictionary dictionary, TypePlan plan)
            {
                TypePlan keyPlan = plan.Key;
                TypePlan valuePlan = plan.Value;
                PropertyInfo comparerProperty = dictionary.GetType().GetProperty("Comparer");
                writer.Write(ComparerTag(comparerProperty?.GetValue(dictionary)));
                writer.Write7BitEncodedInt(dictionary.Count);
                foreach (DictionaryEntry entry in dictionary)
                {
                    WriteValue(entry.Key, keyPlan);
                    WriteValue(entry.Value, valuePlan);
                }
                if (!plan.ExactGenericCollection)
                    WriteFields(dictionary, plan.Fields);
            }

            void WriteHashSet(IEnumerable set, TypePlan plan)
            {
                TypePlan element = plan.Element;
                PropertyInfo comparerProperty = set.GetType().GetProperty("Comparer");
                writer.Write(ComparerTag(comparerProperty?.GetValue(set)));
                var items = new List<object>();
                foreach (object item in set)
                    items.Add(item);
                writer.Write7BitEncodedInt(items.Count);
                for (int i = 0; i < items.Count; i++)
                    WriteValue(items[i], element);
                if (!plan.ExactGenericCollection)
                    WriteFields(set, plan.Fields);
            }

            void WriteFields(object instance, FieldEntry[] fields)
            {
                for (int i = 0; i < fields.Length; i++)
                {
                    FieldEntry entry = fields[i];
                    TypePlan fieldPlan = entry.Plan ?? (entry.Plan = GetPlan(entry.Field.FieldType));
                    object fieldValue = entry.Field.GetValue(instance);
                    if (IsDefault(fieldValue, fieldPlan.Kind))
                        continue;
                    writer.Write7BitEncodedInt(i + 1);
                    WriteValue(fieldValue, fieldPlan);
                }
                writer.Write7BitEncodedInt(0);
            }

            internal void SaveTo(Stream output)
            {
                writer.Flush();
                using (var header = new BinaryWriter(output, Encoding.UTF8, true))
                {
                    header.Write7BitEncodedInt(strings.Count);
                    for (int i = 0; i < strings.Count; i++)
                        header.Write(strings[i]);
                    header.Write7BitEncodedInt(types.Count);
                    for (int i = 0; i < types.Count; i++)
                        header.Write(types[i].AssemblyQualifiedName);
                    header.Flush();
                }
                body.Position = 0;
                body.CopyTo(output);
            }
        }

        sealed class GraphReader
        {
            readonly BinaryReader reader;
            readonly string[] strings;
            readonly Type[] types;
            readonly TypePlan[] plans;

            internal GraphReader(Stream input)
            {
                reader = new BinaryReader(input, Encoding.UTF8, true);
                int stringCount = reader.Read7BitEncodedInt();
                strings = new string[stringCount + 1];
                for (int i = 1; i <= stringCount; i++)
                    strings[i] = reader.ReadString();

                int typeCount = reader.Read7BitEncodedInt();
                types = new Type[typeCount + 1];
                plans = new TypePlan[typeCount + 1];
                for (int i = 1; i <= typeCount; i++)
                {
                    string name = reader.ReadString();
                    Type resolved = Type.GetType(name, assemblyName => Assembly.Load(assemblyName), null, true);
                    types[i] = resolved;
                    plans[i] = GetPlan(resolved);
                }
            }

            internal int ReadInt32() { return reader.ReadInt32(); }
            internal string ReadStringEntry() { return strings[reader.Read7BitEncodedInt()]; }

            internal object ReadValue(TypePlan plan)
            {
                if (plan.Kind == Kind.Nullable)
                    return reader.ReadByte() == 0 ? null : ReadKnown(plan.Element);
                if (plan.IsValueType)
                    return ReadKnown(plan);
                if (plan.Kind == Kind.String)
                    return strings[reader.Read7BitEncodedInt()];
                if (plan.Kind == Kind.TypeRef)
                    return types[reader.Read7BitEncodedInt()];
                if (plan.IsSealed)
                    return reader.ReadByte() == 0 ? null : ReadKnown(plan);
                int typeId = reader.Read7BitEncodedInt();
                return typeId == 0 ? null : ReadKnown(plans[typeId]);
            }

            object ReadKnown(TypePlan plan)
            {
                switch (plan.Kind)
                {
                    case Kind.Boolean: return reader.ReadBoolean();
                    case Kind.Byte: return reader.ReadByte();
                    case Kind.SByte: return reader.ReadSByte();
                    case Kind.Int16: return reader.ReadInt16();
                    case Kind.UInt16: return reader.ReadUInt16();
                    case Kind.Int32: return reader.ReadInt32();
                    case Kind.UInt32: return reader.ReadUInt32();
                    case Kind.Int64: return reader.ReadInt64();
                    case Kind.UInt64: return reader.ReadUInt64();
                    case Kind.Single: return reader.ReadSingle();
                    case Kind.Double: return reader.ReadDouble();
                    case Kind.Decimal: return reader.ReadDecimal();
                    case Kind.Char: return reader.ReadChar();
                    case Kind.String: return strings[reader.Read7BitEncodedInt()];
                    case Kind.Enum: return Enum.ToObject(plan.Type, ReadKnown(plan.UnderlyingEnum));
                    case Kind.TypeRef: return types[reader.Read7BitEncodedInt()];
                    case Kind.StringHash:
                    {
                        string text = strings[reader.Read7BitEncodedInt()];
                        return text == null ? MyStringHash.NullOrEmpty : MyStringHash.GetOrCompute(text);
                    }
                    case Kind.StringId:
                    {
                        string text = strings[reader.Read7BitEncodedInt()];
                        return text == null ? MyStringId.NullOrEmpty : MyStringId.GetOrCompute(text);
                    }
                    case Kind.ObjectBuilderType:
                    {
                        Type type = types[reader.Read7BitEncodedInt()];
                        return type == null ? MyObjectBuilderType.Invalid : new MyObjectBuilderType(type);
                    }
                    case Kind.DateTime: return DateTime.FromBinary(reader.ReadInt64());
                    case Kind.TimeSpan: return new TimeSpan(reader.ReadInt64());
                    case Kind.Guid: return new Guid(reader.ReadBytes(16));
                    case Kind.Array: return ReadArray(plan);
                    case Kind.List: return ReadList(plan);
                    case Kind.Dictionary: return ReadDictionary(plan);
                    case Kind.HashSet: return ReadHashSet(plan);
                    case Kind.XmlNode:
                    {
                        string xml = strings[reader.Read7BitEncodedInt()];
                        var document = new XmlDocument();
                        document.LoadXml(xml);
                        return document.DocumentElement;
                    }
                    case Kind.Object:
                    {
                        object instance = RuntimeHelpers.GetUninitializedObject(plan.Type);
                        ReadFields(instance, plan.Fields);
                        return instance;
                    }
                    default:
                        throw new InvalidOperationException("Unsupported kind " + plan.Kind);
                }
            }

            Array ReadArray(TypePlan plan)
            {
                int rank = reader.ReadByte();
                if (rank == 1)
                {
                    int length = reader.Read7BitEncodedInt();
                    if (plan.ElementType == typeof(byte))
                        return reader.ReadBytes(length);
                    if (plan.ElementType == typeof(int))
                    {
                        var items = new int[length];
                        for (int i = 0; i < length; i++)
                            items[i] = reader.ReadInt32();
                        return items;
                    }
                    if (plan.ElementType == typeof(float))
                    {
                        var items = new float[length];
                        for (int i = 0; i < length; i++)
                            items[i] = reader.ReadSingle();
                        return items;
                    }
                    if (plan.ElementType == typeof(string))
                    {
                        var items = new string[length];
                        for (int i = 0; i < length; i++)
                            items[i] = strings[reader.Read7BitEncodedInt()];
                        return items;
                    }
                    TypePlan element = plan.Element;
                    Array array = Array.CreateInstance(plan.ElementType, length);
                    for (int i = 0; i < length; i++)
                        array.SetValue(ReadValue(element), i);
                    return array;
                }
                var lengths = new int[rank];
                int total = 1;
                for (int d = 0; d < rank; d++)
                {
                    lengths[d] = reader.Read7BitEncodedInt();
                    total *= lengths[d];
                }
                TypePlan multiElement = plan.Element;
                Array multi = Array.CreateInstance(plan.ElementType, lengths);
                var indices = new int[rank];
                for (int i = 0; i < total; i++)
                {
                    multi.SetValue(ReadValue(multiElement), indices);
                    for (int d = rank - 1; d >= 0; d--)
                    {
                        if (++indices[d] < lengths[d])
                            break;
                        indices[d] = 0;
                    }
                }
                return multi;
            }

            object ReadList(TypePlan plan)
            {
                TypePlan element = plan.Element;
                int count = reader.Read7BitEncodedInt();
                IList list = plan.ExactGenericCollection
                    ? (IList)Activator.CreateInstance(plan.Type, count)
                    : (IList)Activator.CreateInstance(plan.Type);
                for (int i = 0; i < count; i++)
                    list.Add(ReadValue(element));
                if (!plan.ExactGenericCollection)
                    ReadFields(list, plan.Fields);
                return list;
            }

            object ReadDictionary(TypePlan plan)
            {
                TypePlan keyPlan = plan.Key;
                TypePlan valuePlan = plan.Value;
                object comparer = ComparerFromTag(reader.ReadByte());
                int count = reader.Read7BitEncodedInt();
                IDictionary dictionary;
                if (plan.ExactGenericCollection && comparer != null)
                    dictionary = (IDictionary)Activator.CreateInstance(plan.Type, count, comparer);
                else if (plan.ExactGenericCollection)
                    dictionary = (IDictionary)Activator.CreateInstance(plan.Type, count);
                else
                    dictionary = (IDictionary)Activator.CreateInstance(plan.Type);
                for (int i = 0; i < count; i++)
                {
                    object key = ReadValue(keyPlan);
                    object value = ReadValue(valuePlan);
                    dictionary[key] = value;
                }
                if (!plan.ExactGenericCollection)
                    ReadFields(dictionary, plan.Fields);
                return dictionary;
            }

            object ReadHashSet(TypePlan plan)
            {
                TypePlan element = plan.Element;
                object comparer = ComparerFromTag(reader.ReadByte());
                int count = reader.Read7BitEncodedInt();
                object set = plan.ExactGenericCollection && comparer != null
                    ? Activator.CreateInstance(plan.Type, count, comparer)
                    : Activator.CreateInstance(plan.Type);
                MethodInfo add = plan.Type.GetMethod("Add", new[] { plan.ElementType });
                var argument = new object[1];
                for (int i = 0; i < count; i++)
                {
                    argument[0] = ReadValue(element);
                    add.Invoke(set, argument);
                }
                if (!plan.ExactGenericCollection)
                    ReadFields(set, plan.Fields);
                return set;
            }

            void ReadFields(object instance, FieldEntry[] fields)
            {
                while (true)
                {
                    int index = reader.Read7BitEncodedInt();
                    if (index == 0)
                        return;
                    FieldEntry entry = fields[index - 1];
                    TypePlan fieldPlan = entry.Plan ?? (entry.Plan = GetPlan(entry.Field.FieldType));
                    object value = ReadValue(fieldPlan);
                    entry.Field.SetValue(instance, value);
                }
            }
        }
    }
}
