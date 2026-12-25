using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Sandbox;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Gui;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage.Network;
using VRage.Utils;
using VRageMath;

namespace SETestKit.Testing
{
    /// <summary>
    /// Torch server plugins in SIM_PLUGINS, run as Torch runs them, with Torch's own Torch.dll and Torch.API.dll from SIM_TORCH:
    /// Init at start, Update every tick, Dispose at the end, session state changes as the world loads and unloads, session
    /// manager factories, patch shims and reflected members. Torch itself is not here: what it is to the plugin (ITorchServer,
    /// its managers, the session) answers as on a running server, and its PatchManager writes no machine code: each commit
    /// applies the same prefixes and suffixes with Harmony. Chat commands (!) go to Torch's own CommandManager, as players'
    /// chat reaches the server, and its answers to their chat. Torch's NLog goes into the game log.
    /// </summary>
    internal static class Torch
    {
        static readonly List<object> Plugins = new List<object>();
        static readonly Dictionary<Type, object> Global = new Dictionary<Type, object>(), Local = new Dictionary<Type, object>();
        static readonly List<Delegate> Listeners = new List<Delegate>(), Factories = new List<Delegate>(), Chat = new List<Delegate>();
        static Assembly api, torch;
        static object server, session, state, globals;
        static string folder;
        static Harmony harmony;

        /// <summary>The plugins among the files that reference Torch; the rest are client plugins.</summary>
        internal static List<string> Take(List<string> files)
        {
            var mine = files.Where(References).ToList();
            if (mine.Count == 0)
                return files;
            if (Network.UserId != Engine.PlayerId)     // a joined player's machine: Torch runs on servers only
                return files.Except(mine).ToList();
            folder = Environment.GetEnvironmentVariable("SIM_TORCH");
            if (string.IsNullOrWhiteSpace(folder) || !File.Exists(Path.Combine(folder, "Torch.dll")))
                throw new InvalidOperationException("SIM_PLUGINS has Torch plugins (" + string.Join(", ", mine.Select(Path.GetFileName))
                    + "): set SIM_TORCH to the Torch folder with Torch.dll and Torch.API.dll (" + (folder ?? "not set") + ")");
            var context = new Context();
            api = context.LoadFromAssemblyPath(Path.GetFullPath(Path.Combine(folder, "Torch.API.dll")));
            torch = context.LoadFromAssemblyPath(Path.GetFullPath(Path.Combine(folder, "Torch.dll")));
            Logging();
            foreach (string file in mine)
                Plugins.Add(Make(context.LoadFromAssemblyPath(file), file));
            return files.Except(mine).ToList();
        }

        static bool References(string file)
        {
            using (var pe = new PEReader(File.OpenRead(file)))
            {
                if (!pe.HasMetadata)
                    return false;
                MetadataReader md = pe.GetMetadataReader();
                return md.AssemblyReferences.Any(r => md.GetString(md.GetAssemblyReference(r).Name) == "Torch.API");
            }
        }

        /// <summary>
        /// Torch and its plugins, apart from the game: the game's assemblies and .NET's own are shared, the rest comes from Torch's
        /// folder, and WPF from the .NET desktop runtime, which needs a context of its own because .NET 9 has a WindowsBase without
        /// it. Without the desktop runtime (Linux) a plugin whose types name WPF does not load.
        /// </summary>
        sealed class Context : AssemblyLoadContext
        {
            static readonly HashSet<string> Platform = new HashSet<string>(((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(Path.GetFileNameWithoutExtension), StringComparer.OrdinalIgnoreCase);

            public Context() : base("Torch") { }

            protected override Assembly Load(AssemblyName name)
            {
                string desktop = Path.Combine(Desktop, name.Name + ".dll"), own = Path.Combine(folder, name.Name + ".dll");
                if (Desktop != "" && File.Exists(desktop))
                    return LoadFromAssemblyPath(desktop);
                if (Platform.Contains(name.Name) || Default.Assemblies.Any(a => a.GetName().Name == name.Name))
                    return null;
                return File.Exists(own) ? LoadFromAssemblyPath(Path.GetFullPath(own)) : null;
            }
        }

        // The newest .NET desktop runtime of this major version, or none.
        static string Desktop
        {
            get
            {
                if (desktop != null)
                    return desktop;
                string all = Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location), "..", "..", "Microsoft.WindowsDesktop.App");
                return desktop = !Directory.Exists(all) ? "" : Directory.GetDirectories(all, Environment.Version.Major + ".*")
                    .OrderBy(d => Version.TryParse(Path.GetFileName(d), out Version v) ? v : new Version()).LastOrDefault() ?? "";
            }
        }
        static string desktop;

        static Type T(string name) => api.GetType(name) ?? torch.GetType(name) ?? throw new InvalidOperationException("Torch has no " + name + " (" + folder + ")");

        // ---- the plugin, as PluginManager.InstantiatePlugin makes it

        static object Make(Assembly assembly, string file)
        {
            Type plugin = T("Torch.API.Plugins.ITorchPlugin"), pluginBase = T("Torch.TorchPluginBase");
            Type[] types;
            string failed = null;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); failed = e.LoaderExceptions.FirstOrDefault()?.Message; }
            Type[] found = types.Where(t => !t.IsAbstract && plugin.IsAssignableFrom(t)).ToArray();
            if (found.Length != 1)
                throw new InvalidOperationException(Path.GetFileName(file) + " has " + found.Length + " implementations of ITorchPlugin; Torch loads only one"
                    + (failed != null ? " (some of its types did not load: " + failed + ")" : ""));
            if (server == null)
                Server();
            Static(T("Torch.Utils.ReflectedManager"), "Process", assembly);
            Type shim = T("Torch.Managers.PatchManager.PatchShimAttribute");
            foreach (Type type in types.Where(t => t.IsDefined(shim, false)))
                Static(T("Torch.Managers.PatchManager.PatchManager"), "AddPatchShim", type);
            object made = Activator.CreateInstance(found[0]);
            if (pluginBase.IsInstanceOfType(made))
            {
                Set(made, "Manifest", Manifest(file, found[0]));
                Set(made, "StoragePath", Instance);
                Set(made, "Torch", server);
            }
            return made;
        }

        static object Manifest(string file, Type type)
        {
            Type manifest = T("Torch.PluginManifest");
            string xml = Path.Combine(Path.GetDirectoryName(file), "manifest.xml");
            if (File.Exists(xml))
                return manifest.GetMethod("Load", new[] { typeof(string) }).Invoke(null, new object[] { xml });
            object made = Activator.CreateInstance(manifest);
            Set(made, "Name", type.Name);
            Set(made, "Version", "0");
            return made;
        }

        /// <summary>Torch's instance folder, where plugins keep their configs: in the engine's own folder, so nothing outside changes.</summary>
        static string Instance => Directory.CreateDirectory(Path.Combine(Engine.Data, "Torch")).FullName;

        static void Set(object target, string property, object value) =>
            target.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).SetValue(target, value);

        static object Static(Type type, string method, params object[] arguments)
        {
            try { return type.GetMethod(method, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, arguments.Select(a => a is Assembly ? typeof(Assembly) : a is Type ? typeof(Type) : a.GetType()).ToArray(), null).Invoke(null, arguments); }
            catch (TargetInvocationException e) when (e.InnerException != null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); return null; }
        }

        // ---- the plugins' lifecycle, from the engine

        internal static void Start()
        {
            if (Plugins.Count == 0)
                return;
            MySession.OnLoading += () => Change("Loading");
            MySession.AfterLoading += () => Change("Loaded");
            MySession.OnUnloading += () => Change("Unloading");
            MySession.OnUnloaded += () => Change("Unloaded");
            foreach (object plugin in Plugins)
            {
                MyLog.Default.WriteLine("Torch plugin Init: " + plugin.GetType());
                Call(plugin, "Init", server);
            }
            Static(T("Torch.Managers.PatchManager.PatchManager"), "CommitInternal");
        }

        internal static void Update()
        {
            foreach (object plugin in Plugins)
                try { Call(plugin, "Update"); }
                catch (Exception e) { Logged("Error", "Torch", "Plugin " + plugin.GetType().Name + " threw an exception during update!", e.ToString()); }
        }

        internal static void Stop()
        {
            foreach (object plugin in Plugins)
                Call(plugin, "Dispose");
            Plugins.Clear();
        }

        static void Call(object plugin, string method, params object[] arguments)
        {
            try { plugin.GetType().GetMethod(method, arguments.Length == 0 ? Type.EmptyTypes : new[] { T("Torch.API.ITorchBase") }).Invoke(plugin, arguments); }
            catch (TargetInvocationException e) when (e.InnerException != null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); }
        }

        // As TorchSessionManager: a session made at Loading with the factories' managers, raised to every listener.
        static void Change(string name)
        {
            Type states = T("Torch.API.Session.TorchSessionState");
            state = Enum.Parse(states, name);
            if (name == "Loading")
            {
                Local.Clear();
                session = Stand.Make(T("Torch.API.Session.ITorchSession"), Session);
                object chat = Stand.Make(T("Torch.API.Managers.IChatManagerServer"), Chatting);
                Local[chat.GetType()] = chat;
                object players = Stand.Make(T("Torch.API.Managers.IMultiplayerManagerBase"), (m, a) => m.Name == "GetPlayerBySteamId" ? Player((ulong)a[0]) : null);
                Local[players.GetType()] = players;
                object commands = Activator.CreateInstance(T("Torch.Commands.CommandManager"), server, '!');
                commands.GetType().GetField("_chatManager", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(commands, chat);
                Local[commands.GetType()] = commands;
                foreach (Delegate factory in Factories.ToArray())
                    if (factory.DynamicInvoke(session) is object manager)
                        Local[manager.GetType()] = manager;
                foreach (object manager in Local.Values)
                    manager.GetType().GetMethod("Attach")?.Invoke(manager, null);
            }
            if (name == "Unloaded")
                foreach (object manager in Local.Values)
                    manager.GetType().GetMethod("Detach")?.Invoke(manager, null);
            if (name == "Loaded")
                foreach (object plugin in Plugins)
                    Find(Local, T("Torch.Commands.CommandManager")).GetType().GetMethod("RegisterPluginCommands").Invoke(Find(Local, T("Torch.Commands.CommandManager")), new[] { plugin });
            if (name == "Unloaded")
                Chat.Clear();
            foreach (Delegate listener in Listeners.ToArray())
                listener.DynamicInvoke(session, state);
            if (name == "Unloaded")
                session = null;
        }

        // ---- what Torch is to a plugin

        static void Server()
        {
            server = Stand.Make(T("Torch.API.ITorchServer"), Server);
            Global[T("Torch.API.Session.ITorchSessionManager")] = Stand.Make(T("Torch.API.Session.ITorchSessionManager"), Sessions);
            Global[T("Torch.Managers.PatchManager.PatchManager")] = Activator.CreateInstance(T("Torch.Managers.PatchManager.PatchManager"), server);
            harmony = new Harmony("SETestKit.Torch");
            Type decorated = T("Torch.Managers.PatchManager.DecoratedMethod");
            harmony.Patch(decorated.GetMethod("Commit", BindingFlags.Instance | BindingFlags.NonPublic), new HarmonyMethod(typeof(Torch), nameof(Commit)));
            harmony.Patch(decorated.GetMethod("Revert", BindingFlags.Instance | BindingFlags.NonPublic), new HarmonyMethod(typeof(Torch), nameof(Revert)));
            harmony.Patch(typeof(MyMultiplayerBase).GetMethod("OnChatMessageReceived_Server", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public), new HarmonyMethod(typeof(Torch), nameof(Heard)));
        }

        // ---- chat, as Torch's ChatManagerServer: what players say reaches MessageProcessing first, and what it keeps reaches nobody else

        static bool Heard(ChatMsg msg)
        {
            if (Chat.Count == 0)
                return true;
            object message = Activator.CreateInstance(T("Torch.API.Managers.TorchChatMessage"), msg);
            var arguments = new object[] { message, false };
            foreach (Delegate processing in Chat.ToArray())
                processing.DynamicInvoke(arguments);
            return !(bool)arguments[1];
        }

        static object Chatting(MethodInfo method, object[] a)
        {
            switch (method.Name)
            {
                case "add_MessageProcessing": Chat.Add((Delegate)a[0]); return null;
                case "remove_MessageProcessing": Chat.Remove((Delegate)a[0]); return null;
                case "SendMessageAsSelf": Say(null, (string)a[0], default, 0, null); return null;
                case "SendMessageAsOther":
                    var p = method.GetParameters().Select(x => x.Name).ToList();
                    Func<string, object> of = n => p.IndexOf(n) < 0 ? null : a[p.IndexOf(n)];
                    Say(of("author") as string ?? (of("authorId") is ulong id ? MyMultiplayer.Static?.GetMemberName(id) : null), (string)of("message"),
                        of("color") is Color c ? c : default, of("targetSteamId") is ulong to ? to : 0, of("font") as string);
                    return null;
            }
            return null;
        }

        static MyPlayer Player(ulong id) => MySession.Static != null && MySession.Static.Players.TryGetPlayerBySteamId(id, out MyPlayer player) ? player : null;

        static void Say(string author, string message, Color color, ulong target, string font)
        {
            author = author ?? "Server";
            if (MyMultiplayer.Static == null)
            {
                MyHud.Chat?.ShowMessage(author, message, font ?? "White");
                return;
            }
            if (target != 0 && target == Sync.MyId)
                return;
            var scripted = new ScriptedChatMsg { Author = author, Text = message, Font = font ?? "White", Color = color == default ? Color.Red : color, Target = Sync.Players.TryGetIdentityId(target) };
            MyMultiplayerBase.SendScriptedChatMessage(ref scripted);
        }

        static object Server(MethodInfo method, object[] a)
        {
            switch (method.Name)
            {
                case "get_Managers": return globals ?? (globals = Stand.Make(T("Torch.API.Managers.IDependencyManager"), (m, b) => Managers(Global, m, b)));
                case "GetManager": return Find(Global, method.IsGenericMethod ? method.GetGenericArguments()[0] : (Type)a[0]);
                case "get_CurrentSession": return session;
                case "get_State": return Enum.Parse(method.ReturnType, session != null && state.ToString() == "Loaded" ? "Running" : "Starting");
                case "get_InstancePath": return Instance;
                case "get_Config": return Stand.Make(method.ReturnType, (m, b) => m.Name == "get_InstancePath" ? Instance : null);
                case "get_GameState": return Enum.Parse(method.ReturnType, MySession.Static?.Ready == true ? "Loaded" : "Created");
                case "Invoke": OnGame((Action)a[0]); return null;
                case "InvokeBlocking": OnGame((Action)a[0], wait: true); return null;
                case "InvokeAsync": return OnGame(a[0], method.ReturnType);
            }
            return null;
        }

        static object Sessions(MethodInfo method, object[] a)
        {
            switch (method.Name)
            {
                case "get_CurrentSession": return session;
                case "add_SessionStateChanged": Listeners.Add((Delegate)a[0]); return null;
                case "remove_SessionStateChanged": Listeners.Remove((Delegate)a[0]); return null;
                case "AddFactory": Factories.Add((Delegate)a[0]); return true;
                case "RemoveFactory": return Factories.Remove((Delegate)a[0]);
            }
            return null;
        }

        static object Session(MethodInfo method, object[] a)
        {
            switch (method.Name)
            {
                case "get_Torch": return server;
                case "get_KeenSession": return MySession.Static;
                case "get_State": return state;
                case "get_Managers": return Stand.Make(T("Torch.API.Managers.IDependencyManager"), (m, b) => Managers(Local, m, b) ?? Managers(Global, m, b));
            }
            return null;
        }

        static object Managers(Dictionary<Type, object> managers, MethodInfo method, object[] a)
        {
            switch (method.Name)
            {
                case "GetManager": return Find(managers, method.IsGenericMethod ? method.GetGenericArguments()[0] : (Type)a[0]);
                case "AddManager": managers[a[0].GetType()] = a[0]; return true;
                case "RemoveManager": return managers.Remove(a[0].GetType());
            }
            return null;
        }

        static object Find(Dictionary<Type, object> managers, Type type) => managers.FirstOrDefault(m => type.IsAssignableFrom(m.Key)).Value;

        static void OnGame(Action action, bool wait = false)
        {
            if (Thread.CurrentThread == MySandboxGame.Static?.UpdateThread || MySandboxGame.Static == null)
                action();
            else if (!wait)
                MySandboxGame.Static.Invoke(action, "Torch");
            else
                ((Task)OnGame(action, typeof(Task))).Wait();
        }

        static object OnGame(object work, Type task)
        {
            Type result = task.IsGenericType ? task.GetGenericArguments()[0] : typeof(object);
            var source = Activator.CreateInstance(typeof(TaskCompletionSource<>).MakeGenericType(result));
            Action run = () =>
            {
                try { source.GetType().GetMethod("SetResult").Invoke(source, new[] { work is Action act ? Run(act) : ((Delegate)work).DynamicInvoke() }); }
                catch (Exception e) { source.GetType().GetMethod("SetException", new[] { typeof(Exception) }).Invoke(source, new object[] { e.InnerException ?? e }); }
            };
            if (Thread.CurrentThread == MySandboxGame.Static?.UpdateThread || MySandboxGame.Static == null)
                run();
            else
                MySandboxGame.Static.Invoke(run, "Torch");
            return source.GetType().GetProperty("Task").GetValue(source);
        }

        static object Run(Action action)
        {
            action();
            return null;
        }

        // ---- PatchManager, by Harmony

        static bool Commit(object __instance)
        {
            Type pattern = __instance.GetType().BaseType;
            var method = (MethodBase)__instance.GetType().GetField("_method", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(__instance);
            string[] sets = { "Prefixes", "Suffixes", "Transpilers", "PostTranspilers" };
            var lists = sets.Select(s => pattern.GetProperty(s).GetValue(__instance)).ToArray();
            bool changed = false;
            foreach (object list in lists)
                changed |= (bool)list.GetType().GetMethod("HasChanges", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(bool) }, null).Invoke(list, new object[] { true });
            if (!changed)
                return false;
            harmony.Unpatch(method, HarmonyPatchType.All, harmony.Id);
            var torchOnly = new[] { "__prefixSkipped", "__original", "__local", "__field_" };
            for (int i = 0; i < sets.Length; i++)
                foreach (MethodInfo patch in ((IEnumerable<MethodInfo>)lists[i]).ToArray())
                {
                    string why = i >= 2 ? "Torch's MSIL transpilers" : patch.GetParameters().Select(p => p.Name).Where(n => torchOnly.Any(n.StartsWith)).Select(n => "parameter " + n).FirstOrDefault();
                    if (why != null)
                        throw new NotSupportedException("setk applies Torch patches with Harmony, which has no " + why + ": " + patch.DeclaringType + "." + patch.Name + " on " + method.DeclaringType + "." + method.Name);
                    if (i == 0)
                        harmony.Patch(method, prefix: new HarmonyMethod(patch));
                    else
                        harmony.Patch(method, postfix: new HarmonyMethod(patch));
                }
            return false;
        }

        static bool Revert(object __instance)
        {
            var method = (MethodBase)__instance.GetType().GetField("_method", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(__instance);
            harmony.Unpatch(method, HarmonyPatchType.All, harmony.Id);
            return false;
        }

        // ---- NLog, into the game log; an exception's stack names the plugin's frames, so setk reports it as the plugin's

        static void Logging()
        {
            Assembly nlog = AssemblyLoadContext.GetLoadContext(torch).LoadFromAssemblyName(new AssemblyName("NLog"));
            // NLog 4 for .NET Framework reads AppDomainSetup.ConfigurationFile, which .NET 9 has not: its app domain is answered here instead.
            MethodInfo domain = nlog.GetType("NLog.LogFactory")?.GetProperty("CurrentAppDomain")?.GetGetMethod();
            if (domain != null)
            {
                appDomain = Stand.Make(domain.ReturnType, (m, a) => m.Name == "get_BaseDirectory" ? AppContext.BaseDirectory : m.Name == "get_PrivateBinPath" ? new string[0]
                    : m.Name == "get_FriendlyName" ? AppDomain.CurrentDomain.FriendlyName : m.Name == "get_Id" ? (object)AppDomain.CurrentDomain.Id : null);
                new Harmony("SETestKit.Torch.NLog").Patch(domain, new HarmonyMethod(typeof(Torch), nameof(Domain)));
            }
            // Its internal logger reads System.Configuration's app settings, which .NET 9 has not: it stays off.
            Type inner = nlog.GetType("NLog.Common.InternalLogger");
            if (inner != null)
                new Harmony("SETestKit.Torch.NLog").Patch(inner.GetMethod("Reset", Type.EmptyTypes), new HarmonyMethod(typeof(Torch), nameof(Quiet)));
            // Every line reaches a NullTarget, whose Write is read here: NLog 4's layouts cannot take exception formats on .NET 9.
            object target = Activator.CreateInstance(nlog.GetType("NLog.Targets.NullTarget"));
            new Harmony("SETestKit.Torch.NLog").Patch(target.GetType().GetMethod("Write", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { nlog.GetType("NLog.LogEventInfo") }, null),
                new HarmonyMethod(typeof(Torch), nameof(Wrote)));
            Type levels = nlog.GetType("NLog.LogLevel");
            object config = Activator.CreateInstance(nlog.GetType("NLog.Config.LoggingConfiguration"));
            config.GetType().GetMethod("AddTarget", new[] { typeof(string), nlog.GetType("NLog.Targets.Target") }).Invoke(config, new[] { "setk", target });
            object rule = Activator.CreateInstance(nlog.GetType("NLog.Config.LoggingRule"), "*", levels.GetField("Debug").GetValue(null), target);
            object rules = config.GetType().GetProperty("LoggingRules").GetValue(config);
            rules.GetType().GetMethod("Add").Invoke(rules, new[] { rule });
            nlog.GetType("NLog.LogManager").GetProperty("Configuration").SetValue(null, config);
        }

        static object appDomain;

        static bool Quiet(MethodBase __originalMethod)
        {
            Type inner = __originalMethod.DeclaringType;
            inner.GetProperty("LogLevel").SetValue(null, inner.Assembly.GetType("NLog.LogLevel").GetField("Off").GetValue(null));
            inner.GetProperty("LogFile").SetValue(null, string.Empty);
            return false;
        }

        static bool Domain(ref object __result)
        {
            __result = appDomain;
            return false;
        }

        static void Wrote(object logEvent)
        {
            Type type = logEvent.GetType();
            Func<string, object> of = n => type.GetProperty(n).GetValue(logEvent);
            Logged(of("Level")?.ToString(), (string)of("LoggerName"), (string)of("FormattedMessage"), of("Exception")?.ToString());
        }

        internal static void Logged(string level, string logger, string message, string exception)
        {
            MyLog.Default.WriteLine("Torch " + level + " " + logger + ": " + message + (string.IsNullOrEmpty(exception) ? "" : Environment.NewLine + exception));
        }
    }

    /// <summary>An interface answered by one function, for types known only at run time; what it leaves unanswered gets an empty value.</summary>
    public class Stand : DispatchProxy
    {
        Func<MethodInfo, object[], object> does;

        internal static object Make(Type type, Func<MethodInfo, object[], object> does)
        {
            object made = typeof(DispatchProxy).GetMethods().First(m => m.Name == "Create" && m.GetGenericArguments().Length == 2)
                .MakeGenericMethod(type, typeof(Stand)).Invoke(null, null);
            ((Stand)made).does = does;
            return made;
        }

        protected override object Invoke(MethodInfo method, object[] arguments)
        {
            object answer = does(method, arguments);
            Type type = method.ReturnType;
            if (answer != null || type == typeof(void))
                return answer;
            if (type == typeof(bool))
                return false;
            return type.IsValueType ? Activator.CreateInstance(type) : type == typeof(string) ? "" : null;
        }
    }
}
