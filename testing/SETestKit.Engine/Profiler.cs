using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using Sandbox.Game.GameSystems.TextSurfaceScripts;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Game.Components;
using VRage.Utils;

namespace SETestKit.Testing
{
    /// <summary>
    /// Measures a mod's own code per tick while the world runs: CPU time, retired instructions (or thread cycles on
    /// Windows), managed allocations, and the top methods/components. Nothing is patched when not measuring, so
    /// normal ticks have zero overhead.
    /// </summary>
    internal static class Profiler
    {
        const long CostId = 5354446978;
        const string HarmonyId = "SETestKit.Profiler";
        const int MinHelperIlBytes = 24;
        const int MaxDepth = 64;
        const int TopCount = 5;

        static readonly HashSet<string> LifecycleMethods = new HashSet<string>(StringComparer.Ordinal)
        {
            "UpdateBeforeSimulation", "UpdateAfterSimulation",
            "UpdateBeforeSimulation10", "UpdateAfterSimulation10",
            "UpdateBeforeSimulation100", "UpdateAfterSimulation100",
            "UpdateOnceBeforeFrame", "Simulate", "Draw", "HandleInput", "UpdatingStopped", "Run"
        };

        static readonly HashSet<string> IgnoredMethods = new HashSet<string>(StringComparer.Ordinal)
        {
            "ToString", "Equals", "GetHashCode", "Finalize"
        };

        struct Frame
        {
            public int MethodId;
            public long StartWatch;
            public long StartAlloc;
            public long ChildWatch;
            public long ChildAlloc;
            public long EntryWork;
            public long EntryCpuNs;
        }

        struct MethodStat
        {
            public long Calls;
            public long SelfWatch;
            public long SelfAlloc;
        }

        sealed class ThreadState
        {
            public readonly Frame[] Stack = new Frame[MaxDepth];
            public readonly MethodStat[] Stats;
            public readonly int PerfFd;
            public int Depth;
            public int Overflow;
            public long TotalWork;
            public long TotalCpuNs;
            public long TotalAlloc;
            public long TotalWatch;

            public ThreadState(int methodCount)
            {
                Stats = new MethodStat[methodCount];
                PerfFd = OpenPerf();
            }

            public void Clear()
            {
                TotalWork = 0;
                TotalCpuNs = 0;
                TotalAlloc = 0;
                TotalWatch = 0;
                Array.Clear(Stats, 0, Stats.Length);
            }
        }

        static bool registered;
        static volatile bool active;
        static Harmony harmony;
        static string[] methodNames = Array.Empty<string>();
        static Dictionary<MethodBase, int> methodIds = new Dictionary<MethodBase, int>();
        static ConcurrentBag<ThreadState> allThreads = new ConcurrentBag<ThreadState>();
        [ThreadStatic] static ThreadState threadState;
        static int generation;
        [ThreadStatic] static int threadGeneration;

        internal static void Register()
        {
            if (registered || MyAPIUtilities.Static == null)
                return;
            registered = true;
            MyAPIUtilities.Static.RegisterMessageHandler(CostId, Handle);
        }

        internal static void Reset()
        {
            active = false;
            if (harmony != null)
            {
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception) { }
                harmony = null;
            }
            ClosePerfFds();
            methodNames = Array.Empty<string>();
            methodIds = new Dictionary<MethodBase, int>();
            allThreads = new ConcurrentBag<ThreadState>();
            generation++;
        }

        static void Handle(object payload)
        {
            var dict = payload as Dictionary<string, string>;
            if (dict == null)
                return;
            string cmd;
            dict.TryGetValue("cmd", out cmd);
            string arg;
            dict.TryGetValue("arg", out arg);
            dict["*"] = "1";
            switch (cmd)
            {
                case "start":
                    Start();
                    break;
                case "begin":
                    Begin();
                    break;
                case "stop":
                    int ticks;
                    if (!int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks) || ticks < 1)
                        ticks = 1;
                    Stop(ticks, dict);
                    break;
                case "cancel":
                    Reset();
                    break;
            }
        }

        static void Start()
        {
            Reset();
            List<MethodInfo> methods = FindModMethods();
            methodNames = methods.Select(FormatName).ToArray();
            methodIds = new Dictionary<MethodBase, int>(methods.Count);
            for (int i = 0; i < methods.Count; i++)
                methodIds[methods[i]] = i;

            harmony = new Harmony(HarmonyId);
            var transpiler = new HarmonyMethod(typeof(Profiler), nameof(Transpile));
            for (int i = 0; i < methods.Count; i++)
            {
                try { harmony.Patch(methods[i], transpiler: transpiler); }
                catch (Exception) { }
            }
            active = true;
        }

        static readonly MethodInfo EnterMethod = typeof(Profiler).GetMethod(nameof(Enter), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo LeaveMethod = typeof(Profiler).GetMethod(nameof(Leave), BindingFlags.Static | BindingFlags.NonPublic);

        /// <summary>
        /// Wraps the method body in Enter(id); try { body } finally { Leave(); } with zero heap allocations and no
        /// MethodBase lookup per call.
        /// </summary>
        static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, MethodBase original, ILGenerator il)
        {
            int id;
            if (!methodIds.TryGetValue(original, out id))
                return instructions;
            var code = new List<CodeInstruction>(instructions);
            if (code.Count == 0)
                return code;

            Type returnType = (original as MethodInfo)?.ReturnType ?? typeof(void);
            bool hasValue = returnType != typeof(void);
            LocalBuilder retLocal = hasValue ? il.DeclareLocal(returnType) : null;
            Label retLabel = il.DefineLabel();

            var result = new List<CodeInstruction>(code.Count + 8);
            result.Add(new CodeInstruction(OpCodes.Ldc_I4, id));
            result.Add(new CodeInstruction(OpCodes.Call, EnterMethod));

            // First instruction of original body opens the outer try block.
            code[0].blocks.Insert(0, new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));

            for (int i = 0; i < code.Count; i++)
            {
                CodeInstruction ins = code[i];
                if (ins.opcode == OpCodes.Ret)
                {
                    if (hasValue)
                    {
                        var store = new CodeInstruction(OpCodes.Stloc, retLocal);
                        store.labels.AddRange(ins.labels);
                        store.blocks.AddRange(ins.blocks);
                        result.Add(store);
                        result.Add(new CodeInstruction(OpCodes.Leave, retLabel));
                    }
                    else
                    {
                        var leave = new CodeInstruction(OpCodes.Leave, retLabel);
                        leave.labels.AddRange(ins.labels);
                        leave.blocks.AddRange(ins.blocks);
                        result.Add(leave);
                    }
                }
                else
                    result.Add(ins);
            }

            var callLeave = new CodeInstruction(OpCodes.Call, LeaveMethod);
            callLeave.blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginFinallyBlock));
            callLeave.blocks.Add(new ExceptionBlock(ExceptionBlockType.EndExceptionBlock));
            result.Add(callLeave);

            if (hasValue)
            {
                var load = new CodeInstruction(OpCodes.Ldloc, retLocal);
                load.labels.Add(retLabel);
                result.Add(load);
                result.Add(new CodeInstruction(OpCodes.Ret));
            }
            else
            {
                var ret = new CodeInstruction(OpCodes.Ret);
                ret.labels.Add(retLabel);
                result.Add(ret);
            }
            return result;
        }

        static void Begin()
        {
            foreach (ThreadState s in allThreads)
                s.Clear();
        }

        static void Stop(int ticks, Dictionary<string, string> reply)
        {
            active = false;
            if (harmony != null)
            {
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception) { }
                harmony = null;
            }

            long totalWork = 0, totalCpuNs = 0, totalAlloc = 0;
            var merged = new MethodStat[methodNames.Length];
            bool anyPerf = false;

            foreach (ThreadState s in allThreads)
            {
                if (s.PerfFd > 0)
                    anyPerf = true;
                totalWork += s.TotalWork;
                totalCpuNs += s.TotalCpuNs;
                totalAlloc += s.TotalAlloc;
                int count = Math.Min(merged.Length, s.Stats.Length);
                for (int i = 0; i < count; i++)
                {
                    merged[i].Calls += s.Stats[i].Calls;
                    merged[i].SelfWatch += s.Stats[i].SelfWatch;
                    merged[i].SelfAlloc += s.Stats[i].SelfAlloc;
                }
            }

            string workUnit = anyPerf ? "insn" : OperatingSystem.IsWindows() ? "cycles" : "ns";
            double usPerTick = totalCpuNs / 1000.0 / ticks;
            double workPerTick = totalWork / (double)ticks;
            double bytesPerTick = totalAlloc / (double)ticks;

            // Aggregate by display name (e.g. multiple lambdas in the same method)
            var byName = new Dictionary<string, MethodStat>(StringComparer.Ordinal);
            long sumSelfWatch = 0;
            for (int i = 0; i < merged.Length; i++)
            {
                if (merged[i].Calls == 0)
                    continue;
                sumSelfWatch += merged[i].SelfWatch;
                string name = methodNames[i];
                MethodStat cur;
                byName.TryGetValue(name, out cur);
                cur.Calls += merged[i].Calls;
                cur.SelfWatch += merged[i].SelfWatch;
                cur.SelfAlloc += merged[i].SelfAlloc;
                byName[name] = cur;
            }

            var ranked = byName
                .OrderByDescending(kv => sumSelfWatch > 0 ? kv.Value.SelfWatch : kv.Value.SelfAlloc)
                .ThenByDescending(kv => kv.Value.SelfAlloc)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(TopCount)
                .ToList();

            var topParts = new List<string>(ranked.Count);
            foreach (KeyValuePair<string, MethodStat> kv in ranked)
            {
                double share = sumSelfWatch > 0 ? kv.Value.SelfWatch / (double)sumSelfWatch : 0;
                double mWork = workPerTick * share;
                double mUs = usPerTick * share;
                double mBytes = kv.Value.SelfAlloc / (double)ticks;
                string detail = Compact(mWork) + " " + workUnit + ", " + FormatTime(mUs) + (mBytes >= 1 ? ", " + FormatBytes(mBytes) : "");
                topParts.Add(kv.Key + " " + Math.Round(share * 100).ToString(CultureInfo.InvariantCulture) + "% (" + detail + ")");
            }

            string topText = topParts.Count == 0 ? "none" : string.Join(", ", topParts);
            string summary = "cost (" + ticks + " ticks): " + FormatTime(usPerTick) + "/tick, "
                + Compact(workPerTick) + " " + workUnit + "/tick, " + FormatBytes(bytesPerTick) + "/tick | top: " + topText;

            reply["us"] = usPerTick.ToString("R", CultureInfo.InvariantCulture);
            reply["insn"] = workPerTick.ToString("R", CultureInfo.InvariantCulture);
            reply["bytes"] = bytesPerTick.ToString("R", CultureInfo.InvariantCulture);
            reply["top"] = topText;
            reply["summary"] = summary;

            ClosePerfFds();
            methodNames = Array.Empty<string>();
            methodIds = new Dictionary<MethodBase, int>();
            allThreads = new ConcurrentBag<ThreadState>();
            generation++;
        }

        static ThreadState GetThreadState()
        {
            if (threadState == null || threadGeneration != generation)
            {
                threadState = new ThreadState(methodNames.Length);
                threadGeneration = generation;
                allThreads.Add(threadState);
            }
            return threadState;
        }

        static void Enter(int id)
        {
            if (!active)
                return;
            ThreadState s = GetThreadState();
            if (s.Depth >= MaxDepth)
            {
                s.Overflow++;
                return;
            }
            ref Frame f = ref s.Stack[s.Depth++];
            f.MethodId = id;
            f.ChildWatch = 0;
            f.ChildAlloc = 0;
            if (s.Depth == 1)
            {
                f.EntryWork = ReadWork(s.PerfFd);
                f.EntryCpuNs = ReadCpuNs();
            }
            f.StartAlloc = GC.GetAllocatedBytesForCurrentThread();
            f.StartWatch = Stopwatch.GetTimestamp();
        }

        static void Leave()
        {
            if (!active)
                return;
            ThreadState s = threadState;
            if (s == null || threadGeneration != generation)
                return;
            if (s.Overflow > 0)
            {
                s.Overflow--;
                return;
            }
            if (s.Depth <= 0)
                return;
            long endWatch = Stopwatch.GetTimestamp();
            long endAlloc = GC.GetAllocatedBytesForCurrentThread();
            ref Frame f = ref s.Stack[--s.Depth];
            long dWatch = Math.Max(0, endWatch - f.StartWatch);
            long dAlloc = Math.Max(0, endAlloc - f.StartAlloc);
            if (s.Depth == 0)
            {
                long dCpu = Math.Max(0, ReadCpuNs() - f.EntryCpuNs);
                long dWork = Math.Max(0, ReadWork(s.PerfFd) - f.EntryWork);
                s.TotalCpuNs += dCpu;
                s.TotalWork += dWork;
                s.TotalAlloc += dAlloc;
                s.TotalWatch += dWatch;
            }
            else
            {
                s.Stack[s.Depth - 1].ChildWatch += dWatch;
                s.Stack[s.Depth - 1].ChildAlloc += dAlloc;
            }
            if (f.MethodId >= 0 && f.MethodId < s.Stats.Length)
            {
                ref MethodStat ms = ref s.Stats[f.MethodId];
                ms.Calls++;
                ms.SelfWatch += Math.Max(0, dWatch - f.ChildWatch);
                ms.SelfAlloc += Math.Max(0, dAlloc - f.ChildAlloc);
            }
        }

        static List<MethodInfo> FindModMethods()
        {
            var found = new List<MethodInfo>();
            var scripts = MySession.Static?.ScriptManager?.Scripts;
            if (scripts == null)
                return found;
            var seenAssemblies = new HashSet<Assembly>();
            foreach (KeyValuePair<MyStringId, Assembly> entry in scripts)
            {
                Assembly assembly = entry.Value;
                if (assembly == null || !seenAssemblies.Add(assembly))
                    continue;
                string key = entry.Key.String ?? "";
                string asmName = assembly.GetName().Name ?? "";
                if (key.IndexOf("SETestKitBridge", StringComparison.OrdinalIgnoreCase) >= 0
                    || asmName.IndexOf("SETestKitBridge", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                foreach (Type type in types)
                {
                    if (type.IsInterface || type.IsEnum || type.IsGenericTypeDefinition || typeof(Delegate).IsAssignableFrom(type))
                        continue;
                    if (IsModCommands(type))
                        continue;
                    bool component = typeof(MySessionComponentBase).IsAssignableFrom(type)
                        || typeof(MyGameLogicComponent).IsAssignableFrom(type)
                        || typeof(MyTextSurfaceScriptBase).IsAssignableFrom(type);
                    foreach (MethodInfo m in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (m.IsAbstract || m.IsGenericMethodDefinition || m.IsSpecialName || IgnoredMethods.Contains(m.Name))
                            continue;
                        MethodBody body;
                        try { body = m.GetMethodBody(); }
                        catch (Exception) { continue; }
                        if (body == null)
                            continue;
                        bool lifecycle = component && LifecycleMethods.Contains(m.Name);
                        if (!lifecycle && (body.GetILAsByteArray()?.Length ?? 0) < MinHelperIlBytes)
                            continue;
                        found.Add(m);
                    }
                }
            }
            return found;
        }

        static bool IsModCommands(Type type)
        {
            for (Type t = type; t != null && t != typeof(object); t = t.BaseType)
                if (t.FullName == "SETestKit.ModCommands")
                    return true;
            return false;
        }

        static string FormatName(MethodInfo m)
        {
            Type type = m.DeclaringType;
            string name = m.Name;
            if (type == null)
                return name;
            // Compiler-generated closure / display class: "<Outer>b__0" inside "<>c" or "<>c__DisplayClass..."
            if (type.Name.StartsWith("<>", StringComparison.Ordinal) && type.DeclaringType != null)
            {
                type = type.DeclaringType;
                int open = name.IndexOf('<'), close = name.IndexOf('>');
                if (open >= 0 && close > open + 1)
                    name = name.Substring(open + 1, close - open - 1) + " (lambda)";
            }
            else if (name.StartsWith("<", StringComparison.Ordinal))
            {
                int close = name.IndexOf('>');
                if (close > 1)
                    name = name.Substring(1, close - 1) + " (lambda)";
            }
            return type.Name + "." + name;
        }

        static string Compact(double value)
        {
            if (value >= 1e6) return (value / 1e6).ToString("0.##", CultureInfo.InvariantCulture) + "M";
            if (value >= 1e4) return (value / 1e3).ToString("0.#", CultureInfo.InvariantCulture) + "k";
            if (value >= 1e3) return (value / 1e3).ToString("0.##", CultureInfo.InvariantCulture) + "k";
            return Math.Round(value).ToString("0", CultureInfo.InvariantCulture);
        }

        static string FormatTime(double us)
        {
            if (us >= 1000) return (us / 1000.0).ToString("0.##", CultureInfo.InvariantCulture) + "ms";
            if (us >= 10) return us.ToString("0.#", CultureInfo.InvariantCulture) + "us";
            return us.ToString("0.##", CultureInfo.InvariantCulture) + "us";
        }

        static string FormatBytes(double bytes)
        {
            if (bytes >= 1024 * 1024) return (bytes / (1024 * 1024)).ToString("0.##", CultureInfo.InvariantCulture) + "MB";
            if (bytes >= 1024) return (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + "KB";
            return Math.Round(bytes).ToString("0", CultureInfo.InvariantCulture) + "B";
        }

        // ---- platform counters ---------------------------------------------------------------------

        static void ClosePerfFds()
        {
            if (!OperatingSystem.IsLinux())
                return;
            foreach (ThreadState s in allThreads)
                if (s.PerfFd > 0)
                    close(s.PerfFd);
        }

        static long ReadWork(int perfFd)
        {
            if (perfFd > 0)
            {
                long count = 0;
                read(perfFd, ref count, 8);
                return count;
            }
            if (OperatingSystem.IsWindows())
            {
                ulong cycles;
                if (QueryThreadCycleTime(GetCurrentThread(), out cycles))
                    return (long)cycles;
            }
            return ReadCpuNs();
        }

        static long ReadCpuNs()
        {
            if (OperatingSystem.IsLinux())
            {
                Timespec ts;
                if (clock_gettime(ClockThreadCputimeId, out ts) == 0)
                    return ts.Sec * 1_000_000_000L + ts.Nsec;
            }
            return (long)(Stopwatch.GetTimestamp() * (1_000_000_000.0 / Stopwatch.Frequency));
        }

        static int OpenPerf()
        {
            if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                return -1;
            var attributes = new byte[128];                                  // perf_event_attr
            BitConverter.GetBytes(128).CopyTo(attributes, 4);                // its size
            BitConverter.GetBytes(1L).CopyTo(attributes, 8);                 // PERF_COUNT_HW_INSTRUCTIONS
            BitConverter.GetBytes(1L << 5 | 1L << 6).CopyTo(attributes, 40); // exclude_kernel | exclude_hv
            return (int)syscall(298, attributes, 0, -1, -1, 0);
        }

        const int ClockThreadCputimeId = 3;

        [StructLayout(LayoutKind.Sequential)]
        struct Timespec { public long Sec; public long Nsec; }

        [DllImport("libc")] static extern long syscall(long number, byte[] attributes, int pid, int cpu, int group, long flags);
        [DllImport("libc")] static extern long read(int file, ref long value, long size);
        [DllImport("libc")] static extern int close(int file);
        [DllImport("libc")] static extern int clock_gettime(int clkId, out Timespec tp);

        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")] static extern bool QueryThreadCycleTime(IntPtr threadHandle, out ulong cycleTime);
    }
}
