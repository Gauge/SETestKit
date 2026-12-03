using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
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
    /// It does not check the whitelist: setk check does.
    /// </summary>
    internal sealed class Scripting : IVRageScripting
    {
        readonly IVRageScripting real = MyVRageScripting.Create();

        /// <summary>Ready-made assemblies by mod folder: what a unit test hands over instead of scripts to compile.</summary>
        internal static readonly Dictionary<string, Assembly> Compiled = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);

        public bool IsRuntimeCompilationSupported { get { return true; } }
        public IVSTAssemblyProvider VSTAssemblyProvider { get { return real.VSTAssemblyProvider; } }
        public IMyWhitelistBatch OpenWhitelistBatch() { return real.OpenWhitelistBatch(); }
        public void ClearWhitelist() { real.ClearWhitelist(); }
        public Script GetIngameScript(string code, string className, string inheritance) { return real.GetIngameScript(code, className, inheritance); }
        public bool ReportIncorrectBehaviour(MyStringId rule) { return false; }
        public IEnumerable<MyTuple<string, MyStringId>> GetWatchdogWarnings() { return new MyTuple<string, MyStringId>[0]; }
        public IMyIngameScripting GetModAPIScriptingHandle() { return real.GetModAPIScriptingHandle(); }
        public void ClearCachedTypesForAssembly(Assembly assembly) { real.ClearCachedTypesForAssembly(assembly); }

        public void Initialize(Thread thread, IEnumerable<string> assemblies, Type[] types, string[] symbols, string diagnostics, bool pdbs)
        {
            string runtime = Path.GetDirectoryName(typeof(object).Assembly.Location);
            assemblies = assemblies.Where(File.Exists).Concat(Directory.GetFiles(runtime, "System*.dll").Where(Managed)).Append(Path.Combine(runtime, "netstandard.dll")).Append(Path.Combine(runtime, "mscorlib.dll"));
            real.Initialize(thread, assemblies.GroupBy(Path.GetFileName).Select(same => same.First()).ToList(), types, symbols, null, false);
        }

        static bool Managed(string file)
        {
            try { return AssemblyName.GetAssemblyName(file) != null; }
            catch (BadImageFormatException) { return false; }
        }

        public Task<Assembly> CompileAsync(MyApiTarget target, string name, IEnumerable<Script> scripts, out List<Message> messages, string friendlyName, bool debug = false, bool trackMemory = false)
        {
            messages = new List<Message>();
            var compilation = MyScriptCompiler.Static.CreateCompilation(name, scripts, true);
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
                return Task.FromResult(result.Success ? Assembly.Load(code.ToArray(), symbols.ToArray()) : null);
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
                    manager.Compile(Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories), Path.Combine(MyFileSystem.ModsPath, MyScriptManager.GetAssemblyName(context, Path.GetFileName(folder))), false, context);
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
