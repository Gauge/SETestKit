using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SETestKit.Testing
{
    /// <summary>What stands in for the native library's memory: zeroed blocks, and the values set on them.</summary>
    public static unsafe class Memory
    {
        const int Size = 512;

        static class Values<T>
        {
            internal static readonly ConcurrentDictionary<(IntPtr, string), T> Of = new ConcurrentDictionary<(IntPtr, string), T>();
        }

        public static IntPtr New()
        {
            return (IntPtr)NativeMemory.AllocZeroed(Size);
        }

        public static void Set<T>(IntPtr of, string name, T value)
        {
            Values<T>.Of[(of, name)] = value;
        }

        public static T Get<T>(IntPtr of, string name)
        {
            T value;
            return Values<T>.Of.TryGetValue((of, name), out value) ? value : default(T);
        }
    }
}
