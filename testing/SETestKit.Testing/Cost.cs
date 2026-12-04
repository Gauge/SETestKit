using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text.Json;

namespace SETestKit.Testing
{
    /// <summary>
    /// Fails a test when the mod's code has become slower than it was.
    ///
    /// <code>Cost.Check("a tick with 100 turrets", () => core.UpdateBeforeSimulation());</code>
    ///
    /// The first run records the cost in tests/costs.json (commit it); later runs fail when it grew by more than the
    /// tolerance. To accept a new cost, run the tests with SETK_ACCEPT=1. On Linux the cost is the number of
    /// instructions executed, which is the same however busy the machine is. Where that cannot be counted it is
    /// the shortest of many timings, and only a cost a quarter higher fails.
    ///
    /// Costs are kept apart for each runtime and processor type, which make different code. Game calls are fakes here,
    /// so this is the mod's own cost, not the game's.
    /// </summary>
    public static class Cost
    {
        const int Rounds = 15;

        /// <param name="work">run over and over: it must do the same each time</param>
        /// <param name="tolerance">percent it may grow</param>
        public static double Check(string name, Action work, double tolerance = 3)
        {
            double now = Of(work);
            string file = ModPaths.Mod("tests", "costs.json");
            var all = File.Exists(file) ? JsonSerializer.Deserialize<SortedDictionary<string, SortedDictionary<string, double>>>(File.ReadAllText(file)) : new();
            if (!all.TryGetValue(Machine, out var costs)) all[Machine] = costs = new();
            if (costs.TryGetValue(name, out double before) && Environment.GetEnvironmentVariable("SETK_ACCEPT") != "1")
            {
                double limit = Math.Max(tolerance, Counts ? 0 : 25), grew = 100 * (now - before) / before;
                if (grew > limit)
                    throw new Xunit.Sdk.XunitException($"{name} costs {grew:0.#}% more than before: {now:n0} {Unit}, was {before:n0} (allowed: {limit:0.#}%). If that is right, run with SETK_ACCEPT=1");
                return now;
            }
            costs[name] = Math.Round(now);
            File.WriteAllText(file, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }) + "\n");
            return now;
        }

        /// <summary>What one run costs.</summary>
        public static double Of(Action work)
        {
            for (int i = 0; i < 50; i++) work();  // compiled and its caches filled
            double least = double.MaxValue;
            bool counts = Counts;   // opens this thread's counter
            for (int i = 0; i < Rounds * (counts ? 1 : 20); i++)
            {
                double start = Read(counter);
                work();
                least = Math.Min(least, Read(counter) - start);
            }
            return least;
        }

        [ThreadStatic] static int counter;
        public static bool Counts => (counter != 0 ? counter : counter = Open()) > 0;
        static string Unit => Counts ? "instructions" : "ns";
        static string Machine => $".NET {Environment.Version.Major} {RuntimeInformation.ProcessArchitecture}"
            + (Vector512.IsHardwareAccelerated ? " 512" : Vector256.IsHardwareAccelerated ? " 256" : "") + (Counts ? "" : " timed");

        static double Read(int counter)
        {
            if (counter < 0)
                return Stopwatch.GetTimestamp() * 1e9 / Stopwatch.Frequency;
            long count = 0;
            read(counter, ref count, 8);
            return count;
        }

        /// <summary>A count of the instructions this thread executes, from the kernel, or -1 where it is not allowed.</summary>
        static int Open()
        {
            if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                return -1;
            var attributes = new byte[128];                                  // perf_event_attr
            BitConverter.GetBytes(128).CopyTo(attributes, 4);                // its size
            BitConverter.GetBytes(1L).CopyTo(attributes, 8);                 // instructions
            BitConverter.GetBytes(1L << 5 | 1L << 6).CopyTo(attributes, 40); // not the kernel's
            return (int)syscall(298, attributes, 0, -1, -1, 0);
        }

        [DllImport("libc")] static extern long syscall(long number, byte[] attributes, int pid, int cpu, int group, long flags);
        [DllImport("libc")] static extern long read(int file, ref long value, long size);
    }
}
