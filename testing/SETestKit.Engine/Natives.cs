using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MethodBody = Mono.Cecil.Cil.MethodBody;

namespace SETestKit.Testing
{
    /// <summary>
    /// The game reaches native code through three thin assemblies (Wrappers). This makes local
    /// copies of them, from this machine's own game, in which every native call goes to C# instead:
    ///   1. to the method of the same name in Physics, if there is one;
    ///   2. X_Create, X_Clone: a new block of zeroed memory;
    ///   3. X_SetY(object, value) and X_GetY(object): the value is remembered;
    ///   4. anything else: nothing happens, the result is 0.
    /// It also precompiles the hottest game assemblies with crossgen2 beside those copies so startup needs less compilation work.
    /// </summary>
    internal static class Natives
    {
        internal static readonly string[] Wrappers = { "HavokWrapper", "VRage.NativeWrapper", "RecastDetourWrapper" };
        static readonly string[] Precompiled =
        {
            "Sandbox.Game",
            "VRage.Game",
            "SpaceEngineers.Game",
            "SpaceEngineers.ObjectBuilders",
            "VRage.Math",
            "Sandbox.Graphics",
            "VRage.Render",
            "ProtoBuf.Net",
            "ProtoBuf.Net.Core",
            "Sandbox.Common",
        };
        static readonly object PrecompileLock = new object();
        static string game, copies, precompiled;
        static bool precompiledChecked;

        [ModuleInitializer]
        internal static void Start()
        {
            AssemblyLoadContext.Default.Resolving += (context, name) => Find(context, name);
        }

        internal static string Game
        {
            get
            {
                if (game == null)
                    game = Environment.GetEnvironmentVariable("SETK_BIN64") ?? AppDomain.CurrentDomain.GetAssemblies().SelectMany(Metadata).FirstOrDefault(Directory.Exists);
                if (game == null)
                    throw new InvalidOperationException("Space Engineers not found: import SETestKit/testing/SETestKit.props, or set SETK_BIN64.");
                return game;
            }
        }

        static IEnumerable<string> Metadata(Assembly assembly)
        {
            if (assembly.IsDynamic)
                return new string[0];
            return assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Where(a => a.Key == "SetkGameBin").Select(a => a.Value);
        }

        static Assembly Find(AssemblyLoadContext context, AssemblyName name)
        {
            string assemblyName = name.Name;
            if (Array.IndexOf(Wrappers, assemblyName) >= 0)
            {
                string wrapped = Path.Combine(Copies(), assemblyName + ".dll");
                return File.Exists(wrapped) ? context.LoadFromAssemblyPath(wrapped) : null;
            }
            if (Array.IndexOf(Precompiled, assemblyName) >= 0)
            {
                string readyFolder = ReadyToRun();
                if (readyFolder != null)
                {
                    string ready = Path.Combine(readyFolder, assemblyName + ".dll");
                    if (File.Exists(ready))
                        return context.LoadFromAssemblyPath(ready);
                }
            }
            string file = Path.Combine(Game, assemblyName + ".dll");
            return File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
        }

        /// <summary>Where ReadyToRun copies of the hottest game assemblies live, built once per game update.</summary>
        static string ReadyToRun()
        {
            if (precompiledChecked)
                return precompiled;
            lock (PrecompileLock)
            {
                if (precompiledChecked)
                    return precompiled;
                try
                {
                    precompiled = PrepareReadyToRun();
                }
                catch (Exception)
                {
                    precompiled = null;
                }
                precompiledChecked = true;
                return precompiled;
            }
        }

        static string PrepareReadyToRun()
        {
            string tool = FindCrossgen();
            if (tool == null)
                return null;
            string operatingSystem = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows" : RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "linux" : null;
            string architecture = RuntimeInformation.OSArchitecture == Architecture.X64 ? "x64" : RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : null;
            if (operatingSystem == null || architecture == null)
                return null;

            string stamp = ReadyToRunStamp(tool, operatingSystem, architecture);
            string folder = Path.Combine(Path.GetTempPath(), "setk-engine-" + Environment.UserName, "ready-" + stamp);
            if (Directory.Exists(folder))
                return folder;

            string runtime = Path.GetDirectoryName(typeof(object).Assembly.Location);
            string making = folder + "." + Environment.ProcessId;
            Directory.CreateDirectory(making);
            try
            {
                int concurrency = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
                Parallel.ForEach(Precompiled, new ParallelOptions { MaxDegreeOfParallelism = concurrency }, assembly =>
                {
                    string source = Path.Combine(Game, assembly + ".dll");
                    if (!File.Exists(source))
                        return;
                    string target = Path.Combine(making, assembly + ".dll");
                    if (!RunCrossgen(tool, operatingSystem, architecture, runtime, source, target))
                        try { File.Delete(target); } catch (IOException) { }
                });
                try { Directory.Move(making, folder); }
                catch (IOException) { try { Directory.Delete(making, true); } catch (IOException) { } }
                return folder;
            }
            catch (Exception)
            {
                try { Directory.Delete(making, true); } catch (IOException) { }
                return null;
            }
        }

        static bool RunCrossgen(string tool, string operatingSystem, string architecture, string runtime, string source, string target)
        {
            var start = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("--targetos");
            start.ArgumentList.Add(operatingSystem);
            start.ArgumentList.Add("--targetarch");
            start.ArgumentList.Add(architecture);
            start.ArgumentList.Add("-O");
            start.ArgumentList.Add("--resilient");
            start.ArgumentList.Add("--parallelism");
            start.ArgumentList.Add("2");
            start.ArgumentList.Add("-r");
            start.ArgumentList.Add(Path.Combine(runtime, "*.dll"));
            start.ArgumentList.Add("-r");
            start.ArgumentList.Add(Path.Combine(Game, "*.dll"));
            start.ArgumentList.Add("-o");
            start.ArgumentList.Add(target);
            start.ArgumentList.Add(source);

            using (Process process = Process.Start(start))
            {
                if (process == null)
                    return false;
                Task<string> output = process.StandardOutput.ReadToEndAsync();
                Task<string> error = process.StandardError.ReadToEndAsync();
                process.WaitForExit();
                Task.WaitAll(output, error);
                return process.ExitCode == 0 && File.Exists(target);
            }
        }

        static string FindCrossgen()
        {
            string operatingSystem = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win" : RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "linux" : null;
            string architecture = RuntimeInformation.OSArchitecture == Architecture.X64 ? "x64" : RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : null;
            if (operatingSystem == null || architecture == null)
                return null;
            string executable = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "crossgen2.exe" : "crossgen2";
            string packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
            if (string.IsNullOrEmpty(packages))
                packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
            string root = Path.Combine(packages, "microsoft.netcore.app.crossgen2." + operatingSystem + "-" + architecture);
            if (!Directory.Exists(root))
                return null;
            string majorPrefix = Environment.Version.Major + ".";
            foreach (string versionFolder in Directory.EnumerateDirectories(root).OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase))
            {
                if (!Path.GetFileName(versionFolder).StartsWith(majorPrefix, StringComparison.Ordinal))
                    continue;
                string candidate = Path.Combine(versionFolder, "tools", executable);
                if (File.Exists(candidate))
                    return candidate;
            }
            return null;
        }

        static string ReadyToRunStamp(string tool, string operatingSystem, string architecture)
        {
            using (var sha = SHA256.Create())
            {
                var buffer = new StringBuilder();
                buffer.Append(operatingSystem).Append('|').Append(architecture).Append('|').Append(Environment.Version).Append('\n');
                var toolInfo = new FileInfo(tool);
                buffer.Append(toolInfo.Length).Append('|').Append(toolInfo.LastWriteTimeUtc.Ticks).Append('\n');
                foreach (string assembly in Precompiled)
                {
                    string file = Path.Combine(Game, assembly + ".dll");
                    if (!File.Exists(file))
                        continue;
                    var info = new FileInfo(file);
                    buffer.Append(assembly).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
                }
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(buffer.ToString()));
                return BitConverter.ToString(hash, 0, 8).Replace("-", "").ToLowerInvariant();
            }
        }

        /// <summary>Where the copies are. They are made again when the game or this library changed.</summary>
        static string Copies()
        {
            if (copies != null)
                return copies;
            var sources = Wrappers.Select(w => Path.Combine(Game, w + ".dll")).Append(typeof(Natives).Assembly.Location);
            string stamp = string.Join("-", sources.Select(f => new FileInfo(f)).Select(f => f.Length.ToString("x") + (f.LastWriteTimeUtc.Ticks / 10000000).ToString("x")));
            string folder = Path.Combine(Path.GetTempPath(), "setk-engine-" + Environment.UserName, stamp);
            if (!Directory.Exists(folder))
            {
                string making = folder + "." + Environment.ProcessId;
                Directory.CreateDirectory(making);
                var mine = typeof(Physics).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly).ToDictionary(m => m.Name);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (string wrapper in Wrappers)
                    Copy(Path.Combine(Game, wrapper + ".dll"), Path.Combine(making, wrapper + ".dll"), mine, seen);
                string[] missing = mine.Keys.Where(name => !seen.Contains(name)).OrderBy(n => n, StringComparer.Ordinal).ToArray();
                if (missing.Length > 0)
                    File.WriteAllLines(Path.Combine(making, "missing.txt"), missing);
                try { Directory.Move(making, folder); }
                catch (IOException) { Directory.Delete(making, true); }     // another test process was faster
                foreach (string old in Directory.GetDirectories(Path.GetDirectoryName(folder)))
                    if (Directory.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-1) && !Path.GetFileName(old).StartsWith("ready") && Path.GetFileName(old) != "scripts")
                        try { Directory.Delete(old, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            string missingFile = Path.Combine(folder, "missing.txt");
            if (File.Exists(missingFile))
                foreach (string name in File.ReadAllLines(missingFile))
                    if (!string.IsNullOrWhiteSpace(name))
                        Look.Record("Physics." + name.Trim());
            return copies = folder;
        }

        static void Copy(string source, string target, Dictionary<string, MethodInfo> mine, HashSet<string> seen)
        {
            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(Game);
            using (var assembly = AssemblyDefinition.ReadAssembly(source, new ReaderParameters { AssemblyResolver = resolver }))
            {
                foreach (var method in assembly.MainModule.GetTypes().SelectMany(t => t.Methods).Where(m => m.IsPInvokeImpl).ToList())
                {
                    seen.Add(method.Name);
                    method.PInvokeInfo = null;
                    method.IsPInvokeImpl = false;
                    method.ImplAttributes = Mono.Cecil.MethodImplAttributes.IL | Mono.Cecil.MethodImplAttributes.Managed;
                    method.Body = new MethodBody(method) { InitLocals = true };
                    Write(assembly.MainModule, method, mine);
                }
                assembly.Write(target);
            }
        }

        static void Write(ModuleDefinition module, MethodDefinition method, Dictionary<string, MethodInfo> mine)
        {
            var il = method.Body.GetILProcessor();
            MethodInfo own;
            if (mine.TryGetValue(method.Name, out own))
            {
                var wanted = own.GetParameters();
                for (int i = 0; i < wanted.Length; i++)
                {
                    if (i >= method.Parameters.Count)       // another version of the game
                    {
                        var missing = new VariableDefinition(module.ImportReference(wanted[i].ParameterType));
                        method.Body.Variables.Add(missing);
                        il.Emit(OpCodes.Ldloc, missing);
                        continue;
                    }
                    var given = method.Parameters[i].ParameterType;
                    bool address = wanted[i].ParameterType == typeof(IntPtr) && given.MetadataType != MetadataType.IntPtr;
                    il.Emit(address && !given.IsByReference && !given.IsPointer ? OpCodes.Ldarga : OpCodes.Ldarg, method.Parameters[i]);
                    if (address)
                        il.Emit(OpCodes.Conv_U);
                }
                il.Emit(OpCodes.Call, module.ImportReference(own));
            }
            else if (method.ReturnType.MetadataType != MetadataType.Void || method.Name.Contains("_Set"))
                Guess(module, method, il);
            il.Emit(OpCodes.Ret);
        }

        static void Guess(ModuleDefinition module, MethodDefinition method, ILProcessor il)
        {
            string name = method.Name.Substring(method.Name.IndexOf('_') + 1);
            bool pointer = method.ReturnType.MetadataType == MetadataType.IntPtr;
            bool first = method.Parameters.Count > 0 && method.Parameters[0].ParameterType.MetadataType == MetadataType.IntPtr;
            var store = typeof(Memory);
            if (pointer && (name.StartsWith("Create") || name.StartsWith("Clone")))
                il.Emit(OpCodes.Call, module.ImportReference(store.GetMethod(nameof(Memory.New))));
            else if (first && method.Parameters.Count == 2 && name.StartsWith("Set") && Simple(method.Parameters[1].ParameterType) && method.ReturnType.MetadataType == MetadataType.Void)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldstr, name.Substring(3));
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, Of(module, store.GetMethod(nameof(Memory.Set)), method.Parameters[1].ParameterType));
            }
            else if (first && method.Parameters.Count == 1 && (name.StartsWith("Get") || name.StartsWith("Is")) && Simple(method.ReturnType))
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldstr, name.StartsWith("Get") ? name.Substring(3) : name);
                il.Emit(OpCodes.Call, Of(module, store.GetMethod(nameof(Memory.Get)), method.ReturnType));
            }
            else if (method.ReturnType.MetadataType != MetadataType.Void)
            {
                var zero = new VariableDefinition(method.ReturnType);
                method.Body.Variables.Add(zero);
                il.Emit(OpCodes.Ldloc, zero);
            }
        }

        static MethodReference Of(ModuleDefinition module, MethodInfo open, TypeReference type)
        {
            var closed = new GenericInstanceMethod(module.ImportReference(open));
            closed.GenericArguments.Add(type);
            return closed;
        }

        static bool Simple(TypeReference type)
        {
            return !type.IsByReference && !type.IsPointer && !type.IsArray && type.MetadataType != MetadataType.String && type.MetadataType != MetadataType.Class;
        }
    }
}
