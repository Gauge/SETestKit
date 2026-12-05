using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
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
    /// Windows), managed allocations, and the top methods/components.
    ///
    /// Uses native entry-point detours that call the original unmodified JITted code via a trampoline, never copying
    /// or rewriting a mod's IL. Methods whose ABI cannot be forwarded safely by a static trampoline are left untouched
    /// and counted with their caller. Everything is unpatched immediately after measuring (zero idle overhead).
    /// </summary>
    internal static class Profiler
    {
        const long CostId = 5354446978;
        const int MinHelperIlBytes = 32;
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
            public long ChildCalls;
            public long EntryWork;
            public long EntryCpuNs;
        }

        struct MethodStat
        {
            public long Calls;
            public long SelfWatch;
            public long SelfAlloc;
            public long ChildCalls;
        }

        sealed class ThreadState
        {
            public readonly Frame[] Stack = new Frame[MaxDepth];
            public readonly MethodStat[] Stats;
            public readonly int PerfFd;
            public int Depth;
            public int Overflow;
            public long TopCalls;
            public long NestedCalls;
            public long TotalWork;
            public long TotalCpuNs;
            public long TotalAlloc;

            public ThreadState(int methodCount)
            {
                Stats = new MethodStat[methodCount];
                PerfFd = OpenPerf();
            }

            public void Clear()
            {
                TopCalls = 0;
                NestedCalls = 0;
                TotalWork = 0;
                TotalCpuNs = 0;
                TotalAlloc = 0;
                Array.Clear(Stats, 0, Stats.Length);
            }
        }

        static bool registered;
        static volatile bool active;
        static IntPtr[] trampolines = Array.Empty<IntPtr>();
        static string[] methodNames = Array.Empty<string>();
        static readonly List<IDisposable> activeDetours = new List<IDisposable>();
        static readonly List<DynamicMethod> keepAlive = new List<DynamicMethod>();
        static ConcurrentBag<ThreadState> allThreads = new ConcurrentBag<ThreadState>();
        [ThreadStatic] static ThreadState threadState;
        static int generation;
        [ThreadStatic] static int threadGeneration;

        // Calibrated per-call overhead of Enter + Leave + trampoline
        static double topWorkOverhead, topCpuOverhead;
        static double nestedWorkOverhead, nestedCpuOverhead, nestedWatchOverhead;

        // MonoMod.Core reflection (bundled inside 0Harmony.dll)
        static object platformTriple, detourFactory;
        static MethodInfo ptCompile, ptGetBody, ptPin, dfCreateNative;
        static PropertyInfo ndOrigEntrypoint;
        static bool detourApiReady;

        static readonly MethodInfo EnterMethod = typeof(Profiler).GetMethod(nameof(Enter), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo LeaveMethod = typeof(Profiler).GetMethod(nameof(Leave), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly FieldInfo TrampolinesField = typeof(Profiler).GetField(nameof(trampolines), BindingFlags.Static | BindingFlags.NonPublic);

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
            for (int i = activeDetours.Count - 1; i >= 0; i--)
            {
                try { activeDetours[i].Dispose(); }
                catch (Exception) { }
            }
            activeDetours.Clear();
            keepAlive.Clear();
            ClosePerfFds();
            trampolines = Array.Empty<IntPtr>();
            methodNames = Array.Empty<string>();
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
                    Start(string.Equals(arg, "all", StringComparison.OrdinalIgnoreCase));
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

        static bool InitDetourApi()
        {
            if (detourApiReady)
                return true;
            try
            {
                Assembly harmAsm = typeof(Harmony).Assembly;
                Type ptType = harmAsm.GetType("MonoMod.Core.Platforms.PlatformTriple");
                Type dfType = harmAsm.GetType("MonoMod.Core.DetourFactory");
                Type idfType = harmAsm.GetType("MonoMod.Core.IDetourFactory");
                Type ndType = harmAsm.GetType("MonoMod.Core.ICoreNativeDetour");
                if (ptType == null || dfType == null || idfType == null || ndType == null)
                    return false;
                platformTriple = ptType.GetProperty("Current")?.GetValue(null);
                detourFactory = dfType.GetProperty("Current")?.GetValue(null);
                ptCompile = ptType.GetMethod("Compile");
                ptGetBody = ptType.GetMethod("GetNativeMethodBody");
                ptPin = ptType.GetMethod("PinMethodIfNeeded");
                dfCreateNative = dfType.GetMethod("CreateNativeDetour", new[] { idfType, typeof(IntPtr), typeof(IntPtr), typeof(bool) });
                ndOrigEntrypoint = ndType.GetProperty("OrigEntrypoint");
                detourApiReady = platformTriple != null && detourFactory != null
                    && ptCompile != null && ptGetBody != null && ptPin != null && dfCreateNative != null && ndOrigEntrypoint != null;
            }
            catch (Exception)
            {
                detourApiReady = false;
            }
            return detourApiReady;
        }

        static void Start(bool allMods)
        {
            Reset();
            if (!InitDetourApi())
                return;

            List<MethodInfo> methods = FindModMethods(allMods);
            // Reserve 2 extra slots at the end for calibration probes (never reported in top).
            int modCount = methods.Count;
            int probeLeafId = modCount;
            int probeOuterId = modCount + 1;
            MethodInfo probeLeaf = typeof(Profiler).GetMethod(nameof(CalibrationLeaf), BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo probeOuter = typeof(Profiler).GetMethod(nameof(CalibrationOuter), BindingFlags.Static | BindingFlags.NonPublic);

            methodNames = methods.Select(FormatName).ToArray();
            trampolines = new IntPtr[modCount + 2];

            var patchedAddrs = new HashSet<IntPtr>();
            for (int i = 0; i < modCount; i++)
                TryDetour(methods[i], i, patchedAddrs);

            bool leafPatched = TryDetour(probeLeaf, probeLeafId, patchedAddrs);
            bool outerPatched = TryDetour(probeOuter, probeOuterId, patchedAddrs);

            active = true;
            Calibrate(leafPatched, outerPatched);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void CalibrationLeaf() { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void CalibrationOuter(int count)
        {
            for (int i = 0; i < count; i++)
                CalibrationLeaf();
        }

        static void Calibrate(bool leafPatched, bool outerPatched)
        {
            topWorkOverhead = topCpuOverhead = nestedWorkOverhead = nestedCpuOverhead = nestedWatchOverhead = 0;
            if (!leafPatched)
                return;

            // Warmup JIT and ThreadState
            for (int i = 0; i < 64; i++)
                CalibrationLeaf();
            if (outerPatched)
                CalibrationOuter(64);

            ThreadState s = GetThreadState();
            const int TopRuns = 200;
            s.Clear();
            for (int i = 0; i < TopRuns; i++)
                CalibrationLeaf();
            if (s.TopCalls >= TopRuns)
            {
                topWorkOverhead = s.TotalWork / (double)s.TopCalls;
                topCpuOverhead = s.TotalCpuNs / (double)s.TopCalls;
            }

            if (outerPatched)
            {
                const int NestedRuns = 400;
                s.Clear();
                CalibrationOuter(NestedRuns);
                if (s.NestedCalls >= NestedRuns)
                {
                    nestedWorkOverhead = Math.Max(0, (s.TotalWork - topWorkOverhead) / s.NestedCalls);
                    nestedCpuOverhead = Math.Max(0, (s.TotalCpuNs - topCpuOverhead) / s.NestedCalls);
                    int outerId = methodNames.Length + 1;
                    if (outerId < s.Stats.Length && s.Stats[outerId].ChildCalls > 0)
                        nestedWatchOverhead = s.Stats[outerId].SelfWatch / (double)s.Stats[outerId].ChildCalls;
                }
            }
            s.Clear();
        }

        static bool TryDetour(MethodInfo m, int id, HashSet<IntPtr> patchedAddrs)
        {
            try
            {
                var pinOrig = ptPin.Invoke(platformTriple, new object[] { m }) as IDisposable;
                ptCompile.Invoke(platformTriple, new object[] { m });
                IntPtr origPtr = (IntPtr)ptGetBody.Invoke(platformTriple, new object[] { m });
                if (origPtr == IntPtr.Zero || !patchedAddrs.Add(origPtr))
                {
                    pinOrig?.Dispose();
                    return false;
                }

                DynamicMethod dm = BuildWrapper(m, id);
                var pinWrap = ptPin.Invoke(platformTriple, new object[] { dm }) as IDisposable;
                ptCompile.Invoke(platformTriple, new object[] { dm });
                IntPtr wrapPtr = (IntPtr)ptGetBody.Invoke(platformTriple, new object[] { dm });
                if (wrapPtr == IntPtr.Zero)
                {
                    pinWrap?.Dispose();
                    pinOrig?.Dispose();
                    return false;
                }

                var detour = (IDisposable)dfCreateNative.Invoke(null, new object[] { detourFactory, origPtr, wrapPtr, true });
                IntPtr tramp = (IntPtr)ndOrigEntrypoint.GetValue(detour);
                if (tramp == IntPtr.Zero)
                {
                    detour.Dispose();
                    pinWrap?.Dispose();
                    pinOrig?.Dispose();
                    return false;
                }

                trampolines[id] = tramp;
                keepAlive.Add(dm);
                if (pinOrig != null) activeDetours.Add(pinOrig);
                if (pinWrap != null) activeDetours.Add(pinWrap);
                activeDetours.Add(detour);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Tiny static wrapper: Enter(id); try { calli trampolines[id](args...); } finally { Leave(); }.
        /// Never inspects or copies the target method's IL.
        /// </summary>
        static DynamicMethod BuildWrapper(MethodInfo m, int id)
        {
            ParameterInfo[] ps = m.GetParameters();
            var paramTypes = new Type[ps.Length + (m.IsStatic ? 0 : 1)];
            int offset = 0;
            if (!m.IsStatic)
                paramTypes[offset++] = m.DeclaringType;
            for (int i = 0; i < ps.Length; i++)
                paramTypes[offset + i] = ps[i].ParameterType;

            var dm = new DynamicMethod("setk_prof_" + id, m.ReturnType, paramTypes, typeof(Profiler).Module, true);
            ILGenerator il = dm.GetILGenerator();

            bool hasRet = m.ReturnType != typeof(void);
            LocalBuilder retLocal = hasRet ? il.DeclareLocal(m.ReturnType) : null;

            il.Emit(OpCodes.Ldc_I4, id);
            il.Emit(OpCodes.Call, EnterMethod);
            il.BeginExceptionBlock();
            for (int i = 0; i < paramTypes.Length; i++)
                il.Emit(OpCodes.Ldarg, i);
            il.Emit(OpCodes.Ldsfld, TrampolinesField);
            il.Emit(OpCodes.Ldc_I4, id);
            il.Emit(OpCodes.Ldelem_I);
            il.EmitCalli(OpCodes.Calli, CallingConventions.Standard, m.ReturnType, paramTypes, null);
            if (hasRet)
                il.Emit(OpCodes.Stloc, retLocal);
            il.BeginFinallyBlock();
            il.Emit(OpCodes.Call, LeaveMethod);
            il.EndExceptionBlock();
            if (hasRet)
                il.Emit(OpCodes.Ldloc, retLocal);
            il.Emit(OpCodes.Ret);
            return dm;
        }

        static void Begin()
        {
            foreach (ThreadState s in allThreads)
                s.Clear();
        }

        static void Stop(int ticks, Dictionary<string, string> reply)
        {
            active = false;
            for (int i = activeDetours.Count - 1; i >= 0; i--)
            {
                try { activeDetours[i].Dispose(); }
                catch (Exception) { }
            }
            activeDetours.Clear();
            keepAlive.Clear();

            long totalWork = 0, totalCpuNs = 0, totalAlloc = 0, topCalls = 0, nestedCalls = 0;
            int modCount = methodNames.Length;
            var merged = new MethodStat[modCount];
            bool anyPerf = false;

            foreach (ThreadState s in allThreads)
            {
                if (s.PerfFd > 0)
                    anyPerf = true;
                totalWork += s.TotalWork;
                totalCpuNs += s.TotalCpuNs;
                totalAlloc += s.TotalAlloc;
                topCalls += s.TopCalls;
                nestedCalls += s.NestedCalls;
                int count = Math.Min(modCount, s.Stats.Length);
                for (int i = 0; i < count; i++)
                {
                    merged[i].Calls += s.Stats[i].Calls;
                    merged[i].SelfWatch += s.Stats[i].SelfWatch;
                    merged[i].SelfAlloc += s.Stats[i].SelfAlloc;
                    merged[i].ChildCalls += s.Stats[i].ChildCalls;
                }
            }

            // Subtract calibrated profiler overhead (Enter + Leave + trampoline).
            double netWork = Math.Max(0, totalWork - topCalls * topWorkOverhead - nestedCalls * nestedWorkOverhead);
            double netCpuNs = Math.Max(0, totalCpuNs - topCalls * topCpuOverhead - nestedCalls * nestedCpuOverhead);

            string workUnit = anyPerf ? "insn" : OperatingSystem.IsWindows() ? "cycles" : "ns";
            double usPerTick = netCpuNs / 1000.0 / ticks;
            double workPerTick = netWork / ticks;
            double bytesPerTick = totalAlloc / (double)ticks;

            // Aggregate by display name (e.g. multiple lambdas in the same method)
            var byName = new Dictionary<string, (long calls, double selfWatch, long selfAlloc)>(StringComparer.Ordinal);
            double sumSelfWatch = 0;
            for (int i = 0; i < modCount; i++)
            {
                if (merged[i].Calls == 0)
                    continue;
                double netSelf = Math.Max(0, merged[i].SelfWatch - merged[i].ChildCalls * nestedWatchOverhead);
                sumSelfWatch += netSelf;
                string name = methodNames[i];
                (long calls, double selfWatch, long selfAlloc) cur;
                byName.TryGetValue(name, out cur);
                byName[name] = (cur.calls + merged[i].Calls, cur.selfWatch + netSelf, cur.selfAlloc + merged[i].SelfAlloc);
            }

            var ranked = byName
                .OrderByDescending(kv => sumSelfWatch > 0 ? kv.Value.selfWatch : kv.Value.selfAlloc)
                .ThenByDescending(kv => kv.Value.selfAlloc)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(TopCount)
                .ToList();

            var topParts = new List<string>(ranked.Count);
            foreach (var kv in ranked)
            {
                double share = sumSelfWatch > 0 ? kv.Value.selfWatch / sumSelfWatch : 0;
                double mWork = workPerTick * share;
                double mUs = usPerTick * share;
                double mBytes = kv.Value.selfAlloc / (double)ticks;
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
            trampolines = Array.Empty<IntPtr>();
            methodNames = Array.Empty<string>();
            allThreads = new ConcurrentBag<ThreadState>();
            generation++;
        }

        static ThreadState GetThreadState()
        {
            if (threadState == null || threadGeneration != generation)
            {
                threadState = new ThreadState(methodNames.Length + 2);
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
            f.ChildCalls = 0;
            f.StartAlloc = GC.GetAllocatedBytesForCurrentThread();
            if (s.Depth == 1)
                f.EntryCpuNs = ReadCpuNs();
            f.StartWatch = Stopwatch.GetTimestamp();
            if (s.Depth == 1)
                f.EntryWork = ReadWork(s.PerfFd);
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
            bool isTop = s.Depth == 1;
            long endWork = isTop ? ReadWork(s.PerfFd) : 0;
            long endWatch = Stopwatch.GetTimestamp();
            long endCpu = isTop ? ReadCpuNs() : 0;
            long endAlloc = GC.GetAllocatedBytesForCurrentThread();
            ref Frame f = ref s.Stack[--s.Depth];
            long dWatch = Math.Max(0, endWatch - f.StartWatch);
            long dAlloc = Math.Max(0, endAlloc - f.StartAlloc);
            if (isTop)
            {
                s.TopCalls++;
                s.TotalWork += Math.Max(0, endWork - f.EntryWork);
                s.TotalCpuNs += Math.Max(0, endCpu - f.EntryCpuNs);
                s.TotalAlloc += dAlloc;
            }
            else
            {
                s.NestedCalls++;
                ref Frame parent = ref s.Stack[s.Depth - 1];
                parent.ChildWatch += dWatch;
                parent.ChildAlloc += dAlloc;
                parent.ChildCalls++;
            }
            if (f.MethodId >= 0 && f.MethodId < s.Stats.Length)
            {
                ref MethodStat ms = ref s.Stats[f.MethodId];
                ms.Calls++;
                ms.SelfWatch += Math.Max(0, dWatch - f.ChildWatch);
                ms.SelfAlloc += Math.Max(0, dAlloc - f.ChildAlloc);
                ms.ChildCalls += f.ChildCalls;
            }
        }

        static List<MethodInfo> FindModMethods(bool allMods)
        {
            var found = new List<MethodInfo>();
            MySession session = MySession.Static;
            var scripts = session?.ScriptManager?.Scripts;
            if (scripts == null)
                return found;

            // Default: only the mod under test (the first non-bridge mod in the world).
            string primaryMod = null;
            if (!allMods && session.Mods != null)
            {
                foreach (var mod in session.Mods)
                {
                    if (!string.IsNullOrEmpty(mod.Name) && mod.Name.IndexOf("SETestKitBridge", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        primaryMod = mod.Name;
                        break;
                    }
                }
            }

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
                if (primaryMod != null)
                {
                    string ownerMod;
                    if (Scripting.AssemblyMods.TryGetValue(assembly, out ownerMod))
                    {
                        if (!string.Equals(ownerMod, primaryMod, StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    else if (!key.StartsWith(primaryMod + "_", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(key, primaryMod, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                foreach (Type type in types)
                {
                    if (type.IsInterface || type.IsEnum || type.IsValueType || type.IsGenericType
                        || typeof(Delegate).IsAssignableFrom(type) || IsModCommands(type))
                        continue;
                    bool component = typeof(MySessionComponentBase).IsAssignableFrom(type)
                        || typeof(MyGameLogicComponent).IsAssignableFrom(type)
                        || typeof(MyTextSurfaceScriptBase).IsAssignableFrom(type);
                    foreach (MethodInfo m in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (!CanDetourSafely(m, component))
                            continue;
                        found.Add(m);
                    }
                }
            }
            return found;
        }

        static bool CanDetourSafely(MethodInfo m, bool component)
        {
            if (m.IsAbstract || m.IsGenericMethod || m.IsSpecialName || IgnoredMethods.Contains(m.Name))
                return false;
            if ((m.CallingConvention & CallingConventions.VarArgs) != 0)
                return false;
            // Instance methods returning a struct use a hidden retbuf parameter whose register order differs
            // from static methods; leave them unpatched so they are counted with their caller.
            Type ret = m.ReturnType;
            if (ret.IsByRef || ret.IsByRefLike || ret.IsPointer)
                return false;
            if (!m.IsStatic && ret != typeof(void) && ret.IsValueType && !ret.IsPrimitive && !ret.IsEnum)
                return false;
            foreach (ParameterInfo p in m.GetParameters())
            {
                Type pt = p.ParameterType;
                if (pt.IsByRef || pt.IsByRefLike || pt.IsPointer)
                    return false;
            }
            MethodBody body;
            try { body = m.GetMethodBody(); }
            catch (Exception) { return false; }
            if (body == null)
                return false;
            bool lifecycle = component && LifecycleMethods.Contains(m.Name);
            return lifecycle || (body.GetILAsByteArray()?.Length ?? 0) >= MinHelperIlBytes;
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
