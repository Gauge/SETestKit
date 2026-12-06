using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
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
    /// Compiles mods and programmable blocks with the game's own compiler, with line numbers for exceptions and the time of
    /// day from Clock.
    /// Compiled assemblies are cached in memory and in the temporary folder by source hash; each load creates a fresh
    /// assembly instance. It does not check the whitelist: setk check does.
    /// </summary>
    internal sealed class Scripting : IVRageScripting
    {
        const int CacheFormatVersion = 2;

        static readonly ConcurrentDictionary<string, (byte[] code, byte[] symbols)> MemoryCache = new ConcurrentDictionary<string, (byte[] code, byte[] symbols)>(StringComparer.Ordinal);
        internal static readonly Dictionary<Assembly, string> AssemblyMods = new Dictionary<Assembly, string>();
        static string binaryStamp;

        IVRageScripting real;
        Action pendingInitialize;
        string[] preprocessorSymbols = Array.Empty<string>();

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
            compilation = GameTime(compilation);
            if (target == MyApiTarget.Mod)
                foreach (SyntaxTree tree in compilation.SyntaxTrees)
                    compilation = compilation.ReplaceSyntaxTree(tree, ProtoTagRewriter.Rewrite(compilation, tree));
            using (var code = new MemoryStream())
            using (var symbols = new MemoryStream())
            {
                var result = Emit(compilation, code, symbols);
                bool whole = result.Success;
                for (int i = 0; i < 20 && !result.Success && name.Contains("SETestKitBridge"); i++)
                {
                    compilation = Without(compilation, result.Diagnostics);
                    code.SetLength(0);
                    symbols.SetLength(0);
                    result = Emit(compilation, code, symbols);
                }
                foreach (Diagnostic problem in result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
                    messages.Add(new Message(true, Text(problem)));
                if (!result.Success)
                    return Task.FromResult<Assembly>(null);
                byte[] codeBytes = code.ToArray();
                byte[] symbolBytes = symbols.ToArray();
                if (whole)      // else it says what is missing at every start
                    SaveCached(key, codeBytes, symbolBytes);
                return Task.FromResult(Assembly.Load(codeBytes, symbolBytes));
            }
        }

        static CSharpCompilation GameTime(CSharpCompilation compilation)
        {
            compilation = compilation.AddReferences(MetadataReference.CreateFromFile(typeof(Clock).Assembly.Location));
            foreach (SyntaxTree tree in compilation.SyntaxTrees)
            {
                var reads = tree.GetRoot().DescendantNodes().OfType<MemberAccessExpressionSyntax>().Where(m => m.Name.Identifier.Text == "UtcNow" || m.Name.Identifier.Text == "Now").ToList();
                if (reads.Count == 0)
                    continue;
                SemanticModel model = compilation.GetSemanticModel(tree);
                string clock = "global::" + typeof(Clock).FullName;
                // In $"{DateTime.Now:HH}" the first colon would end the expression: there it goes in parentheses.
                var changes = reads.Where(m => model.GetSymbolInfo(m).Symbol?.ContainingType.ToString() == "System.DateTime")
                    .Select(m => m.Ancestors().OfType<InterpolationSyntax>().Any()
                        ? new TextChange(m.Span, "(" + clock + "." + m.Name.Identifier.Text + ")")
                        : new TextChange(m.Expression.Span, clock));
                compilation = compilation.ReplaceSyntaxTree(tree, tree.WithChangedText(tree.GetText().WithChanges(changes)));
            }
            return compilation;
        }

        static Microsoft.CodeAnalysis.Emit.EmitResult Emit(CSharpCompilation compilation, Stream code, Stream symbols)
        {
            return compilation.Emit(code, symbols, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb));
        }

        static string Text(Diagnostic problem)
        {
            var place = problem.Location.GetMappedLineSpan();
            return place.Path + "(" + (place.StartLinePosition.Line + 1) + "): " + problem.GetMessage();
        }

        /// <summary>
        /// The kit's own mod without what a game update took from it, so that the rest still works. A command or value is not
        /// registered; another method says so when it is called. What that breaks goes in the next round.
        /// </summary>
        static CSharpCompilation Without(CSharpCompilation compilation, IEnumerable<Diagnostic> problems)
        {
            foreach (var inFile in problems.Where(p => p.Severity == DiagnosticSeverity.Error && p.Location.IsInSource).GroupBy(p => p.Location.SourceTree))
            {
                SyntaxNode root = inFile.Key.GetRoot();
                var text = inFile.Key.GetText();
                var changes = new Dictionary<TextSpan, string>();
                foreach (Diagnostic problem in inFile)
                {
                    var around = root.FindNode(problem.Location.SourceSpan).AncestorsAndSelf().ToList();
                    var body = around.LastOrDefault(n => n is BlockSyntax && n.Parent is BaseMethodDeclarationSyntax);
                    bool registers = body != null && Regex.IsMatch(body.ToString(), "\\b(On|Adds)\\(\"");
                    SyntaxNode part = body == null ? around.FirstOrDefault(n => n is MemberDeclarationSyntax || n is UsingDirectiveSyntax) : registers ? around[around.IndexOf(body) - 1] : body;
                    if (part == null || changes.ContainsKey(part.Span))
                        continue;
                    Console.WriteLine("SETestKit: the bridge goes without " + Path.GetFileName(Text(problem)));
                    changes[part.Span] = (part == body ? "{ throw new System.Exception(" + SymbolDisplay.FormatLiteral("not with this version of the game: " + problem.GetMessage(), true) + "); }" : "")
                        + new string('\n', part.ToString().Count(c => c == '\n'));
                }
                var outer = changes.Where(c => !changes.Keys.Any(k => k != c.Key && k.Contains(c.Key))).Select(c => new TextChange(c.Key, c.Value));
                compilation = compilation.ReplaceSyntaxTree(inFile.Key, inFile.Key.WithChangedText(text.WithChanges(outer)));
            }
            return compilation;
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
            AssemblyMods.Clear();
            var manager = session.ScriptManager;
            foreach (MyObjectBuilder_Checkpoint.ModItem mod in session.Mods)
            {
                var context = (MyModContext)mod.GetModContext();
                string scripts = Path.Combine(mod.GetPath(), "Data", "Scripts");
                if (!Directory.Exists(scripts))
                    continue;
                // As the game does: each file beside the folders on its own, then each folder. It starts session components of the first only.
                var assemblies = Directory.GetFiles(scripts, "*.cs").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Select(f => (place: f, files: new[] { f }))
                    .Concat(Directory.GetDirectories(scripts).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Select(f => (place: f, files: Directory.GetFiles(f, "*.cs", SearchOption.AllDirectories))));
                foreach (var (place, files) in assemblies)
                {
                    if (files.Length == 0)
                        continue;
                    int before = manager.Scripts.Count;
                    manager.Compile(files, Path.Combine(MyFileSystem.ModsPath, MyScriptManager.GetAssemblyName(context, Path.GetFileName(place))), false, context);
                    if (manager.Scripts.Count > before)
                        foreach (Assembly loaded in manager.Scripts.Values)
                            if (!AssemblyMods.ContainsKey(loaded))
                                AssemblyMods[loaded] = mod.Name;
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
