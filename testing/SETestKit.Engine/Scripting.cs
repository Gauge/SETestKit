using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Game.World;
using VRage;
using VRage.FileSystem;
using VRage.Game;
using VRage.Game.Components;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Scripting;
using VRage.Scripting.Rewriters;
using VRage.Utils;

namespace SETestKit.Testing
{
    /// <summary>
    /// Compiles mods and programmable blocks with the game's own compiler, with line numbers for exceptions.
    /// Compiled assemblies are cached in memory and in the temporary folder by source hash; each load creates a fresh
    /// assembly instance. It does not check the whitelist: setk check does.
    /// </summary>
    internal sealed class Scripting : IVRageScripting
    {
        const int CacheFormatVersion = 1;

        static readonly ConcurrentDictionary<string, (byte[] code, byte[] symbols)> MemoryCache = new ConcurrentDictionary<string, (byte[] code, byte[] symbols)>(StringComparer.Ordinal);
        static string binaryStamp;

        IVRageScripting real;
        Action pendingInitialize;
        string[] preprocessorSymbols = Array.Empty<string>();

        /// <summary>Ready-made assemblies by mod folder: what a unit test hands over instead of scripts to compile.</summary>
        internal static readonly Dictionary<string, Assembly> Compiled = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);

        IVRageScripting Raw()
        {
            return real ?? (real = MyVRageScripting.Create());
        }

        IVRageScripting Initialized()
        {
            Raw();
            if (pendingInitialize != null)
            {
                Action action = pendingInitialize;
                pendingInitialize = null;
                action();
            }
            return real;
        }

        public bool IsRuntimeCompilationSupported { get { return true; } }
        public IVSTAssemblyProvider VSTAssemblyProvider { get { return Raw().VSTAssemblyProvider; } }
        public IMyWhitelistBatch OpenWhitelistBatch() { return Initialized().OpenWhitelistBatch(); }
        public void ClearWhitelist() { if (real != null && pendingInitialize == null) real.ClearWhitelist(); }
        public Script GetIngameScript(string code, string className, string inheritance) { return Initialized().GetIngameScript(code, className, inheritance); }
        public bool ReportIncorrectBehaviour(MyStringId rule) { return false; }
        public IEnumerable<MyTuple<string, MyStringId>> GetWatchdogWarnings() { return new MyTuple<string, MyStringId>[0]; }
        public IMyIngameScripting GetModAPIScriptingHandle() { return Raw().GetModAPIScriptingHandle(); }
        public void ClearCachedTypesForAssembly(Assembly assembly) { if (real != null) real.ClearCachedTypesForAssembly(assembly); }

        public void Initialize(Thread thread, IEnumerable<string> assemblies, Type[] types, string[] symbols, string diagnostics, bool pdbs)
        {
            string[] savedAssemblies = assemblies.ToArray();
            preprocessorSymbols = symbols ?? Array.Empty<string>();
            pendingInitialize = () =>
            {
                string runtime = Path.GetDirectoryName(typeof(object).Assembly.Location);
                IEnumerable<string> all = savedAssemblies.Where(File.Exists)
                    .Concat(Directory.GetFiles(runtime, "System*.dll").Where(Managed))
                    .Append(Path.Combine(runtime, "netstandard.dll"))
                    .Append(Path.Combine(runtime, "mscorlib.dll"));
                real.Initialize(thread, all.GroupBy(Path.GetFileName).Select(same => same.First()).ToList(), types, preprocessorSymbols, null, false);
            };
        }

        static bool Managed(string file)
        {
            try { return AssemblyName.GetAssemblyName(file) != null; }
            catch (BadImageFormatException) { return false; }
        }

        public Task<Assembly> CompileAsync(MyApiTarget target, string name, IEnumerable<Script> scripts, out List<Message> messages, string friendlyName, bool debug = false, bool trackMemory = false)
        {
            messages = new List<Message>();
            Script[] list = scripts.ToArray();
            string key = CacheKey(target, name, list);
            (byte[] code, byte[] symbols) cached;
            if (TryLoadCached(key, out cached))
                return Task.FromResult(Assembly.Load(cached.code, cached.symbols));

            Initialized();
            var compilation = MyScriptCompiler.Static.CreateCompilation(name, list, true);
            compilation = compilation.WithOptions(compilation.Options.WithConcurrentBuild(false));
            if (target == MyApiTarget.Mod)
                foreach (SyntaxTree tree in compilation.SyntaxTrees)
                    compilation = compilation.ReplaceSyntaxTree(tree, ProtoTagRewriter.Rewrite(compilation, tree));
            using (var code = new MemoryStream())
            using (var symbols = new MemoryStream())
            {
                var result = compilation.Emit(code, symbols, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb));
                foreach (Diagnostic problem in result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
                {
                    var place = problem.Location.GetMappedLineSpan();
                    messages.Add(new Message(true, place.Path + "(" + (place.StartLinePosition.Line + 1) + "): " + problem.GetMessage()));
                }
                if (!result.Success)
                    return Task.FromResult<Assembly>(null);
                byte[] codeBytes = code.ToArray();
                byte[] symbolBytes = symbols.ToArray();
                SaveCached(key, codeBytes, symbolBytes);
                return Task.FromResult(Assembly.Load(codeBytes, symbolBytes));
            }
        }

        string CacheKey(MyApiTarget target, string name, Script[] scripts)
        {
            using (var sha = SHA256.Create())
            {
                var builder = new StringBuilder(4096);
                builder.Append(CacheFormatVersion).Append('|').Append((int)target).Append('|').Append(name).Append('\n');
                builder.Append(GameBinaryStamp()).Append('\n');
                foreach (string symbol in preprocessorSymbols)
                    builder.Append(symbol).Append(';');
                builder.Append('\n');
                foreach (Script script in scripts)
                    builder.Append(script.Name).Append('\0').Append(script.Code).Append('\0');
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(builder.ToString()));
                return BitConverter.ToString(hash, 0, 12).Replace("-", "").ToLowerInvariant();
            }
        }

        static string GameBinaryStamp()
        {
            if (binaryStamp != null)
                return binaryStamp;
            var builder = new StringBuilder();
            foreach (string binary in new[] { "Sandbox.Game.dll", "Sandbox.Common.dll", "VRage.dll", "VRage.Game.dll", "VRage.Library.dll", "VRage.Math.dll", "SpaceEngineers.Game.dll", "SpaceEngineers.ObjectBuilders.dll" })
            {
                string file = Path.Combine(Natives.Game, binary);
                if (!File.Exists(file))
                    continue;
                var info = new FileInfo(file);
                builder.Append(binary).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append(';');
            }
            return binaryStamp = builder.ToString();
        }

        static string CacheFile(string key)
        {
            return Path.Combine(Path.GetTempPath(), "setk-engine-" + Environment.UserName, "scripts", key + ".bin");
        }

        static bool TryLoadCached(string key, out (byte[] code, byte[] symbols) cached)
        {
            if (MemoryCache.TryGetValue(key, out cached))
                return true;
            string file = CacheFile(key);
            if (!File.Exists(file))
                return false;
            try
            {
                using (var stream = new MemoryStream(File.ReadAllBytes(file), false))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadInt32() != CacheFormatVersion)
                        return false;
                    int codeLength = reader.ReadInt32();
                    byte[] code = reader.ReadBytes(codeLength);
                    int symbolLength = reader.ReadInt32();
                    byte[] symbols = reader.ReadBytes(symbolLength);
                    if (code.Length != codeLength || symbols.Length != symbolLength)
                        return false;
                    cached = (code, symbols);
                    MemoryCache[key] = cached;
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        static void SaveCached(string key, byte[] code, byte[] symbols)
        {
            MemoryCache[key] = (code, symbols);
            string file = CacheFile(key);
            if (File.Exists(file))
                return;
            string folder = Path.GetDirectoryName(file);
            Directory.CreateDirectory(folder);
            string temporary = file + "." + Environment.ProcessId;
            try
            {
                using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(CacheFormatVersion);
                    writer.Write(code.Length);
                    writer.Write(code);
                    writer.Write(symbols.Length);
                    writer.Write(symbols);
                }
                try { File.Move(temporary, file); }
                catch (IOException) { try { File.Delete(temporary); } catch (IOException) { } }
            }
            catch (Exception)
            {
                try { File.Delete(temporary); } catch (IOException) { }
            }
        }

        /// <summary>What MyScriptManager.LoadScripts does for each mod; that one only understands Windows paths.</summary>
        internal static void LoadMods(MySession session)
        {
            var manager = session.ScriptManager;
            foreach (MyObjectBuilder_Checkpoint.ModItem mod in session.Mods)
            {
                var context = (MyModContext)mod.GetModContext();
                Assembly ready;
                if (Compiled.TryGetValue(mod.Name, out ready))
                    manager.AddAssembly(context, MyStringId.GetOrCompute(ready.FullName), ready);
                string scripts = Path.Combine(mod.GetPath(), "Data", "Scripts");
                if (ready != null || !Directory.Exists(scripts))
                    continue;
                foreach (string folder in Directory.GetDirectories(scripts).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    string[] files = Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories);
                    if (files.Length > 0)       // the game starts session components of a mod's first assembly only
                        manager.Compile(files, Path.Combine(MyFileSystem.ModsPath, MyScriptManager.GetAssemblyName(context, Path.GetFileName(folder))), false, context);
                }
            }
            foreach (Assembly assembly in manager.Scripts.Values)
            {
                MyObjectBuilderType.RegisterFromAssembly(assembly);
                MyComponentFactory.Static.RegisterFromAssembly(assembly);
                MyComponentTypeFactory.Static.RegisterFromAssembly(assembly);
                MyObjectBuilderSerializerKeen.RegisterFromAssembly(assembly);
            }
            Sandbox.Game.GameSystems.TextSurfaceScripts.MyTextSurfaceScriptFactory.LoadScripts();
            VRage.Game.Entity.UseObject.MyUseObjectFactory.RegisterAssemblyTypes(manager.Scripts.Values.ToArray());
        }
    }
}
