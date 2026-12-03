using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using VRageMath;

namespace SETestKit.Testing
{
    /// <summary>Mass properties, collision shapes, containers, and grid cell shapes.</summary>
    public static unsafe partial class Physics
    {
        const float DefaultConvexRadius = 0.05f;

        /// <summary>Values match Havok.HkShapeType.</summary>
        enum ShapeType
        {
            Sphere = 0,
            Cylinder = 1,
            Triangle = 2,
            Box = 3,
            Capsule = 4,
            ConvexVertices = 5,
            List = 8,
            Mopp = 9,
            ConvexTranslate = 10,
            ConvexTransform = 11,
            Transform = 14,
            StaticCompound = 16,
            BvCompressedMesh = 17,
            Collection = 18,
            BvTree = 22,
            Bv = 30,
            PhantomCallback = 32,
            Invalid = 34,
        }

        /// <summary>Flattened convex piece of a shape in its owning shape's local space.</summary>
        struct Primitive
        {
            public ShapeType Kind;
            public uint ShapeKey;
            public Matrix Transform;
            public Vector3 HalfExtents;   // Box
            public Vector3 PointA;        // Capsule, Cylinder
            public Vector3 PointB;        // Capsule, Cylinder
            public float Radius;          // Sphere, Capsule, Cylinder
            public Vector3[] Vertices;    // ConvexVertices
            public BoundingBox Bounds;    // Local bounds in owning shape space
        }

        abstract class Shape
        {
            public IntPtr At;
            public ShapeType Kind;
            public float ConvexRadius = DefaultConvexRadius;
            public ulong UserData;
            public int References = 1;
            public int Version = 1;
            public IntPtr RigidBody;

            public virtual bool IsConvex { get { return false; } }
            public virtual bool IsContainer { get { return false; } }

            int cachedVersion = -1;
            Primitive[] cachedPrimitives;
            BoundingBox cachedBounds;

            public Primitive[] GetPrimitives()
            {
                int current = ComputeVersion();
                if (cachedVersion == current && cachedPrimitives != null)
                    return cachedPrimitives;
                var list = new List<Primitive>();
                CollectPrimitives(Matrix.Identity, uint.MaxValue, list);
                cachedPrimitives = list.ToArray();
                if (cachedPrimitives.Length == 0)
                {
                    cachedBounds = default(BoundingBox);
                }
                else
                {
                    BoundingBox total = cachedPrimitives[0].Bounds;
                    for (int i = 1; i < cachedPrimitives.Length; i++)
                        total = BoundingBox.CreateMerged(total, cachedPrimitives[i].Bounds);
                    cachedBounds = total;
                }
                cachedVersion = current;
                return cachedPrimitives;
            }

            public virtual BoundingBox GetLocalBounds()
            {
                GetPrimitives();
                return cachedBounds;
            }

            public virtual int ComputeVersion() { return Version; }

            public virtual void CollectPrimitives(Matrix transform, uint key, List<Primitive> output) { }

            public virtual uint FirstKey() { return uint.MaxValue; }
            public virtual uint NextKey(uint key) { return uint.MaxValue; }
            public virtual IntPtr ChildShape(uint key) { return IntPtr.Zero; }
            public virtual bool ValidKey(uint key) { return ChildShape(key) != IntPtr.Zero; }
        }

        sealed class BoxShape : Shape
        {
            public Vector3 HalfExtents;
            public override bool IsConvex { get { return true; } }

            public Vector3 OuterHalfExtents
            {
                get { return Vector3.Max(HalfExtents + new Vector3(ConvexRadius), new Vector3(0.005f)); }
            }

            public override void CollectPrimitives(Matrix transform, uint key, List<Primitive> output)
            {
                Vector3 half = OuterHalfExtents;
                output.Add(new Primitive
                {
                    Kind = ShapeType.Box,
                    ShapeKey = key,
                    Transform = transform,
                    HalfExtents = half,
                    Bounds = TransformBoxBounds(half, transform),
                });
            }
        }

        sealed class SphereShape : Shape
        {
            public float Radius;
            public override bool IsConvex { get { return true; } }

            public override void CollectPrimitives(Matrix transform, uint key, List<Primitive> output)
            {
                float radius = Math.Max(Radius, 0.005f);
                Vector3 center = transform.Translation;
                Vector3 extent = new Vector3(radius);
                output.Add(new Primitive
                {
                    Kind = ShapeType.Sphere,
                    ShapeKey = key,
                    Transform = transform,
                    Radius = radius,
                    Bounds = new BoundingBox(center - extent, center + extent),
                });
            }
        }

        sealed class CapsuleShape : Shape
        {
            public Vector3 VertexA, VertexB;
            public float Radius;
            public override bool IsConvex { get { return true; } }

            public override void CollectPrimitives(Matrix transform, uint key, List<Primitive> output)
            {
                float radius = Math.Max(Radius, 0.005f);
                Vector3 a = Vector3.Transform(VertexA, transform);
                Vector3 b = Vector3.Transform(VertexB, transform);
                Vector3 min = Vector3.Min(a, b) - new Vector3(radius);
                Vector3 max = Vector3.Max(a, b) + new Vector3(radius);
                output.Add(new Primitive
                {
                    Kind = ShapeType.Capsule,
                    ShapeKey = key,
                    Transform = transform,
                    PointA = VertexA,
                    PointB = VertexB,
                    Radius = radius,
                    Bounds = new BoundingBox(min, max),
                });
            }
        }

        sealed class CylinderShape : Shape
        {
            public Vector3 VertexA, VertexB;
            public float Radius;
            public override bool IsConvex { get { return true; } }

            public override void CollectPrimitives(Matrix transform, uint key, List<Primitive> output)
            {
                float radius = Math.Max(Radius + ConvexRadius, 0.005f);
                Vector3 a = Vector3.Transform(VertexA, transform);
                Vector3 b = Vector3.Transform(VertexB, transform);
                Vector3 axis = b - a;
                float length = axis.Length();
                Vector3 dir = length > 1e-6f ? axis / length : Vector3.Up;
                Vector3 expand = new Vector3(
                    radius * (float)Math.Sqrt(Math.Max(0f, 1f - dir.X * dir.X)),
                    radius * (float)Math.Sqrt(Math.Max(0f, 1f - dir.Y * dir.Y)),
                    radius * (float)Math.Sqrt(Math.Max(0f, 1f - dir.Z * dir.Z))) + new Vector3(ConvexRadius);
                Vector3 min = Vector3.Min(a, b) - expand;
                Vector3 max = Vector3.Max(a, b) + expand;
                output.Add(new Primitive
                {
                    Kind = ShapeType.Cylinder,
                    ShapeKey = key,
                    Transform = transform,
                    PointA = VertexA,
                    PointB = VertexB,
                    Radius = radius,
                    Bounds = new BoundingBox(min, max),
                });
            }
        }

        sealed class ConvexVerticesShape : Shape
        {
            public Vector3[] Vertices;
            public Vector3 Center;
            public override bool IsConvex { get { return true; } }

            public override void CollectPrimitives(Matrix transform, uint key, List<Primitive> output)
            {
                if (Vertices == null || Vertices.Length == 0)
                    return;
                Vector3 min = new Vector3(float.MaxValue);
                Vector3 max = new Vector3(float.MinValue);
                for (int i = 0; i < Vertices.Length; i++)
                {
                    Vector3 world = Vector3.Transform(Vertices[i], transform);
                    min = Vector3.Min(min, world);
                    max = Vector3.Max(max, world);
                }
                output.Add(new Primitive
                {
                    Kind = ShapeType.ConvexVertices,
                    ShapeKey = key,
                    Transform = transform,
                    Vertices = Vertices,
                    HalfExtents = (max - min) * 0.5f,
                    Bounds = new BoundingBox(min, max),
                });
            }
        }

        sealed class TranslateShape : Shape
        {
            public IntPtr Child;
            public Vector3 Translation;
            public override bool IsConvex { get { return true; } }

            public override int ComputeVersion()
            {
                Shape child;
                return Version + (Shapes.TryGetValue(Child, out child) ? child.ComputeVersion() : 0);
            }

            public override void CollectPrimitives(Matrix transform, uint key, List<Primitive> output)
            {
                Shape child;
                if (Shapes.TryGetValue(Child, out child))
                    child.CollectPrimitives(Matrix.CreateTranslation(Translation) * transform, key, output);
            }
        }

        sealed class TransformShape : Shape
        {
            public IntPtr Child;
            public Matrix Transform;
            public override bool IsConvex { get { return Kind == ShapeType.ConvexTransform; } }

            public override int ComputeVersion()
            {
                Shape child;
                return Version + (Shapes.TryGetValue(Child, out child) ? child.ComputeVersion() : 0);
            }

            public override void CollectPrimitives(Matrix transform, uint key, List<Primitive> output)
            {
                Shape child;
                if (Shapes.TryGetValue(Child, out child))
                    child.CollectPrimitives(Transform * transform, key, output);
            }
        }

        sealed class ListShape : Shape
        {
            public readonly List<IntPtr> Children = new List<IntPtr>();
            public readonly HashSet<uint> Disabled = new HashSet<uint>();
            public override bool IsContainer { get { return true; } }

            public override int ComputeVersion()
            {
                int sum = Version;
                for (int i = 0; i < Children.Count; i++)
                {
                    Shape child;
                    if (Shapes.TryGetValue(Children[i], out child))
                        sum = unchecked(sum * 31 + child.ComputeVersion());
                }
                return sum;
            }

            public override void CollectPrimitives(Matrix transform, uint key, List<Primitive> output)
            {
                for (int i = 0; i < Children.Count; i++)
                {
                    uint childKey = (uint)i;
                    if (Disabled.Contains(childKey))
                        continue;
                    Shape child;
                    if (Shapes.TryGetValue(Children[i], out child))
                        child.CollectPrimitives(transform, key == uint.MaxValue ? childKey : key, output);
                }
            }

            public override uint FirstKey() { return NextFrom(0); }
            public override uint NextKey(uint key) { return NextFrom((int)key + 1); }

            uint NextFrom(int start)
            {
                for (int i = start; i < Children.Count; i++)
                    if (!Disabled.Contains((uint)i))
                        return (uint)i;
                return uint.MaxValue;
            }

            public override IntPtr ChildShape(uint key)
            {
                return key < (uint)Children.Count && !Disabled.Contains(key) ? Children[(int)key] : IntPtr.Zero;
            }
        }

        sealed class StaticCompoundShape : Shape
        {
            public struct Entry
            {
                public IntPtr Shape;
                public Matrix Transform;
                public bool Enabled;
            }

            public readonly List<Entry> Instances = new List<Entry>();
            public override bool IsContainer { get { return true; } }

            public override void CollectPrimitives(Matrix transform, uint key, List<Primitive> output)
            {
                for (int i = 0; i < Instances.Count; i++)
                {
                    Entry entry = Instances[i];
                    if (!entry.Enabled)
                        continue;
                    Shape child;
                    if (Shapes.TryGetValue(entry.Shape, out child))
                        child.CollectPrimitives(entry.Transform * transform, key == uint.MaxValue ? (uint)i : key, output);
                }
            }

            public override uint FirstKey() { return NextFrom(0); }
            public override uint NextKey(uint key) { return NextFrom((int)key + 1); }

            uint NextFrom(int start)
            {
                for (int i = start; i < Instances.Count; i++)
                    if (Instances[i].Enabled)
                        return (uint)i;
                return uint.MaxValue;
            }

            public override IntPtr ChildShape(uint key)
            {
                return key < (uint)Instances.Count && Instances[(int)key].Enabled ? Instances[(int)key].Shape : IntPtr.Zero;
            }
        }

        sealed class MoppShape : Shape
        {
            public IntPtr Collection;
            public readonly HashSet<uint> Disabled = new HashSet<uint>();
            public override bool IsContainer { get { return true; } }

            public override int ComputeVersion()
            {
                Shape child;
                return Version + (Shapes.TryGetValue(Collection, out child) ? child.ComputeVersion() : 0);
            }

            public override void CollectPrimitives(Matrix transform, uint key, List<Primitive> output)
            {
                Shape child;
                if (Shapes.TryGetValue(Collection, out child))
                    child.CollectPrimitives(transform, key, output);
            }

            public override uint FirstKey()
            {
                Shape child;
                return Shapes.TryGetValue(Collection, out child) ? child.FirstKey() : uint.MaxValue;
            }

            public override uint NextKey(uint key)
            {
                Shape child;
                return Shapes.TryGetValue(Collection, out child) ? child.NextKey(key) : uint.MaxValue;
            }

            public override IntPtr ChildShape(uint key)
            {
                Shape child;
                return !Disabled.Contains(key) && Shapes.TryGetValue(Collection, out child) ? child.ChildShape(key) : IntPtr.Zero;
            }
        }

        sealed class BvShape : Shape
        {
            public IntPtr BoundingVolume;
            public IntPtr Child;

            public override int ComputeVersion()
            {
                Shape volume;
                return Version + (Shapes.TryGetValue(BoundingVolume, out volume) ? volume.ComputeVersion() : 0);
            }

            public override void CollectPrimitives(Matrix transform, uint key, List<Primitive> output)
            {
                Shape volume;
                if (Shapes.TryGetValue(BoundingVolume, out volume))
                    volume.CollectPrimitives(transform, key, output);
            }
        }

        sealed class PhantomCallbackShape : Shape
        {
            public Action<IntPtr, IntPtr> Enter;
            public Action<IntPtr, IntPtr> Leave;
            public Action<IntPtr> Delete;
        }

        sealed class MeshShape : Shape
        {
            public Vector3[] Vertices;
            public int[] Indices;
            public byte[] Materials;
            public BoundingBox MeshBounds;

            public void ComputeBounds()
            {
                if (Vertices == null || Vertices.Length == 0)
                {
                    MeshBounds = default(BoundingBox);
                    return;
                }
                Vector3 min = Vertices[0], max = Vertices[0];
                for (int i = 1; i < Vertices.Length; i++)
                {
                    min = Vector3.Min(min, Vertices[i]);
                    max = Vector3.Max(max, Vertices[i]);
                }
                MeshBounds = new BoundingBox(min, max);
            }

            public override BoundingBox GetLocalBounds() { return MeshBounds; }
        }

        sealed class UniformGridShape : Shape
        {
            public Vector3I CellsCount;
            public float CellSize = 8f, CellOffset = 0.5f, CellExpand = 1f;
            public readonly Dictionary<Vector3I, IntPtr> Children = new Dictionary<Vector3I, IntPtr>();
            public readonly Dictionary<Vector3I, int> CellVersions = new Dictionary<Vector3I, int>();
            public int NonEmptyCount;
            public int HitCount;
            public Action<IntPtr, int> BatchRequestCallback;
            public Action<IntPtr> DeleteCallback;
            public override bool IsContainer { get { return true; } }

            public BoundingBox LocalDomainBounds
            {
                get { return new BoundingBox(Vector3.Zero, new Vector3(CellsCount.X * CellSize, CellsCount.Y * CellSize, CellsCount.Z * CellSize)); }
            }

            public override BoundingBox GetLocalBounds() { return LocalDomainBounds; }
        }

        sealed class Box
        {
            public Vector3S Min, Max;
            public IntPtr[] Shapes;
            public uint[] Keys;
        }

        sealed class GridCells : Shape
        {
            public float Size;
            public readonly Dictionary<Vector3S, Box> CellMap = new Dictionary<Vector3S, Box>();
            public readonly List<Box> Boxes = new List<Box>();
            public readonly Dictionary<uint, (Box Box, IntPtr Shape)> ByKey = new Dictionary<uint, (Box, IntPtr)>();
            public uint NextKeyId = 1;
            public override bool IsContainer { get { return true; } }

            public override void CollectPrimitives(Matrix transform, uint key, List<Primitive> output)
            {
                lock (this)
                {
                    for (int i = 0; i < Boxes.Count; i++)
                    {
                        Box box = Boxes[i];
                        for (int j = 0; j < box.Shapes.Length; j++)
                        {
                            Shape child;
                            if (Shapes.TryGetValue(box.Shapes[j], out child))
                                child.CollectPrimitives(transform, key == uint.MaxValue ? box.Keys[j] : key, output);
                        }
                    }
                }
            }

            public override uint FirstKey()
            {
                lock (this)
                {
                    for (int i = 0; i < Boxes.Count; i++)
                        if (Boxes[i].Keys.Length > 0)
                            return Boxes[i].Keys[0];
                    return uint.MaxValue;
                }
            }

            public override uint NextKey(uint key)
            {
                lock (this)
                {
                    bool found = false;
                    for (int i = 0; i < Boxes.Count; i++)
                    {
                        uint[] keys = Boxes[i].Keys;
                        for (int j = 0; j < keys.Length; j++)
                        {
                            if (found)
                                return keys[j];
                            if (keys[j] == key)
                                found = true;
                        }
                    }
                    return uint.MaxValue;
                }
            }

            public override IntPtr ChildShape(uint key)
            {
                lock (this)
                {
                    (Box Box, IntPtr Shape) entry;
                    return ByKey.TryGetValue(key, out entry) ? entry.Shape : IntPtr.Zero;
                }
            }
        }

        static readonly ConcurrentDictionary<IntPtr, Shape> Shapes = new ConcurrentDictionary<IntPtr, Shape>();

        static T RegisterShape<T>(T shape, ShapeType kind) where T : Shape
        {
            shape.At = Memory.New();
            shape.Kind = kind;
            Shapes[shape.At] = shape;
            return shape;
        }

        static BoundingBox TransformBoxBounds(Vector3 halfExtents, Matrix transform)
        {
            Vector3 center = transform.Translation;
            Vector3 extent = new Vector3(
                Math.Abs(transform.M11) * halfExtents.X + Math.Abs(transform.M21) * halfExtents.Y + Math.Abs(transform.M31) * halfExtents.Z,
                Math.Abs(transform.M12) * halfExtents.X + Math.Abs(transform.M22) * halfExtents.Y + Math.Abs(transform.M32) * halfExtents.Z,
                Math.Abs(transform.M13) * halfExtents.X + Math.Abs(transform.M23) * halfExtents.Y + Math.Abs(transform.M33) * halfExtents.Z);
            return new BoundingBox(center - extent, center + extent);
        }

        // ---- mass properties

        /// <summary>Laid out like HkMassProperties.</summary>
        struct MassOf
        {
            public float Volume, Mass;
            public Vector3 Center;
            public Matrix Inertia;
        }

        /// <summary>Laid out like HkMassElement.</summary>
        struct Part
        {
            public MassOf Mass;
            public Matrix At;
        }

        static void Fill(IntPtr into, float volume, float mass, Vector3 center, Vector3 inertia)
        {
            *(MassOf*)into = new MassOf { Volume = volume, Mass = mass, Center = center, Inertia = Matrix.CreateScale(inertia) };
        }

        public static void HkInertiaTensorComputer_ComputeBoxVolumeMassProperties(Vector3 half, float mass, IntPtr into)
        {
            Vector3 square = half * half * (mass / 3);
            Fill(into, 8 * half.X * half.Y * half.Z, mass, Vector3.Zero, new Vector3(square.Y + square.Z, square.X + square.Z, square.X + square.Y));
        }

        public static void HkInertiaTensorComputer_ComputeSphereVolumeMassProperties(float radius, float mass, IntPtr into)
        {
            Fill(into, 4 / 3f * MathHelper.Pi * radius * radius * radius, mass, Vector3.Zero, new Vector3(0.4f * mass * radius * radius));
        }

        public static void HkInertiaTensorComputer_ComputeCylinderVolumeMassProperties(Vector3 start, Vector3 end, float radius, float mass, IntPtr into)
        {
            float length = Vector3.Distance(start, end), around = mass * radius * radius / 2, across = mass * (3 * radius * radius + length * length) / 12;
            Vector3 axis = length > 0 ? Vector3.Abs((end - start) / length) : Vector3.Up;
            Fill(into, MathHelper.Pi * radius * radius * length, mass, (start + end) / 2, axis * around + (Vector3.One - axis) * across);
        }

        public static void HkInertiaTensorComputer_ComputeCapsuleVolumeMassProperties(Vector3 start, Vector3 end, float radius, float mass, IntPtr into)
        {
            HkInertiaTensorComputer_ComputeCylinderVolumeMassProperties(start, end, radius, mass, into);
        }

        public static void HkInertiaTensorComputer_CombineMassPropertiesInstance(IntPtr computer, IntPtr elements, int count, IntPtr into)
        {
            var parts = new Span<Part>((void*)elements, count);
            var all = new MassOf { Inertia = Matrix.Zero };
            foreach (Part part in parts)
            {
                all.Volume += part.Mass.Volume;
                all.Mass += part.Mass.Mass;
                all.Center += Vector3.Transform(part.Mass.Center, part.At) * part.Mass.Mass;
            }
            if (all.Mass > 0)
                all.Center /= all.Mass;
            foreach (Part part in parts)
            {
                Matrix turn = part.At.GetOrientation();
                Matrix own = Matrix.Transpose(turn) * part.Mass.Inertia * turn;
                Vector3 away = Vector3.Transform(part.Mass.Center, part.At) - all.Center;
                float square = away.LengthSquared(), mass = part.Mass.Mass;
                all.Inertia.M11 += own.M11 + mass * (square - away.X * away.X);
                all.Inertia.M22 += own.M22 + mass * (square - away.Y * away.Y);
                all.Inertia.M33 += own.M33 + mass * (square - away.Z * away.Z);
                all.Inertia.M12 += own.M12 - mass * away.X * away.Y;
                all.Inertia.M13 += own.M13 - mass * away.X * away.Z;
                all.Inertia.M23 += own.M23 - mass * away.Y * away.Z;
            }
            all.Inertia.M21 = all.Inertia.M12;
            all.Inertia.M31 = all.Inertia.M13;
            all.Inertia.M32 = all.Inertia.M23;
            all.Inertia.M44 = 1;
            *(MassOf*)into = all;
        }

        // ---- base shape operations

        public static int HkShape_GetReferenceCount(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) ? shape.References : 0;
        }

        public static int HkShape_GetShapeType(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) ? (int)shape.Kind : (int)ShapeType.Invalid;
        }

        public static bool HkShape_IsConvex(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape.IsConvex;
        }

        public static float HkShape_GetConvexRadius(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) ? shape.ConvexRadius : DefaultConvexRadius;
        }

        public static void HkShape_SetConvexRadius(IntPtr instance, float value)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape))
            {
                shape.ConvexRadius = value;
                shape.Version++;
            }
        }

        public static ulong HkShape_GetUserData(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) ? shape.UserData : 0;
        }

        public static void HkShape_SetUserData(IntPtr instance, ulong value)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape))
                shape.UserData = value;
        }

        public static void HkShape_SetRigidBody(IntPtr instance, IntPtr rigidBody)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape))
                shape.RigidBody = rigidBody;
        }

        public static bool HkShape_IsContainer(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape.IsContainer;
        }

        public static void HkShape_AddReference(IntPtr instance)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape))
                shape.References++;
        }

        public static void HkShape_RemoveReference(IntPtr instance)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape) && shape.References > 0)
                shape.References--;
        }

        public static void HkShape_GetLocalAABB(IntPtr instance, float tolerance, out Vector4 outMin, out Vector4 outMax)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape))
            {
                BoundingBox box = shape.GetLocalBounds();
                Vector3 pad = new Vector3(tolerance);
                outMin = new Vector4(box.Min - pad, 0);
                outMax = new Vector4(box.Max + pad, 0);
                return;
            }
            outMin = Vector4.Zero;
            outMax = Vector4.Zero;
        }

        public static IntPtr HkShape_GetContainer(IntPtr instance) { return instance; }

        public static float HkConvexShape_GetConvexRadius(IntPtr instance) { return HkShape_GetConvexRadius(instance); }
        public static void HkConvexShape_SetConvexRadius(IntPtr instance, float value) { HkShape_SetConvexRadius(instance, value); }
        public static float HkConvexShape_GetDefaultConvexRadius() { return DefaultConvexRadius; }

        // ---- primitive shapes

        public static IntPtr HkBoxShape_Create(Vector3 halfExtents)
        {
            return RegisterShape(new BoxShape { HalfExtents = halfExtents, ConvexRadius = DefaultConvexRadius }, ShapeType.Box).At;
        }

        public static IntPtr HkBoxShape_CreateWithConvexRadius(Vector3 halfExtents, float convexRadius)
        {
            return RegisterShape(new BoxShape { HalfExtents = halfExtents, ConvexRadius = convexRadius }, ShapeType.Box).At;
        }

        public static Vector3 HkBoxShape_GetHalfExtents(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is BoxShape box ? box.HalfExtents : Vector3.Zero;
        }

        public static void HkBoxShape_SetHalfExtents(IntPtr instance, Vector3 value)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape) && shape is BoxShape box)
            {
                box.HalfExtents = value;
                box.Version++;
            }
        }

        public static IntPtr HkSphereShape_Create(float radius)
        {
            return RegisterShape(new SphereShape { Radius = radius, ConvexRadius = radius }, ShapeType.Sphere).At;
        }

        public static float HkSphereShape_GetRadius(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is SphereShape sphere ? sphere.Radius : 0;
        }

        public static void HkSphereShape_SetRadius(IntPtr instance, float radius)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape) && shape is SphereShape sphere)
            {
                sphere.Radius = radius;
                sphere.ConvexRadius = radius;
                sphere.Version++;
            }
        }

        public static IntPtr HkCapsuleShape_Create(Vector3 vertexA, Vector3 vertexB, float radius)
        {
            return RegisterShape(new CapsuleShape { VertexA = vertexA, VertexB = vertexB, Radius = radius, ConvexRadius = radius }, ShapeType.Capsule).At;
        }

        public static float HkCapsuleShape_GetRadius(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is CapsuleShape capsule ? capsule.Radius : 0;
        }

        public static Vector3 HkCapsuleShape_GetVertexA(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is CapsuleShape capsule ? capsule.VertexA : Vector3.Zero;
        }

        public static Vector3 HkCapsuleShape_GetVertexB(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is CapsuleShape capsule ? capsule.VertexB : Vector3.Zero;
        }

        public static Vector3 HkCapsuleShape_GetCentre(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is CapsuleShape capsule ? (capsule.VertexA + capsule.VertexB) * 0.5f : Vector3.Zero;
        }

        public static IntPtr HkCylinderShape_Create(Vector3 vertexA, Vector3 vertexB, float cylinderRadius)
        {
            return RegisterShape(new CylinderShape { VertexA = vertexA, VertexB = vertexB, Radius = cylinderRadius, ConvexRadius = DefaultConvexRadius }, ShapeType.Cylinder).At;
        }

        public static IntPtr HkCylinderShape_CreateWithConvexRadius(Vector3 vertexA, Vector3 vertexB, float cylinderRadius, float convexRadius)
        {
            return RegisterShape(new CylinderShape { VertexA = vertexA, VertexB = vertexB, Radius = cylinderRadius, ConvexRadius = convexRadius }, ShapeType.Cylinder).At;
        }

        public static Vector3 HkCylinderShape_GetVertexA(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is CylinderShape cylinder ? cylinder.VertexA : Vector3.Zero;
        }

        public static Vector3 HkCylinderShape_GetVertexB(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is CylinderShape cylinder ? cylinder.VertexB : Vector3.Zero;
        }

        public static void HkCylinderShape_SetVertexA(IntPtr instance, Vector3 vertex)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape) && shape is CylinderShape cylinder)
            {
                cylinder.VertexA = vertex;
                cylinder.Version++;
            }
        }

        public static void HkCylinderShape_SetVertexB(IntPtr instance, Vector3 vertex)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape) && shape is CylinderShape cylinder)
            {
                cylinder.VertexB = vertex;
                cylinder.Version++;
            }
        }

        public static float HkCylinderShape_GetRadius(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is CylinderShape cylinder ? cylinder.Radius : 0;
        }

        public static void HkCylinderShape_SetRadius(IntPtr instance, float radius)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape) && shape is CylinderShape cylinder)
            {
                cylinder.Radius = radius;
                cylinder.Version++;
            }
        }

        public static IntPtr HkConvexVerticesShape_Create(Vector3[] vertices, int count)
        {
            return HkConvexVerticesShape_CreateWithRadius(vertices, count, false, DefaultConvexRadius);
        }

        public static IntPtr HkConvexVerticesShape_CreateWithRadius(Vector3[] vertices, int count, bool shrink, float convexRadius)
        {
            int length = vertices == null ? 0 : Math.Min(count, vertices.Length);
            var copy = new Vector3[length];
            Vector3 center = Vector3.Zero;
            for (int i = 0; i < length; i++)
            {
                copy[i] = vertices[i];
                center += vertices[i];
            }
            if (length > 0)
                center /= length;
            return RegisterShape(new ConvexVerticesShape { Vertices = copy, Center = center, ConvexRadius = convexRadius }, ShapeType.ConvexVertices).At;
        }

        public static Vector3 HkConvexVerticesShape_GetCenter(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is ConvexVerticesShape convex ? convex.Center : Vector3.Zero;
        }

        public static int HkConvexVerticesShape_GetVertexCount(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is ConvexVerticesShape convex && convex.Vertices != null ? convex.Vertices.Length : 0;
        }

        // ---- wrapper and compound shapes

        public static IntPtr HkConvexTranslateShape_CreateWithChild(IntPtr childShape, Vector3 translation, int policy)
        {
            return RegisterShape(new TranslateShape { Child = childShape, Translation = translation, ConvexRadius = HkShape_GetConvexRadius(childShape) }, ShapeType.ConvexTranslate).At;
        }

        public static IntPtr HkConvexTranslateShape_GetChildShape(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is TranslateShape translate ? translate.Child : IntPtr.Zero;
        }

        public static Vector3 HkConvexTranslateShape_GetTranslation(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is TranslateShape translate ? translate.Translation : Vector3.Zero;
        }

        public static IntPtr HkConvexTransformShape_Create(IntPtr childShape, Matrix transform, int policy)
        {
            return RegisterShape(new TransformShape { Child = childShape, Transform = transform, ConvexRadius = HkShape_GetConvexRadius(childShape) }, ShapeType.ConvexTransform).At;
        }

        public static IntPtr HkConvexTransformShape_CreateTranslated(IntPtr childShape, Vector3 translation, Quaternion rotation, Vector3 scale, int policy)
        {
            Matrix transform = Matrix.CreateScale(scale) * Matrix.CreateFromQuaternion(rotation);
            transform.Translation = translation;
            return RegisterShape(new TransformShape { Child = childShape, Transform = transform, ConvexRadius = HkShape_GetConvexRadius(childShape) }, ShapeType.ConvexTransform).At;
        }

        public static IntPtr HkConvexTransformShape_GetChildShape(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is TransformShape transformed ? transformed.Child : IntPtr.Zero;
        }

        public static Matrix HkConvexTransformShape_GetTransform(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is TransformShape transformed ? transformed.Transform : Matrix.Identity;
        }

        public static IntPtr HkTransformShape_Create(IntPtr childShape, Matrix transform)
        {
            return RegisterShape(new TransformShape { Child = childShape, Transform = transform }, ShapeType.Transform).At;
        }

        public static IntPtr HkTransformShape_CreateWithTranslation(IntPtr childShape, Vector3 translation, Quaternion rotation)
        {
            Matrix transform = Matrix.CreateFromQuaternion(rotation);
            transform.Translation = translation;
            return RegisterShape(new TransformShape { Child = childShape, Transform = transform }, ShapeType.Transform).At;
        }

        public static IntPtr HkTransformShape_GetChildShape(IntPtr instance) { return HkConvexTransformShape_GetChildShape(instance); }
        public static Matrix HkTransformShape_GetTransform(IntPtr instance) { return HkConvexTransformShape_GetTransform(instance); }

        public static IntPtr HkListShape_Create(IntPtr shapes, int count, int policy)
        {
            var list = RegisterShape(new ListShape(), ShapeType.List);
            if (shapes != IntPtr.Zero && count > 0)
            {
                var span = new Span<IntPtr>((void*)shapes, count);
                for (int i = 0; i < span.Length; i++)
                    list.Children.Add(span[i]);
            }
            return list.At;
        }

        public static int HkListShape_GetTotalChildrenCount(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is ListShape list ? list.Children.Count : 0;
        }

        public static ushort HkListShape_GetDisabledChildrenCount(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is ListShape list ? (ushort)list.Disabled.Count : (ushort)0;
        }

        public static void HkListShape_EnableShape(IntPtr instance, uint shapeKey, bool isEnable)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape) && shape is ListShape list)
            {
                if (isEnable)
                    list.Disabled.Remove(shapeKey);
                else
                    list.Disabled.Add(shapeKey);
                list.Version++;
            }
        }

        public static IntPtr HkListShape_GetChildByIndex(IntPtr instance, int index)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is ListShape list && index >= 0 && index < list.Children.Count ? list.Children[index] : IntPtr.Zero;
        }

        public static bool HkListShape_IsChildEnabled(IntPtr instance, uint shapeKey)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is ListShape list && !list.Disabled.Contains(shapeKey);
        }

        public static IntPtr HkSmartListShape_Create(int dummy) { return RegisterShape(new ListShape(), ShapeType.List).At; }
        public static int HkSmartListShape_GetShapeCount(IntPtr instance) { return HkListShape_GetTotalChildrenCount(instance); }

        public static void HkSmartListShape_AddShape(IntPtr instance, IntPtr child)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape) && shape is ListShape list)
            {
                list.Children.Add(child);
                list.Version++;
            }
        }

        public static void HkSmartListShape_RemoveShape(IntPtr instance, IntPtr child)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape) && shape is ListShape list)
            {
                list.Children.Remove(child);
                list.Version++;
            }
        }

        public static IntPtr HkStaticCompoundShape_Create(int policy)
        {
            return RegisterShape(new StaticCompoundShape(), ShapeType.StaticCompound).At;
        }

        public static int HkStaticCompoundShape_GetInstanceCount(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is StaticCompoundShape compound ? compound.Instances.Count : 0;
        }

        public static int HkStaticCompoundShape_AddInstance(IntPtr instance, IntPtr child, Matrix transform)
        {
            Shape shape;
            if (!Shapes.TryGetValue(instance, out shape) || !(shape is StaticCompoundShape compound))
                return -1;
            int index = compound.Instances.Count;
            compound.Instances.Add(new StaticCompoundShape.Entry { Shape = child, Transform = transform, Enabled = true });
            compound.Version++;
            return index;
        }

        public static void HkStaticCompoundShape_EnableAllShapeKeys(IntPtr instance)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape) && shape is StaticCompoundShape compound)
            {
                for (int i = 0; i < compound.Instances.Count; i++)
                {
                    var entry = compound.Instances[i];
                    entry.Enabled = true;
                    compound.Instances[i] = entry;
                }
                compound.Version++;
            }
        }

        public static void HkStaticCompoundShape_EnableInstance(IntPtr instance, int instanceId, bool enable)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape) && shape is StaticCompoundShape compound && instanceId >= 0 && instanceId < compound.Instances.Count)
            {
                var entry = compound.Instances[instanceId];
                entry.Enabled = enable;
                compound.Instances[instanceId] = entry;
                compound.Version++;
            }
        }

        public static bool HkStaticCompoundShape_IsInstanceEnabled(IntPtr instance, int instanceId)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is StaticCompoundShape compound && instanceId >= 0 && instanceId < compound.Instances.Count && compound.Instances[instanceId].Enabled;
        }

        public static IntPtr HkStaticCompoundShape_GetInstance(IntPtr instance, int instanceIndex)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is StaticCompoundShape compound && instanceIndex >= 0 && instanceIndex < compound.Instances.Count ? compound.Instances[instanceIndex].Shape : IntPtr.Zero;
        }

        public static Matrix HkStaticCompoundShape_GetInstanceTransform(IntPtr instance, int instanceIndex)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is StaticCompoundShape compound && instanceIndex >= 0 && instanceIndex < compound.Instances.Count ? compound.Instances[instanceIndex].Transform : Matrix.Identity;
        }

        public static IntPtr HkMoppBvTreeShape_Create(IntPtr collection)
        {
            return RegisterShape(new MoppShape { Collection = collection }, ShapeType.Mopp).At;
        }

        public static IntPtr HkMoppBvTreeShape_GetShapeCollection(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is MoppShape mopp ? mopp.Collection : IntPtr.Zero;
        }

        public static void HkMoppBvTreeShape_DisableKeys(IntPtr instance, uint[] keys, int count)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape) && shape is MoppShape mopp && keys != null)
            {
                for (int i = 0; i < count && i < keys.Length; i++)
                    mopp.Disabled.Add(keys[i]);
                mopp.Version++;
            }
        }

        public static IntPtr HkBvShape_Create(IntPtr boundingVolumeShape, IntPtr childShape)
        {
            return RegisterShape(new BvShape { BoundingVolume = boundingVolumeShape, Child = childShape }, ShapeType.Bv).At;
        }

        public static IntPtr HkBvShape_GetBoundingVolumeShape(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is BvShape bv ? bv.BoundingVolume : IntPtr.Zero;
        }

        public static IntPtr HkBvShape_GetChildShape(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape is BvShape bv ? bv.Child : IntPtr.Zero;
        }

        static Action<IntPtr, IntPtr> BindTwoPointers(Delegate callback)
        {
            if (callback == null)
                return null;
            return (Action<IntPtr, IntPtr>)Delegate.CreateDelegate(typeof(Action<IntPtr, IntPtr>), callback.Target, callback.Method);
        }

        static Action<IntPtr> BindOnePointer(Delegate callback)
        {
            if (callback == null)
                return null;
            return (Action<IntPtr>)Delegate.CreateDelegate(typeof(Action<IntPtr>), callback.Target, callback.Method);
        }

        public static IntPtr HkPhantomCallbackShape_Create(Delegate enterCallback, Delegate leaveCallback, Delegate deleteCallback)
        {
            return RegisterShape(new PhantomCallbackShape
            {
                Enter = BindTwoPointers(enterCallback),
                Leave = BindTwoPointers(leaveCallback),
                Delete = BindOnePointer(deleteCallback),
            }, ShapeType.PhantomCallback).At;
        }

        public static IntPtr HkSimpleMeshShape_Create(int vertexCount, Vector3[] vertices, int indexCount, int[] indices, int materialCount, int[] materials)
        {
            var mesh = new MeshShape
            {
                Vertices = vertices == null ? Array.Empty<Vector3>() : vertices,
                Indices = indices == null ? Array.Empty<int>() : indices,
            };
            mesh.ComputeBounds();
            return RegisterShape(mesh, ShapeType.Collection).At;
        }

        public static IntPtr HkBvCompressedMeshShape_CreateWithSimpleMesh(IntPtr simpleMeshShape)
        {
            Shape source;
            MeshShape mesh = Shapes.TryGetValue(simpleMeshShape, out source) ? source as MeshShape : null;
            var copy = new MeshShape
            {
                Vertices = mesh != null ? mesh.Vertices : Array.Empty<Vector3>(),
                Indices = mesh != null ? mesh.Indices : Array.Empty<int>(),
                Materials = mesh != null ? mesh.Materials : null,
            };
            copy.ComputeBounds();
            return RegisterShape(copy, ShapeType.BvCompressedMesh).At;
        }

        // ---- shape containers and collections

        public static int HkShapeCollection_GetShapeCount(IntPtr instance)
        {
            Shape shape;
            if (!Shapes.TryGetValue(instance, out shape))
                return 0;
            if (shape is ListShape list)
                return list.Children.Count;
            if (shape is GridCells grid)
                return grid.ByKey.Count;
            if (shape is StaticCompoundShape compound)
                return compound.Instances.Count;
            return 0;
        }

        public static IntPtr HkShapeCollection_GetShape(IntPtr instance, uint shapeKey)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) ? shape.ChildShape(shapeKey) : IntPtr.Zero;
        }

        public static IntPtr HkShapeCollection_GetShapeWithBuffer(IntPtr instance, uint shapeKey, IntPtr buffer)
        {
            return HkShapeCollection_GetShape(instance, shapeKey);
        }

        public static uint HkShapeContainer_GetFirstKey(IntPtr instance)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) ? shape.FirstKey() : uint.MaxValue;
        }

        public static uint HkShapeContainer_GetNextKey(IntPtr instance, uint key)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) ? shape.NextKey(key) : uint.MaxValue;
        }

        public static IntPtr HkShapeContainer_CurrentValue(IntPtr instance, uint key, IntPtr buffer)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) ? shape.ChildShape(key) : IntPtr.Zero;
        }

        public static IntPtr HkShapeContainer_GetShape(IntPtr instance, uint key)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) ? shape.ChildShape(key) : IntPtr.Zero;
        }

        public static bool HkShapeContainer_IsShapeKeyValid(IntPtr instance, uint key)
        {
            Shape shape;
            return Shapes.TryGetValue(instance, out shape) && shape.ValidKey(key);
        }

        // ---- grids

        static GridCells GridOf(IntPtr handle) { return (GridCells)Shapes[handle]; }

        public static IntPtr HkGridShape_Create(float size, int policy)
        {
            return RegisterShape(new GridCells { Size = size }, ShapeType.BvTree).At;
        }

        public static float HkGridShape_GetCellSize(IntPtr grid) { return GridOf(grid).Size; }
        public static int HkGridShape_GetShapeCount(IntPtr grid) { return GridOf(grid).ByKey.Count; }
        public static int HkGridShape_GetShapeInfoCount(IntPtr grid) { return GridOf(grid).Boxes.Count; }

        public static void HkGridShape_AddShapes(IntPtr grid, IntPtr shapes, uint count, Vector3S min, Vector3S max)
        {
            var shapeArray = new Span<IntPtr>((void*)shapes, (int)count).ToArray();
            var keys = new uint[shapeArray.Length];
            GridCells cells = GridOf(grid);
            lock (cells)
            {
                var box = new Box { Min = min, Max = max, Shapes = shapeArray, Keys = keys };
                for (int i = 0; i < shapeArray.Length; i++)
                {
                    uint key = cells.NextKeyId++;
                    keys[i] = key;
                    cells.ByKey[key] = (box, shapeArray[i]);
                }
                cells.Boxes.Add(box);
                for (short x = min.X; x <= max.X; x++)
                    for (short y = min.Y; y <= max.Y; y++)
                        for (short z = min.Z; z <= max.Z; z++)
                            cells.CellMap[new Vector3S(x, y, z)] = box;
                cells.Version++;
            }
        }

        public static bool HkGridShape_Contains(IntPtr grid, short x, short y, short z)
        {
            GridCells cells = GridOf(grid);
            lock (cells)
                return cells.CellMap.ContainsKey(new Vector3S(x, y, z));
        }

        public static void HkGridShape_GetShape(IntPtr grid, Vector3I position, IntPtr shapeBuffer)
        {
            GridCells cells = GridOf(grid);
            lock (cells)
            {
                Box box;
                if (cells.CellMap.TryGetValue(new Vector3S(position), out box))
                    WriteBuffer<IntPtr>(shapeBuffer, box.Shapes);
                else
                    WriteBuffer<IntPtr>(shapeBuffer, ReadOnlySpan<IntPtr>.Empty);
            }
        }

        public static void HkGridShape_GetShapeInfo(IntPtr grid, int index, out Vector3S min, out Vector3S max, IntPtr shapeBuffer)
        {
            GridCells cells = GridOf(grid);
            lock (cells)
            {
                Box box = cells.Boxes[index];
                min = box.Min;
                max = box.Max;
                WriteBuffer<IntPtr>(shapeBuffer, box.Shapes);
            }
        }

        public static void HkGridShape_GetShapeMin(IntPtr grid, uint shapeKey, out Vector3S min)
        {
            GridCells cells = GridOf(grid);
            lock (cells)
            {
                (Box Box, IntPtr Shape) entry;
                min = cells.ByKey.TryGetValue(shapeKey, out entry) ? entry.Box.Min : default(Vector3S);
            }
        }

        public static void HkGridShape_GetChildBounds(IntPtr grid, uint shapeKey, out Vector3I min, out Vector3I max)
        {
            GridCells cells = GridOf(grid);
            lock (cells)
            {
                (Box Box, IntPtr Shape) entry;
                if (cells.ByKey.TryGetValue(shapeKey, out entry))
                {
                    min = new Vector3I(entry.Box.Min.X, entry.Box.Min.Y, entry.Box.Min.Z);
                    max = new Vector3I(entry.Box.Max.X, entry.Box.Max.Y, entry.Box.Max.Z);
                }
                else
                {
                    min = Vector3I.Zero;
                    max = Vector3I.Zero;
                }
            }
        }

        public static void HkGridShape_GetShapesInInterval(IntPtr grid, Vector3 min, Vector3 max, IntPtr shapeBuffer)
        {
            GridCells cells = GridOf(grid);
            var found = new List<IntPtr>();
            lock (cells)
            {
                for (int i = 0; i < cells.Boxes.Count; i++)
                {
                    Box box = cells.Boxes[i];
                    if (box.Max.X < min.X || box.Min.X > max.X || box.Max.Y < min.Y || box.Min.Y > max.Y || box.Max.Z < min.Z || box.Min.Z > max.Z)
                        continue;
                    found.AddRange(box.Shapes);
                }
            }
            WriteBuffer<IntPtr>(shapeBuffer, found.ToArray());
        }

        /// <summary>For each position: the box there (min, max), and whether one was removed.</summary>
        public static void HkGridShape_RemoveShapes(IntPtr grid, IntPtr positions, uint count, IntPtr results)
        {
            GridCells cells = GridOf(grid);
            lock (cells)
            {
                bool changed = false;
                for (int i = 0; i < count; i++)
                {
                    Box box;
                    byte* result = (byte*)results + i * 13;
                    Vector3S position = ((Vector3S*)positions)[i];
                    bool found = cells.CellMap.TryGetValue(position, out box);
                    *(Vector3S*)result = found ? box.Min : position;
                    *(Vector3S*)(result + 6) = found ? box.Max : position;
                    result[12] = found ? (byte)1 : (byte)0;
                    if (!found)
                        continue;
                    changed = true;
                    cells.Boxes.Remove(box);
                    for (int k = 0; k < box.Keys.Length; k++)
                        cells.ByKey.Remove(box.Keys[k]);
                    for (short x = box.Min.X; x <= box.Max.X; x++)
                        for (short y = box.Min.Y; y <= box.Max.Y; y++)
                            for (short z = box.Min.Z; z <= box.Max.Z; z++)
                                cells.CellMap.Remove(new Vector3S(x, y, z));
                }
                if (changed)
                    cells.Version++;
            }
        }

        public static void HkGridShape_GetCellRanges(IntPtr grid, IntPtr positions, uint count, IntPtr results)
        {
            GridCells cells = GridOf(grid);
            lock (cells)
            {
                for (int i = 0; i < count; i++)
                {
                    Box box;
                    Vector3S position = ((Vector3S*)positions)[i];
                    bool found = cells.CellMap.TryGetValue(position, out box);
                    ((Vector3S*)results)[i * 2] = found ? box.Min : position;
                    ((Vector3S*)results)[i * 2 + 1] = found ? box.Max : position;
                }
            }
        }
    }
}
