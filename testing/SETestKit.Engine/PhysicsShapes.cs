using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using VRageMath;

namespace SETestKit.Testing
{
    /// <summary>Mass, and the shape of a grid: which cells its blocks take.</summary>
    public static unsafe partial class Physics
    {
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

        // ---- grids

        sealed class Box
        {
            public Vector3S Min, Max;
            public IntPtr[] Shapes;
        }

        sealed class Cells
        {
            public float Size;
            public readonly Dictionary<Vector3S, Box> At = new Dictionary<Vector3S, Box>();
            public readonly List<Box> Boxes = new List<Box>();
        }

        static readonly ConcurrentDictionary<IntPtr, Cells> Grids = new ConcurrentDictionary<IntPtr, Cells>();

        public static IntPtr HkGridShape_Create(float size, int policy)
        {
            IntPtr at = Memory.New();
            Grids[at] = new Cells { Size = size };
            return at;
        }

        public static float HkGridShape_GetCellSize(IntPtr grid) { return Grids[grid].Size; }
        public static int HkGridShape_GetShapeCount(IntPtr grid) { return Grids[grid].Boxes.Count; }
        public static int HkGridShape_GetShapeInfoCount(IntPtr grid) { return Grids[grid].Boxes.Count; }

        public static void HkGridShape_AddShapes(IntPtr grid, IntPtr shapes, uint count, Vector3S min, Vector3S max)
        {
            var box = new Box { Min = min, Max = max, Shapes = new Span<IntPtr>((void*)shapes, (int)count).ToArray() };
            Cells cells = Grids[grid];
            lock (cells)
            {
                cells.Boxes.Add(box);
                for (short x = min.X; x <= max.X; x++)
                    for (short y = min.Y; y <= max.Y; y++)
                        for (short z = min.Z; z <= max.Z; z++)
                            cells.At[new Vector3S(x, y, z)] = box;
            }
        }

        public static bool HkGridShape_Contains(IntPtr grid, short x, short y, short z) { return Grids[grid].At.ContainsKey(new Vector3S(x, y, z)); }

        /// <summary>For each position: the box there (min, max), and whether one was removed.</summary>
        public static void HkGridShape_RemoveShapes(IntPtr grid, IntPtr positions, uint count, IntPtr results)
        {
            Cells cells = Grids[grid];
            lock (cells)
                for (int i = 0; i < count; i++)
                {
                    Box box;
                    byte* result = (byte*)results + i * 13;
                    Vector3S position = ((Vector3S*)positions)[i];
                    bool found = cells.At.TryGetValue(position, out box);
                    *(Vector3S*)result = found ? box.Min : position;
                    *(Vector3S*)(result + 6) = found ? box.Max : position;
                    result[12] = found ? (byte)1 : (byte)0;
                    if (!found)
                        continue;
                    cells.Boxes.Remove(box);
                    for (short x = box.Min.X; x <= box.Max.X; x++)
                        for (short y = box.Min.Y; y <= box.Max.Y; y++)
                            for (short z = box.Min.Z; z <= box.Max.Z; z++)
                                cells.At.Remove(new Vector3S(x, y, z));
                }
        }

        public static void HkGridShape_GetCellRanges(IntPtr grid, IntPtr positions, uint count, IntPtr results)
        {
            for (int i = 0; i < count; i++)
            {
                Box box;
                Vector3S position = ((Vector3S*)positions)[i];
                bool found = Grids[grid].At.TryGetValue(position, out box);
                ((Vector3S*)results)[i * 2] = found ? box.Min : position;
                ((Vector3S*)results)[i * 2 + 1] = found ? box.Max : position;
            }
        }
    }
}
