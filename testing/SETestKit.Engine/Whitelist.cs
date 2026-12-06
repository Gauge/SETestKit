using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Mono.Cecil;
using Sandbox;
using SpaceEngineers.Game;
using VRage;
using VRage.FileSystem;
using VRage.Game;
using VRage.Scripting;

namespace SETestKit.Testing
{
    /// <summary>
    /// Reads the game's real ModAPI script whitelist (MyScriptCompiler.Static.Whitelist) and compares it
    /// against MDK2's embedded modwhitelist.dat so whitelist drift is caught on game updates.
    /// </summary>
    public static class Whitelist
    {
        static bool IsBcl(string asm)
        {
            return asm == "mscorlib" || asm == "netstandard" || asm == "System" || asm == "System.Core" || asm == "System.Xml"
                || asm.StartsWith("System.", StringComparison.Ordinal) && asm != "System.Collections.Immutable";
        }

        /// <summary>Normalizes BCL assembly names so .NET 9 and .NET Framework 4.8 keys compare equal.</summary>
        static string Normalize(string key)
        {
            int comma = key.LastIndexOf(", ", StringComparison.Ordinal);
            if (comma < 0)
                return key;
            string asm = key.Substring(comma + 2).Trim();
            if (IsBcl(asm))
                return key.Substring(0, comma) + ", <BCL>";
            return key;
        }

        /// <summary>Known .NET 9 vs .NET Framework 4.8 BCL runtime differences, not game whitelist changes.</summary>
        static bool RuntimeOnlyDifference(string key)
        {
            return key.StartsWith("System.RuntimeType.", StringComparison.Ordinal)
                || key.StartsWith("System.Delegate.EnumerateInvocationList", StringComparison.Ordinal)
                || key.StartsWith("System.Delegate.HasSingleTarget,", StringComparison.Ordinal);
        }

        static Dictionary<string, string> ReadGameModWhitelist()
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentUICulture = CultureInfo.InvariantCulture;
            string tmp = Path.Combine(Path.GetTempPath(), "setk-whitelist-" + Environment.ProcessId);
            Directory.CreateDirectory(tmp);
            try
            {
                MyFileSystem.ExePath = Natives.Game;
                MyFileSystem.RootPath = Path.GetDirectoryName(Natives.Game) ?? Natives.Game;
                MyFileSystem.Init(Path.Combine(Natives.Game, "..", "Content"), tmp);
                var scripting = new Scripting();
                var platform = Idle.Of<IVRagePlatform>(("Scripting", a => Idle.Of<IVRageScripting>(
                    ("Initialize", args => { scripting.Initialize((Thread)args[0], (IEnumerable<string>)args[1], (Type[])args[2], (string[])args[3], (string)args[4], (bool)args[5]); return null; }),
                    ("OpenWhitelistBatch", args => new TolerantBatch(scripting.OpenWhitelistBatch())))));
                MyVRage.Init(platform);
                SpaceEngineersGame.SetupBasicGameInfo();
                MyFinalBuildConstants.APP_VERSION = Sandbox.Game.MyPerGameSettings.BasicGameInfo.GameVersion.Value;
                var game = (MySandboxGame)RuntimeHelpers.GetUninitializedObject(typeof(SpaceEngineersGame));
                MySandboxGame.Static = game;
                game.UpdateThread = Thread.CurrentThread;
                new MySpaceGameDefaultIlCompiler().InitIlCompiler();
                MyScriptCompiler.Static.AddReferencedAssemblies(typeof(System.Collections.Immutable.ImmutableArray).Assembly.Location);
                new MySpaceGameDefaultIlChecker().InitIlChecker();
                var result = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var pair in MyScriptCompiler.Static.Whitelist.GetWhitelist())
                    if (pair.Value.HasFlag(MyWhitelistTarget.ModApi))
                        result[Normalize(pair.Key)] = pair.Key;
                return result;
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch (IOException) { }
            }
        }

        sealed class TolerantBatch : IMyWhitelistBatch
        {
            readonly IMyWhitelistBatch inner;
            internal TolerantBatch(IMyWhitelistBatch inner) { this.inner = inner; }
            public void Dispose() { inner.Dispose(); }

            public void AllowNamespaceOfTypes(MyWhitelistTarget target, params Type[] types)
            {
                foreach (Type t in types)
                    try { inner.AllowNamespaceOfTypes(target, t); }
                    catch (MyWhitelistException) { }
            }

            public void AllowTypes(MyWhitelistTarget target, params Type[] types)
            {
                foreach (Type t in types)
                    try { inner.AllowTypes(target, t); }
                    catch (MyWhitelistException) { }
            }

            public void AllowMembers(MyWhitelistTarget target, params System.Reflection.MemberInfo[] members)
            {
                foreach (var m in members)
                    try { inner.AllowMembers(target, m); }
                    catch (MyWhitelistException) { }
            }
        }

        static Dictionary<string, string> ReadAnalyzerWhitelist(string analyzerDll)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var asm = AssemblyDefinition.ReadAssembly(analyzerDll))
            {
                var res = asm.MainModule.Resources.OfType<EmbeddedResource>()
                    .FirstOrDefault(r => r.Name.Equals("modwhitelist.dat", StringComparison.OrdinalIgnoreCase)
                                      || r.Name.EndsWith(".modwhitelist.dat", StringComparison.OrdinalIgnoreCase));
                if (res == null)
                    throw new InvalidOperationException("modwhitelist.dat not found in " + analyzerDll);
                using (var reader = new StreamReader(res.GetResourceStream()))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        line = line.Trim();
                        if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
                            continue;
                        result[Normalize(line)] = line;
                    }
                }
            }
            return result;
        }

        public static int Run(string analyzerDll = null)
        {
            var game = ReadGameModWhitelist();
            if (string.IsNullOrEmpty(analyzerDll))
            {
                foreach (string key in game.Values.OrderBy(k => k, StringComparer.Ordinal))
                    Console.WriteLine(key);
                return 0;
            }
            var analyzer = ReadAnalyzerWhitelist(analyzerDll);
            foreach (string norm in analyzer.Keys.Where(k => !game.ContainsKey(k) && !RuntimeOnlyDifference(analyzer[k])).OrderBy(k => analyzer[k], StringComparer.Ordinal))
                Console.WriteLine("REMOVED " + analyzer[norm]);
            foreach (string norm in game.Keys.Where(k => !analyzer.ContainsKey(k) && !RuntimeOnlyDifference(game[k])).OrderBy(k => game[k], StringComparer.Ordinal))
                Console.WriteLine("ADDED " + game[norm]);
            return 0;
        }
    }
}
