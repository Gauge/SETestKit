using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SETestKit.Testing
{
    /// <summary>Collision layer masks, system groups, and intermediate buffers for native calls.</summary>
    public static unsafe partial class Physics
    {
        sealed class CollisionFilter
        {
            public readonly uint[] Masks = new uint[32];
            public int NextSystemGroup = 1;

            public CollisionFilter()
            {
                for (int i = 0; i < 32; i++)
                    Masks[i] = uint.MaxValue;
            }

            public bool CanCollide(uint first, uint second)
            {
                int firstLayer = (int)(first & 31u);
                int secondLayer = (int)(second & 31u);
                if ((Masks[firstLayer] & (1u << secondLayer)) == 0)
                    return false;
                uint firstGroup = first >> 16;
                uint secondGroup = second >> 16;
                if (firstGroup != 0 && firstGroup == secondGroup)
                {
                    uint firstSub = (first >> 5) & 31u;
                    uint firstIgnore = (first >> 10) & 31u;
                    uint secondSub = (second >> 5) & 31u;
                    uint secondIgnore = (second >> 10) & 31u;
                    if (firstSub == secondIgnore || secondSub == firstIgnore)
                        return false;
                }
                return true;
            }
        }

        static readonly ConcurrentDictionary<IntPtr, CollisionFilter> Filters = new ConcurrentDictionary<IntPtr, CollisionFilter>();
        static readonly ConcurrentDictionary<IntPtr, CollisionFilter> WorldFilters = new ConcurrentDictionary<IntPtr, CollisionFilter>();

        static CollisionFilter FilterOfWorld(IntPtr world)
        {
            CollisionFilter filter;
            return WorldFilters.TryGetValue(world, out filter) ? filter : null;
        }

        public static IntPtr HkGroupFilter_Create(IntPtr world)
        {
            IntPtr handle = Memory.New();
            var filter = new CollisionFilter();
            Filters[handle] = filter;
            WorldFilters[world] = filter;
            return handle;
        }

        public static uint HkGroupFilter_CalcFilterInfo(int layer, int systemGroup, int subSystemId, int subSystemDontCollideWith)
        {
            return ((uint)layer & 31u)
                | (((uint)subSystemId & 31u) << 5)
                | (((uint)subSystemDontCollideWith & 31u) << 10)
                | (((uint)systemGroup & 0xFFFFu) << 16);
        }

        public static int HkGroupFilter_GetLayerFromFilterInfo(uint filterInfo) { return (int)(filterInfo & 31u); }
        public static int HkGroupFilter_GetSubSystemIdFromFilterInfo(uint filterInfo) { return (int)((filterInfo >> 5) & 31u); }
        public static int HkGroupFilter_getSubSystemDontCollideWithFromFilterInfo(uint filterInfo) { return (int)((filterInfo >> 10) & 31u); }
        public static int HkGroupFilter_GetSystemGroupFromFilterInfo(uint filterInfo) { return (int)((filterInfo >> 16) & 0xFFFFu); }
        public static int HkGroupFilter_SetLayer(uint filterInfo, int newLayer) { return (int)((filterInfo & ~31u) | ((uint)newLayer & 31u)); }

        public static bool HkGroupFilter_IsCollisionEnabled(IntPtr filter, uint first, uint second)
        {
            CollisionFilter group;
            return !Filters.TryGetValue(filter, out group) || group.CanCollide(first, second);
        }

        public static void HkGroupFilter_DisableCollisionsBetween(IntPtr filter, int layerA, int layerB)
        {
            CollisionFilter group;
            if (!Filters.TryGetValue(filter, out group) || layerA < 0 || layerA >= 32 || layerB < 0 || layerB >= 32)
                return;
            group.Masks[layerA] &= ~(1u << layerB);
            group.Masks[layerB] &= ~(1u << layerA);
        }

        public static void HkGroupFilter_EnableCollisionsBetween(IntPtr filter, int layerA, int layerB)
        {
            CollisionFilter group;
            if (!Filters.TryGetValue(filter, out group) || layerA < 0 || layerA >= 32 || layerB < 0 || layerB >= 32)
                return;
            group.Masks[layerA] |= 1u << layerB;
            group.Masks[layerB] |= 1u << layerA;
        }

        public static void HkGroupFilter_DisableCollisionsUsingBitfield(IntPtr filter, uint layerBitsA, uint layerBitsB)
        {
            CollisionFilter group;
            if (!Filters.TryGetValue(filter, out group))
                return;
            for (int a = 0; a < 32; a++)
            {
                if ((layerBitsA & (1u << a)) != 0)
                    group.Masks[a] &= ~layerBitsB;
                if ((layerBitsB & (1u << a)) != 0)
                    group.Masks[a] &= ~layerBitsA;
            }
        }

        public static void HkGroupFilter_EnableCollisionsUsingBitfield(IntPtr filter, uint layerBitsA, uint layerBitsB)
        {
            CollisionFilter group;
            if (!Filters.TryGetValue(filter, out group))
                return;
            for (int a = 0; a < 32; a++)
            {
                if ((layerBitsA & (1u << a)) != 0)
                    group.Masks[a] |= layerBitsB;
                if ((layerBitsB & (1u << a)) != 0)
                    group.Masks[a] |= layerBitsA;
            }
        }

        public static int HkGroupFilter_GetNewSystemGroup(IntPtr filter)
        {
            CollisionFilter group;
            if (!Filters.TryGetValue(filter, out group))
                return 1;
            int id = group.NextSystemGroup++;
            if (group.NextSystemGroup >= 65535)
                group.NextSystemGroup = 1;
            return id;
        }

        // ---- intermediate buffers shared with HavokWrapper

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct NativeBuffer
        {
            public void* Data;
            public int Capacity;
            public int ByteCount;
            public byte IsUnmanaged;
        }

        static void WriteBuffer<T>(IntPtr target, ReadOnlySpan<T> items) where T : unmanaged
        {
            NativeBuffer* buffer = (NativeBuffer*)target;
            int bytes = items.Length * sizeof(T);
            if (bytes == 0)
            {
                buffer->ByteCount = 0;
                return;
            }
            if (bytes > buffer->Capacity)
            {
                if (buffer->IsUnmanaged != 0 && buffer->Data != null)
                    NativeMemory.Free(buffer->Data);
                buffer->Data = NativeMemory.Alloc((nuint)bytes);
                buffer->Capacity = bytes;
                buffer->IsUnmanaged = 1;
            }
            items.CopyTo(new Span<T>(buffer->Data, items.Length));
            buffer->ByteCount = bytes;
        }

        public static void HkIntermediateBuffer_ReleaseUnmanaged(IntPtr memory)
        {
            if (memory != IntPtr.Zero)
                NativeMemory.Free((void*)memory);
        }
    }
}
