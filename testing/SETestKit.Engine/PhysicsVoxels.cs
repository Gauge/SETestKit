using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using VRageMath;

namespace SETestKit.Testing
{
    /// <summary>Voxel isosurface meshing, compressed triangle meshes, and lazy uniform grid shapes.</summary>
    public static unsafe partial class Physics
    {
        [StructLayout(LayoutKind.Sequential, Size = 44)]
        struct VoxelVertexRecord
        {
            public Vector3I Cell;
            public Vector3 Position;
            public Vector3 Normal;
            public uint Color;
            public byte Material;
        }

        [StructLayout(LayoutKind.Sequential, Size = 6)]
        struct VoxelTriangleRecord
        {
            public ushort V0, V1, V2;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        struct UniformGridArgsRecord
        {
            public int CellsCountX, CellsCountY, CellsCountZ;
            public float CellSize, CellOffset, CellExpand;
        }

        sealed class VoxelMeshData
        {
            public IntPtr At;
            public Vector3I Start, End;
            public int Lod;
            public float Scale;
            public VoxelVertexRecord* Vertices;
            public int VertexCount, VertexCapacity;
            public VoxelTriangleRecord* Triangles;
            public int TriangleCount, TriangleCapacity;

            public void Allocate(int vertices, int triangles)
            {
                if (vertices > VertexCapacity)
                {
                    if (Vertices != null)
                        Marshal.FreeHGlobal((IntPtr)Vertices);
                    VertexCapacity = Math.Max(vertices, 64);
                    Vertices = (VoxelVertexRecord*)Marshal.AllocHGlobal(VertexCapacity * sizeof(VoxelVertexRecord));
                }
                if (triangles > TriangleCapacity)
                {
                    if (Triangles != null)
                        Marshal.FreeHGlobal((IntPtr)Triangles);
                    TriangleCapacity = Math.Max(triangles, 128);
                    Triangles = (VoxelTriangleRecord*)Marshal.AllocHGlobal(TriangleCapacity * sizeof(VoxelTriangleRecord));
                }
                VertexCount = vertices;
                TriangleCount = triangles;
            }

            public void Free()
            {
                if (Vertices != null)
                {
                    Marshal.FreeHGlobal((IntPtr)Vertices);
                    Vertices = null;
                }
                if (Triangles != null)
                {
                    Marshal.FreeHGlobal((IntPtr)Triangles);
                    Triangles = null;
                }
                VertexCount = VertexCapacity = TriangleCount = TriangleCapacity = 0;
            }
        }

        sealed class ShapeBatchRecord
        {
            public Vector3I[] Cells;
            public IntPtr[] Results;
        }

        static readonly ConcurrentDictionary<IntPtr, VoxelMeshData> VoxelMeshes = new ConcurrentDictionary<IntPtr, VoxelMeshData>();
        static readonly ConcurrentDictionary<int, ShapeBatchRecord> ShapeBatches = new ConcurrentDictionary<int, ShapeBatchRecord>();
        static int NextShapeBatchId;

        static readonly int[,] CubeEdges =
        {
            { 0, 1 }, { 2, 3 }, { 4, 5 }, { 6, 7 },
            { 0, 2 }, { 1, 3 }, { 4, 6 }, { 5, 7 },
            { 0, 4 }, { 1, 5 }, { 2, 6 }, { 3, 7 },
        };

        // ---- VrVoxelMesh and IsoMesher (VRage.NativeWrapper)

        public static IntPtr VrVoxelMesh_Create(Vector3I start, Vector3I end, int lod)
        {
            var mesh = new VoxelMeshData
            {
                At = Memory.New(),
                Start = start,
                End = end,
                Lod = lod,
                Scale = 1 << lod,
            };
            VoxelMeshes[mesh.At] = mesh;
            return mesh.At;
        }

        public static void VrVoxelMesh_Release(IntPtr instance)
        {
            VoxelMeshData mesh;
            if (VoxelMeshes.TryRemove(instance, out mesh))
                mesh.Free();
        }

        public static void VrVoxelMesh_Clear(IntPtr instance)
        {
            VoxelMeshData mesh;
            if (VoxelMeshes.TryGetValue(instance, out mesh))
                mesh.VertexCount = mesh.TriangleCount = 0;
        }

        public static int VrVoxelMesh_GetVertexCount(IntPtr instance)
        {
            VoxelMeshData mesh;
            return VoxelMeshes.TryGetValue(instance, out mesh) ? mesh.VertexCount : 0;
        }

        public static void* VrVoxelMesh_GetVertices(IntPtr instance)
        {
            VoxelMeshData mesh;
            return VoxelMeshes.TryGetValue(instance, out mesh) ? mesh.Vertices : null;
        }

        public static int VrVoxelMesh_GetTriangleCount(IntPtr instance)
        {
            VoxelMeshData mesh;
            return VoxelMeshes.TryGetValue(instance, out mesh) ? mesh.TriangleCount : 0;
        }

        public static void* VrVoxelMesh_GetTriangles(IntPtr instance)
        {
            VoxelMeshData mesh;
            return VoxelMeshes.TryGetValue(instance, out mesh) ? mesh.Triangles : null;
        }

        public static int VrVoxelMesh_GetLod(IntPtr instance)
        {
            VoxelMeshData mesh;
            return VoxelMeshes.TryGetValue(instance, out mesh) ? mesh.Lod : 0;
        }

        public static float VrVoxelMesh_GetScale(IntPtr instance)
        {
            VoxelMeshData mesh;
            return VoxelMeshes.TryGetValue(instance, out mesh) ? mesh.Scale : 1f;
        }

        public static Vector3I VrVoxelMesh_GetStart(IntPtr instance)
        {
            VoxelMeshData mesh;
            return VoxelMeshes.TryGetValue(instance, out mesh) ? mesh.Start : Vector3I.Zero;
        }

        public static Vector3I VrVoxelMesh_GetEnd(IntPtr instance)
        {
            VoxelMeshData mesh;
            return VoxelMeshes.TryGetValue(instance, out mesh) ? mesh.End : Vector3I.Zero;
        }

        public static void VrVoxelMesh_GetMeshData(IntPtr instance, IntPtr positions, IntPtr normals, IntPtr materials, IntPtr cells, IntPtr color, IntPtr triangles)
        {
            VoxelMeshData mesh;
            if (!VoxelMeshes.TryGetValue(instance, out mesh))
                return;
            Vector3* posOut = (Vector3*)positions;
            Vector3* normOut = (Vector3*)normals;
            byte* matOut = (byte*)materials;
            Vector3I* cellOut = (Vector3I*)cells;
            uint* colorOut = (uint*)color;
            for (int i = 0; i < mesh.VertexCount; i++)
            {
                VoxelVertexRecord v = mesh.Vertices[i];
                if (posOut != null) posOut[i] = v.Position;
                if (normOut != null) normOut[i] = v.Normal;
                if (matOut != null) matOut[i] = v.Material;
                if (cellOut != null) cellOut[i] = v.Cell;
                if (colorOut != null) colorOut[i] = v.Color;
            }
            if (triangles != IntPtr.Zero && mesh.TriangleCount > 0)
                Buffer.MemoryCopy(mesh.Triangles, (void*)triangles, mesh.TriangleCount * sizeof(VoxelTriangleRecord), mesh.TriangleCount * sizeof(VoxelTriangleRecord));
        }

        /// <summary>Surface Nets dual contouring on an N^3 voxel content grid.</summary>
        public static void IsoMesher_Calculate(IntPtr meshHandle, int numSamples, IntPtr contentPtr, IntPtr materialPtr)
        {
            VoxelMeshData mesh;
            if (!VoxelMeshes.TryGetValue(meshHandle, out mesh) || contentPtr == IntPtr.Zero || numSamples < 4)
                return;

            byte* content = (byte*)contentPtr;
            byte* material = (byte*)materialPtr;
            int strideY = numSamples;
            int strideZ = numSamples * numSamples;
            int cells = numSamples - 1;
            int cellPlane = cells * cells;

            var vertexIndex = new int[cells * cells * cells];
            Array.Fill(vertexIndex, -1);
            var vertices = new List<VoxelVertexRecord>(128);
            var triangles = new List<VoxelTriangleRecord>(256);

            // Place one vertex inside each dual cell whose 8 corners straddle the isosurface.
            int* cornerValues = stackalloc int[8];
            for (int z = 0; z < cells; z++)
            {
                int zOff = z * strideZ;
                for (int y = 0; y < cells; y++)
                {
                    int yzOff = zOff + y * strideY;
                    for (int x = 0; x < cells; x++)
                    {
                        int baseOff = yzOff + x;
                        int c0 = content[baseOff];
                        int c1 = content[baseOff + 1];
                        int c2 = content[baseOff + strideY];
                        int c3 = content[baseOff + strideY + 1];
                        int c4 = content[baseOff + strideZ];
                        int c5 = content[baseOff + strideZ + 1];
                        int c6 = content[baseOff + strideZ + strideY];
                        int c7 = content[baseOff + strideZ + strideY + 1];

                        int mask = (c0 >= 128 ? 1 : 0) | (c1 >= 128 ? 2 : 0) | (c2 >= 128 ? 4 : 0) | (c3 >= 128 ? 8 : 0)
                            | (c4 >= 128 ? 16 : 0) | (c5 >= 128 ? 32 : 0) | (c6 >= 128 ? 64 : 0) | (c7 >= 128 ? 128 : 0);
                        if (mask == 0 || mask == 255)
                            continue;

                        cornerValues[0] = c0; cornerValues[1] = c1; cornerValues[2] = c2; cornerValues[3] = c3;
                        cornerValues[4] = c4; cornerValues[5] = c5; cornerValues[6] = c6; cornerValues[7] = c7;

                        float sumX = 0f, sumY = 0f, sumZ = 0f;
                        int crossings = 0;
                        for (int e = 0; e < 12; e++)
                        {
                            int a = CubeEdges[e, 0], b = CubeEdges[e, 1];
                            int va = cornerValues[a], vb = cornerValues[b];
                            if ((va >= 128) == (vb >= 128))
                                continue;
                            float t = Math.Clamp((127.5f - va) / (vb - va), 0f, 1f);
                            float ax = a & 1, ay = (a >> 1) & 1, az = (a >> 2) & 1;
                            float bx = b & 1, by = (b >> 1) & 1, bz = (b >> 2) & 1;
                            sumX += ax + (bx - ax) * t;
                            sumY += ay + (by - ay) * t;
                            sumZ += az + (bz - az) * t;
                            crossings++;
                        }
                        if (crossings == 0)
                            continue;

                        float inv = 1f / crossings;
                        Vector3 position = new Vector3(x + sumX * inv, y + sumY * inv, z + sumZ * inv);
                        Vector3 normal = new Vector3(
                            (c0 + c2 + c4 + c6) - (c1 + c3 + c5 + c7),
                            (c0 + c1 + c4 + c5) - (c2 + c3 + c6 + c7),
                            (c0 + c1 + c2 + c3) - (c4 + c5 + c6 + c7));
                        float nLen = normal.Length();
                        normal = nLen > 1e-6f ? normal / nLen : Vector3.Up;

                        byte mat = 0;
                        if (material != null)
                        {
                            for (int corner = 0; corner < 8; corner++)
                            {
                                if (cornerValues[corner] >= 128)
                                {
                                    int off = baseOff + (corner & 1) + ((corner >> 1) & 1) * strideY + ((corner >> 2) & 1) * strideZ;
                                    byte m = material[off];
                                    if (m != byte.MaxValue)
                                    {
                                        mat = m;
                                        break;
                                    }
                                }
                            }
                        }

                        vertexIndex[x + y * cells + z * cellPlane] = vertices.Count;
                        vertices.Add(new VoxelVertexRecord
                        {
                            Cell = new Vector3I(x, y, z),
                            Position = position,
                            Normal = normal,
                            Material = mat,
                        });
                    }
                }
            }

            if (vertices.Count == 0)
            {
                mesh.VertexCount = mesh.TriangleCount = 0;
                return;
            }

            // Emit one dual quad per sign-changing grid edge in [1..numSamples-4]^3 so 8m cells stitch without gaps or overlap.
            int limit = Math.Max(1, numSamples - 4);
            for (int z = 1; z <= limit; z++)
            {
                int zOff = z * strideZ;
                for (int y = 1; y <= limit; y++)
                {
                    int yzOff = zOff + y * strideY;
                    for (int x = 1; x <= limit; x++)
                    {
                        int baseOff = yzOff + x;
                        bool solid0 = content[baseOff] >= 128;

                        // X edge: (x, y, z) -> (x + 1, y, z)
                        if (solid0 != (content[baseOff + 1] >= 128))
                        {
                            EmitDualQuad(triangles,
                                vertexIndex[x + (y - 1) * cells + (z - 1) * cellPlane],
                                vertexIndex[x + y * cells + (z - 1) * cellPlane],
                                vertexIndex[x + y * cells + z * cellPlane],
                                vertexIndex[x + (y - 1) * cells + z * cellPlane],
                                solid0);
                        }

                        // Y edge: (x, y, z) -> (x, y + 1, z)
                        if (solid0 != (content[baseOff + strideY] >= 128))
                        {
                            EmitDualQuad(triangles,
                                vertexIndex[(x - 1) + y * cells + (z - 1) * cellPlane],
                                vertexIndex[(x - 1) + y * cells + z * cellPlane],
                                vertexIndex[x + y * cells + z * cellPlane],
                                vertexIndex[x + y * cells + (z - 1) * cellPlane],
                                solid0);
                        }

                        // Z edge: (x, y, z) -> (x, y, z + 1)
                        if (solid0 != (content[baseOff + strideZ] >= 128))
                        {
                            EmitDualQuad(triangles,
                                vertexIndex[(x - 1) + (y - 1) * cells + z * cellPlane],
                                vertexIndex[x + (y - 1) * cells + z * cellPlane],
                                vertexIndex[x + y * cells + z * cellPlane],
                                vertexIndex[(x - 1) + y * cells + z * cellPlane],
                                solid0);
                        }
                    }
                }
            }

            if (triangles.Count == 0)
            {
                mesh.VertexCount = mesh.TriangleCount = 0;
                return;
            }

            mesh.Allocate(vertices.Count, triangles.Count);
            for (int i = 0; i < vertices.Count; i++)
                mesh.Vertices[i] = vertices[i];
            for (int i = 0; i < triangles.Count; i++)
                mesh.Triangles[i] = triangles[i];
        }

        static void EmitDualQuad(List<VoxelTriangleRecord> triangles, int v0, int v1, int v2, int v3, bool flipOutwardPositive)
        {
            if (v0 < 0 || v1 < 0 || v2 < 0 || v3 < 0)
                return;
            if (flipOutwardPositive)
            {
                triangles.Add(new VoxelTriangleRecord { V0 = (ushort)v0, V1 = (ushort)v1, V2 = (ushort)v2 });
                triangles.Add(new VoxelTriangleRecord { V0 = (ushort)v0, V1 = (ushort)v2, V2 = (ushort)v3 });
            }
            else
            {
                triangles.Add(new VoxelTriangleRecord { V0 = (ushort)v0, V1 = (ushort)v2, V2 = (ushort)v1 });
                triangles.Add(new VoxelTriangleRecord { V0 = (ushort)v0, V1 = (ushort)v3, V2 = (ushort)v2 });
            }
        }

        public static void IsoMesher_CalculateMaterials(IntPtr meshHandle, int numSamples, IntPtr contentPtr, IntPtr materialPtr, int materialOverride)
        {
            VoxelMeshData mesh;
            if (!VoxelMeshes.TryGetValue(meshHandle, out mesh) || mesh.VertexCount == 0)
                return;
            if (materialOverride >= 0)
            {
                byte mat = (byte)materialOverride;
                for (int i = 0; i < mesh.VertexCount; i++)
                    mesh.Vertices[i].Material = mat;
                return;
            }
            if (contentPtr == IntPtr.Zero || materialPtr == IntPtr.Zero || numSamples < 2)
                return;
            byte* content = (byte*)contentPtr;
            byte* material = (byte*)materialPtr;
            int strideY = numSamples;
            int strideZ = numSamples * numSamples;
            for (int i = 0; i < mesh.VertexCount; i++)
            {
                Vector3I cell = mesh.Vertices[i].Cell;
                int baseOff = cell.X + cell.Y * strideY + cell.Z * strideZ;
                for (int corner = 0; corner < 8; corner++)
                {
                    int off = baseOff + (corner & 1) + ((corner >> 1) & 1) * strideY + ((corner >> 2) & 1) * strideZ;
                    if (content[off] >= 128 && material[off] != byte.MaxValue)
                    {
                        mesh.Vertices[i].Material = material[off];
                        break;
                    }
                }
            }
        }

        // ---- HkBvCompressedMeshShape

        public static IntPtr HkBvCompressedMeshShape_CreateUnsafe(IntPtr verticesPtr, int verticesCount, IntPtr indicesPtr, int indicesCount, IntPtr materialsPtr, int materialsCount, int weldingType, float convexRadius)
        {
            var vertices = new Vector3[Math.Max(0, verticesCount)];
            if (verticesPtr != IntPtr.Zero && verticesCount > 0)
            {
                Vector3* src = (Vector3*)verticesPtr;
                for (int i = 0; i < verticesCount; i++)
                    vertices[i] = src[i];
            }
            var indices = new int[Math.Max(0, indicesCount)];
            if (indicesPtr != IntPtr.Zero && indicesCount > 0)
            {
                int* src = (int*)indicesPtr;
                for (int i = 0; i < indicesCount; i++)
                    indices[i] = src[i];
            }
            byte[] materials = null;
            if (materialsPtr != IntPtr.Zero && materialsCount > 0)
            {
                materials = new byte[materialsCount];
                Marshal.Copy(materialsPtr, materials, 0, materialsCount);
            }
            var shape = new MeshShape
            {
                Vertices = vertices,
                Indices = indices,
                Materials = materials,
                ConvexRadius = convexRadius,
            };
            shape.ComputeBounds();
            return RegisterShape(shape, ShapeType.BvCompressedMesh).At;
        }

        public static uint HkBvCompressedMeshShape_GetUserData(IntPtr instance, uint shapeKey)
        {
            Shape shape;
            if (!Shapes.TryGetValue(instance, out shape))
                return uint.MaxValue;
            if (shape is MeshShape mesh && mesh.Materials != null && shapeKey < (uint)mesh.Materials.Length)
                return mesh.Materials[shapeKey];
            return (uint)shape.UserData;
        }

        // ---- HkUniformGridShape and HkShapeBatch

        static Action<IntPtr, int> BindPointerAndInt(Delegate callback)
        {
            if (callback == null)
                return null;
            return (Action<IntPtr, int>)Delegate.CreateDelegate(typeof(Action<IntPtr, int>), callback.Target, callback.Method);
        }

        public static IntPtr HkUniformGridShape_Create(IntPtr argsPtr)
        {
            UniformGridArgsRecord args = argsPtr != IntPtr.Zero ? *(UniformGridArgsRecord*)argsPtr : default(UniformGridArgsRecord);
            var grid = new UniformGridShape
            {
                CellsCount = new Vector3I(Math.Max(1, args.CellsCountX), Math.Max(1, args.CellsCountY), Math.Max(1, args.CellsCountZ)),
                CellSize = args.CellSize > 0f ? args.CellSize : 8f,
                CellExpand = args.CellExpand > 0f ? args.CellExpand : 1f,
            };
            return RegisterShape(grid, ShapeType.BvTree).At;
        }

        public static int HkUniformGridShape_GetShapeCount(IntPtr instance)
        {
            Shape shape;
            if (!Shapes.TryGetValue(instance, out shape) || !(shape is UniformGridShape grid))
                return 0;
            lock (grid)
                return grid.NonEmptyCount;
        }

        public static void HkUniformGridShape_DiscardLargeData(IntPtr instance)
        {
            Shape shape;
            if (!Shapes.TryGetValue(instance, out shape) || !(shape is UniformGridShape grid))
                return;
            lock (grid)
            {
                grid.Children.Clear();
                grid.CellVersions.Clear();
                grid.NonEmptyCount = 0;
                grid.Version++;
            }
        }

        public static int HkUniformGridShape_GetHitsAndClear(IntPtr instance)
        {
            Shape shape;
            if (!Shapes.TryGetValue(instance, out shape) || !(shape is UniformGridShape grid))
                return 0;
            lock (grid)
            {
                int hits = grid.HitCount;
                grid.HitCount = 0;
                return hits;
            }
        }

        public static void HkUniformGridShape_SetChild(IntPtr instance, int x, int y, int z, IntPtr childShape, int refPolicy)
        {
            Shape shape;
            if (!Shapes.TryGetValue(instance, out shape) || !(shape is UniformGridShape grid))
                return;
            SetUniformGridCell(grid, new Vector3I(x, y, z), childShape);
        }

        static void SetUniformGridCell(UniformGridShape grid, Vector3I cell, IntPtr childShape)
        {
            lock (grid)
            {
                IntPtr previous;
                if (grid.Children.TryGetValue(cell, out previous))
                {
                    if (previous != IntPtr.Zero)
                        grid.NonEmptyCount--;
                }
                grid.Children[cell] = childShape;
                if (childShape != IntPtr.Zero)
                    grid.NonEmptyCount++;
                int cellVersion;
                grid.CellVersions.TryGetValue(cell, out cellVersion);
                grid.CellVersions[cell] = cellVersion + 1;
                grid.Version++;
            }
        }

        public static IntPtr HkUniformGridShape_GetChild(IntPtr instance, int x, int y, int z)
        {
            Shape shape;
            if (!Shapes.TryGetValue(instance, out shape) || !(shape is UniformGridShape grid))
                return IntPtr.Zero;
            lock (grid)
            {
                IntPtr child;
                return grid.Children.TryGetValue(new Vector3I(x, y, z), out child) ? child : IntPtr.Zero;
            }
        }

        public static void HkUniformGridShape_RemoveChild(IntPtr instance, int x, int y, int z)
        {
            Shape shape;
            if (!Shapes.TryGetValue(instance, out shape) || !(shape is UniformGridShape grid))
                return;
            Vector3I cell = new Vector3I(x, y, z);
            lock (grid)
            {
                IntPtr previous;
                if (grid.Children.TryGetValue(cell, out previous))
                {
                    grid.Children.Remove(cell);
                    if (previous != IntPtr.Zero)
                        grid.NonEmptyCount--;
                    int cellVersion;
                    grid.CellVersions.TryGetValue(cell, out cellVersion);
                    grid.CellVersions[cell] = cellVersion + 1;
                    grid.Version++;
                }
            }
        }

        public static int HkUniformGridShape_GetMissingCellsInRange(IntPtr instance, Vector3 min, Vector3 max, int bufferSize, IntPtr buffer)
        {
            Shape shape;
            if (buffer == IntPtr.Zero || bufferSize <= 0 || !Shapes.TryGetValue(instance, out shape) || !(shape is UniformGridShape grid))
                return 0;
            Vector3I minCell, maxCell;
            if (!TryClampCellRange(grid,
                new Vector3I((int)Math.Floor(min.X), (int)Math.Floor(min.Y), (int)Math.Floor(min.Z)),
                new Vector3I((int)Math.Floor(max.X), (int)Math.Floor(max.Y), (int)Math.Floor(max.Z)),
                out minCell, out maxCell))
                return 0;
            Vector3I* output = (Vector3I*)buffer;
            int written = 0;
            lock (grid)
            {
                for (int z = minCell.Z; z <= maxCell.Z && written < bufferSize; z++)
                    for (int y = minCell.Y; y <= maxCell.Y && written < bufferSize; y++)
                        for (int x = minCell.X; x <= maxCell.X && written < bufferSize; x++)
                        {
                            Vector3I cell = new Vector3I(x, y, z);
                            if (!grid.Children.ContainsKey(cell))
                                output[written++] = cell;
                        }
            }
            return written;
        }

        public static int HkUniformGridShape_InvalidateRange(IntPtr instance, Vector3 min, Vector3 max, int bufferSize, IntPtr buffer)
        {
            Shape shape;
            if (!Shapes.TryGetValue(instance, out shape) || !(shape is UniformGridShape grid))
                return 0;
            Vector3I minCell, maxCell;
            if (!TryClampCellRange(grid,
                new Vector3I((int)Math.Floor(min.X), (int)Math.Floor(min.Y), (int)Math.Floor(min.Z)),
                new Vector3I((int)Math.Floor(max.X), (int)Math.Floor(max.Y), (int)Math.Floor(max.Z)),
                out minCell, out maxCell))
                return 0;
            return InvalidateUniformGridCells(grid, minCell, maxCell, bufferSize, (Vector3I*)buffer);
        }

        public static void HkUniformGridShape_InvalidateRangeImmediate(IntPtr instance, Vector3I minChanged, Vector3I maxChanged)
        {
            Shape shape;
            if (!Shapes.TryGetValue(instance, out shape) || !(shape is UniformGridShape grid))
                return;
            Vector3I minCell, maxCell;
            if (!TryClampCellRange(grid, minChanged, maxChanged, out minCell, out maxCell))
                return;
            InvalidateUniformGridCells(grid, minCell, maxCell, 0, null);
        }

        static int InvalidateUniformGridCells(UniformGridShape grid, Vector3I minCell, Vector3I maxCell, int bufferSize, Vector3I* output)
        {
            var removed = new List<Vector3I>();
            lock (grid)
            {
                foreach (KeyValuePair<Vector3I, IntPtr> pair in grid.Children)
                {
                    Vector3I cell = pair.Key;
                    if (cell.X >= minCell.X && cell.X <= maxCell.X &&
                        cell.Y >= minCell.Y && cell.Y <= maxCell.Y &&
                        cell.Z >= minCell.Z && cell.Z <= maxCell.Z)
                    {
                        removed.Add(cell);
                    }
                }
                for (int i = 0; i < removed.Count; i++)
                {
                    Vector3I cell = removed[i];
                    if (grid.Children[cell] != IntPtr.Zero)
                        grid.NonEmptyCount--;
                    grid.Children.Remove(cell);
                    int cellVersion;
                    grid.CellVersions.TryGetValue(cell, out cellVersion);
                    grid.CellVersions[cell] = cellVersion + 1;
                }
                if (removed.Count > 0)
                    grid.Version++;
            }
            if (output == null || bufferSize <= 0)
                return 0;
            removed.Sort(CompareCellCoords);
            int written = Math.Min(removed.Count, bufferSize);
            for (int i = 0; i < written; i++)
                output[i] = removed[i];
            return written;
        }

        public static int HkUniformGridShape_GetHitCellsInRange(IntPtr instance, Vector3 min, Vector3 max, int bufferSize, IntPtr buffer)
        {
            Shape shape;
            if (buffer == IntPtr.Zero || bufferSize <= 0 || !Shapes.TryGetValue(instance, out shape) || !(shape is UniformGridShape grid))
                return 0;
            var cells = new List<Vector3I>();
            CollectRayCells(grid, min, max, cells, bufferSize);
            Vector3I* output = (Vector3I*)buffer;
            int written = 0;
            lock (grid)
            {
                for (int i = 0; i < cells.Count && written < bufferSize; i++)
                    if (!grid.Children.ContainsKey(cells[i]))
                        output[written++] = cells[i];
            }
            return written;
        }

        public static void HkUniformGridShape_SetShapeRequestHandler(IntPtr instance, Delegate blockingCallback)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape) && shape is UniformGridShape grid)
                grid.BatchRequestCallback = BindPointerAndInt(blockingCallback);
        }

        public static void HkUniformGridShape_RemoveShapeRequestHandler(IntPtr instance)
        {
            Shape shape;
            if (Shapes.TryGetValue(instance, out shape) && shape is UniformGridShape grid)
                grid.BatchRequestCallback = null;
        }

        public static int HkShapeBatch_GetCount(int batchId)
        {
            ShapeBatchRecord batch;
            return ShapeBatches.TryGetValue(batchId, out batch) ? batch.Cells.Length : 0;
        }

        public static void HkShapeBatch_GetInfo(int batchId, int shapeIndex, out Vector3I outPos)
        {
            ShapeBatchRecord batch;
            if (ShapeBatches.TryGetValue(batchId, out batch) && shapeIndex >= 0 && shapeIndex < batch.Cells.Length)
                outPos = batch.Cells[shapeIndex];
            else
                outPos = Vector3I.Zero;
        }

        public static void HkShapeBatch_SetResult(int batchId, int shapeIndex, IntPtr shape)
        {
            ShapeBatchRecord batch;
            if (ShapeBatches.TryGetValue(batchId, out batch) && shapeIndex >= 0 && shapeIndex < batch.Results.Length)
                batch.Results[shapeIndex] = shape;
        }

        // ---- on-demand cell fetching and cell math

        static int CompareCellCoords(Vector3I a, Vector3I b)
        {
            if (a.Z != b.Z) return a.Z.CompareTo(b.Z);
            if (a.Y != b.Y) return a.Y.CompareTo(b.Y);
            return a.X.CompareTo(b.X);
        }

        static bool TryClampCellRange(UniformGridShape grid, Vector3I min, Vector3I max, out Vector3I minCell, out Vector3I maxCell)
        {
            if (max.X < 0 || max.Y < 0 || max.Z < 0 ||
                min.X >= grid.CellsCount.X || min.Y >= grid.CellsCount.Y || min.Z >= grid.CellsCount.Z ||
                min.X > max.X || min.Y > max.Y || min.Z > max.Z)
            {
                minCell = maxCell = Vector3I.Zero;
                return false;
            }
            minCell = ClampCell(grid, min);
            maxCell = ClampCell(grid, max);
            return true;
        }

        static Vector3I ClampCell(UniformGridShape grid, Vector3I cell)
        {
            return new Vector3I(
                Math.Clamp(cell.X, 0, grid.CellsCount.X - 1),
                Math.Clamp(cell.Y, 0, grid.CellsCount.Y - 1),
                Math.Clamp(cell.Z, 0, grid.CellsCount.Z - 1));
        }

        static bool TryCellRangeForLocalBounds(UniformGridShape grid, BoundingBox localBounds, out Vector3I minCell, out Vector3I maxCell)
        {
            float expand = grid.CellExpand;
            Vector3 domainMax = new Vector3(grid.CellsCount.X * grid.CellSize, grid.CellsCount.Y * grid.CellSize, grid.CellsCount.Z * grid.CellSize);
            if (localBounds.Max.X + expand < 0f || localBounds.Min.X - expand > domainMax.X ||
                localBounds.Max.Y + expand < 0f || localBounds.Min.Y - expand > domainMax.Y ||
                localBounds.Max.Z + expand < 0f || localBounds.Min.Z - expand > domainMax.Z)
            {
                minCell = maxCell = Vector3I.Zero;
                return false;
            }
            float inv = 1f / grid.CellSize;
            minCell = ClampCell(grid, new Vector3I(
                (int)Math.Floor((localBounds.Min.X - expand) * inv),
                (int)Math.Floor((localBounds.Min.Y - expand) * inv),
                (int)Math.Floor((localBounds.Min.Z - expand) * inv)));
            maxCell = ClampCell(grid, new Vector3I(
                (int)Math.Floor((localBounds.Max.X + expand) * inv),
                (int)Math.Floor((localBounds.Max.Y + expand) * inv),
                (int)Math.Floor((localBounds.Max.Z + expand) * inv)));
            return true;
        }

        static void EnsureUniformGridCells(UniformGridShape grid, List<Vector3I> missing)
        {
            if (missing.Count == 0 || grid.BatchRequestCallback == null)
                return;
            int batchId = Interlocked.Increment(ref NextShapeBatchId);
            var batch = new ShapeBatchRecord
            {
                Cells = missing.ToArray(),
                Results = new IntPtr[missing.Count],
            };
            ShapeBatches[batchId] = batch;
            try
            {
                grid.BatchRequestCallback(grid.At, batchId);
            }
            finally
            {
                ShapeBatches.TryRemove(batchId, out _);
            }
            for (int i = 0; i < batch.Cells.Length; i++)
                SetUniformGridCell(grid, batch.Cells[i], batch.Results[i]);
        }

        static void EnsureUniformGridRange(UniformGridShape grid, Vector3I minCell, Vector3I maxCell)
        {
            List<Vector3I> missing = null;
            lock (grid)
            {
                for (int z = minCell.Z; z <= maxCell.Z; z++)
                    for (int y = minCell.Y; y <= maxCell.Y; y++)
                        for (int x = minCell.X; x <= maxCell.X; x++)
                        {
                            Vector3I cell = new Vector3I(x, y, z);
                            if (!grid.Children.ContainsKey(cell))
                            {
                                if (missing == null)
                                    missing = new List<Vector3I>();
                                missing.Add(cell);
                            }
                        }
            }
            if (missing != null)
                EnsureUniformGridCells(grid, missing);
        }

        /// <summary>3D DDA traversal collecting grid cells along a local segment.</summary>
        static void CollectRayCells(UniformGridShape grid, Vector3 from, Vector3 to, List<Vector3I> output, int maxCells)
        {
            BoundingBox domain = grid.LocalDomainBounds;
            Vector3 delta = to - from;
            float tMin = 0f, tMax = 1f;
            if (!ClipRayToBox(from, delta, domain.Min, domain.Max, ref tMin, ref tMax))
                return;

            float inv = 1f / grid.CellSize;
            Vector3 start = (from + delta * tMin) * inv;
            Vector3 end = (from + delta * tMax) * inv;
            Vector3 stepDir = end - start;

            int cx = Math.Clamp((int)Math.Floor(start.X), 0, grid.CellsCount.X - 1);
            int cy = Math.Clamp((int)Math.Floor(start.Y), 0, grid.CellsCount.Y - 1);
            int cz = Math.Clamp((int)Math.Floor(start.Z), 0, grid.CellsCount.Z - 1);
            int ex = Math.Clamp((int)Math.Floor(end.X), 0, grid.CellsCount.X - 1);
            int ey = Math.Clamp((int)Math.Floor(end.Y), 0, grid.CellsCount.Y - 1);
            int ez = Math.Clamp((int)Math.Floor(end.Z), 0, grid.CellsCount.Z - 1);

            int stepX = stepDir.X > 0f ? 1 : (stepDir.X < 0f ? -1 : 0);
            int stepY = stepDir.Y > 0f ? 1 : (stepDir.Y < 0f ? -1 : 0);
            int stepZ = stepDir.Z > 0f ? 1 : (stepDir.Z < 0f ? -1 : 0);

            float tMaxX = stepX != 0 ? ((stepX > 0 ? cx + 1 : cx) - start.X) / stepDir.X : float.MaxValue;
            float tMaxY = stepY != 0 ? ((stepY > 0 ? cy + 1 : cy) - start.Y) / stepDir.Y : float.MaxValue;
            float tMaxZ = stepZ != 0 ? ((stepZ > 0 ? cz + 1 : cz) - start.Z) / stepDir.Z : float.MaxValue;

            float tDeltaX = stepX != 0 ? Math.Abs(1f / stepDir.X) : float.MaxValue;
            float tDeltaY = stepY != 0 ? Math.Abs(1f / stepDir.Y) : float.MaxValue;
            float tDeltaZ = stepZ != 0 ? Math.Abs(1f / stepDir.Z) : float.MaxValue;

            while (output.Count < maxCells)
            {
                output.Add(new Vector3I(cx, cy, cz));
                if (cx == ex && cy == ey && cz == ez)
                    break;
                if (tMaxX < tMaxY)
                {
                    if (tMaxX < tMaxZ) { cx += stepX; tMaxX += tDeltaX; }
                    else { cz += stepZ; tMaxZ += tDeltaZ; }
                }
                else
                {
                    if (tMaxY < tMaxZ) { cy += stepY; tMaxY += tDeltaY; }
                    else { cz += stepZ; tMaxZ += tDeltaZ; }
                }
                if (cx < 0 || cx >= grid.CellsCount.X || cy < 0 || cy >= grid.CellsCount.Y || cz < 0 || cz >= grid.CellsCount.Z)
                    break;
            }
        }

        static bool ClipRayToBox(Vector3 origin, Vector3 delta, Vector3 min, Vector3 max, ref float tMin, ref float tMax)
        {
            if (!ClipRayAxis(origin.X, delta.X, min.X, max.X, ref tMin, ref tMax)) return false;
            if (!ClipRayAxis(origin.Y, delta.Y, min.Y, max.Y, ref tMin, ref tMax)) return false;
            if (!ClipRayAxis(origin.Z, delta.Z, min.Z, max.Z, ref tMin, ref tMax)) return false;
            return tMin <= tMax;
        }

        static bool ClipRayAxis(float o, float d, float min, float max, ref float tMin, ref float tMax)
        {
            if (Math.Abs(d) < 1e-8f)
                return o >= min && o <= max;
            float inv = 1f / d;
            float t0 = (min - o) * inv;
            float t1 = (max - o) * inv;
            if (t0 > t1) { float tmp = t0; t0 = t1; t1 = tmp; }
            if (t0 > tMin) tMin = t0;
            if (t1 < tMax) tMax = t1;
            return tMin <= tMax;
        }
    }
}
