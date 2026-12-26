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
    /// Torch server plugins in SIM_PLUGINS, run as Torch runs them, with Torch's own Torch.dll, Torch.API.dll and NLog.dll from
    /// SIM_TORCH: Init at start, Update every tick, Dispose at the end, session state changes as the world loads and unloads
    /// (Torch's own TorchSession and DependencyManager for the session's managers), session manager factories, patch shims and
    /// reflected members. Torch itself is not here: what it is to the plugin (ITorchServer, its managers) answers as on a running
    /// server, and its PatchManager writes no machine code: each commit applies the same prefixes and suffixes with Harmony. Chat
    /// commands (!) go to Torch's own CommandManager, as players' chat reaches the server, and its answers to their chat. Torch's
    /// NLog goes into the game log.
    /// </summary>
    internal static class Torch
    {
        static readonly string[] Files = { "Torch.dll", "Torch.API.dll", "NLog.dll" };
        static readonly List<object> Plugins = new List<object>();
        static readonly List<string> Folders = new List<string>();
        static readonly Dictionary<Type, object> Global = new Dictionary<Type, object>();
        static readonly List<Delegate> Listeners = new List<Delegate>(), Factories = new List<Delegate>(), Chat = new List<Delegate>();
        static readonly Dictionary<string, List<Delegate>> Events = new Dictionary<string, List<Delegate>>();
        static Assembly api, torch;
        static object server, session, state, globals;
        static string folder;
        static Harmony hooks, patches;     // apart, so a plugin's patch on a method the kit hooks never takes the kit's hook away

        /// <summary>The plugins among the files that reference Torch; the rest are client plugins.</summary>
        internal static List<string> Take(List<string> files)
        {
            var mine = files.Where(References).ToList();
            if (mine.Count == 0)
                return files;
            if (Network.UserId != Engine.PlayerId)     // a joined player's machine: Torch runs on servers only
                return files.Except(mine).ToList();
            folder = Environment.GetEnvironmentVariable("SIM_TORCH");
            string[] missing = Files.Where(f => string.IsNullOrWhiteSpace(folder) || !File.Exists(Path.Combine(folder, f))).ToArray();
            if (missing.Length > 0)
                throw new InvalidOperationException("SIM_PLUGINS has Torch plugins (" + string.Join(", ", mine.Select(Path.GetFileName))
                    + "): SIM_TORCH (" + (string.IsNullOrWhiteSpace(folder) ? "not set" : folder) + ") has no " + string.Join(", ", missing) + "; set it to a copy of the Torch folder");
            Folders.AddRange(mine.Select(Path.GetDirectoryName).Distinct());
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
        /// folder, then the plugins' own folders (as Torch loads every DLL a plugin ships), and WPF from the .NET desktop runtime,
        /// which needs a context of its own because .NET 9 has a WindowsBase without it. Without the desktop runtime (Linux) a
        /// plugin whose types name WPF does not load.
        /// </summary>
        sealed class Context : AssemblyLoadContext
        {
            static readonly HashSet<string> Platform = new HashSet<string>(((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(Path.GetFileNameWithoutExtension), StringComparer.OrdinalIgnoreCase);

            public Context() : base("Torch") { }

            protected override Assembly Load(AssemblyName name)
            {
                string desktop = Path.Combine(Desktop, name.Name + ".dll");
                if (Desktop != "" && File.Exists(desktop))
                    return LoadFromAssemblyPath(desktop);
                if (Platform.Contains(name.Name) || Default.Assemblies.Any(a => a.GetName().Name == name.Name))
                    return null;
                string own = new[] { folder }.Concat(Folders).Select(f => Path.Combine(f, name.Name + ".dll")).FirstOrDefault(File.Exists);
                return own != null ? LoadFromAssemblyPath(Path.GetFullPath(own)) : null;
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
            // As Torch: public types that implement ITorchPlugin, made as a TorchPluginBase.
            Type[] found = types.Where(t => t.IsVisible && !t.IsAbstract && t.GetInterfaces().Contains(plugin)).ToArray();
            if (found.Length != 1)
                throw new InvalidOperationException(Path.GetFileName(file) + " has " + found.Length + " public implementations of ITorchPlugin; Torch loads only one"
                    + (failed != null ? " (some of its types did not load: " + failed + ")" : ""));
            if (!pluginBase.IsAssignableFrom(found[0]))
                throw new InvalidOperationException(found[0] + " is no TorchPluginBase, which Torch makes every plugin as: Torch does not load it");
            if (server == null)
                Server();
            Static(T("Torch.Utils.ReflectedManager"), "Process", assembly);
            Type shim = T("Torch.Managers.PatchManager.PatchShimAttribute");
            foreach (Type type in types.Where(t => t.IsDefined(shim, false)))
                Static(T("Torch.Managers.PatchManager.PatchManager"), "AddPatchShim", type);
            object made = Activator.CreateInstance(found[0]);
            Set(made, "Manifest", Manifest(file, found[0]));
            Set(made, "StoragePath", Instance);
            Set(made, "Torch", server);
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

        static object Call(object target, MethodInfo method, params object[] arguments)
        {
            try { return method.Invoke(target, arguments); }
            catch (TargetInvocationException e) when (e.InnerException != null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); return null; }
        }

        // Through the interfaces, as Torch calls them, so explicit implementations are called too.
        static void Plugin(object plugin, string method, params object[] arguments) =>
            Call(plugin, method == "Dispose" ? typeof(IDisposable).GetMethod("Dispose") : T("Torch.API.Plugins.ITorchPlugin").GetMethod(method), arguments);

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
                Plugin(plugin, "Init", server);
            }
            Static(T("Torch.Managers.PatchManager.PatchManager"), "CommitInternal");
            Raise("Initialized", server);
        }

        internal static void Update()
        {
            foreach (object plugin in Plugins)
                try { Plugin(plugin, "Update"); }
                catch (Exception e) { Logged("Error", "Torch", "Plugin " + plugin.GetType().Name + " threw an exception during update!", e.ToString()); }
        }

        /// <summary>The engine stops: as a server stops, the session unloads first (if the world is still there), then the plugins go.</summary>
        internal static void Stop()
        {
            if (session != null && state.ToString() == "Loaded")
                Change("Unloading");
            if (session != null)
                Change("Unloaded");
            foreach (object plugin in Plugins)
                Plugin(plugin, "Dispose");
            Plugins.Clear();
        }

        // As TorchSessionManager: a session made at Loading; its managers made by the factories, filled and attached at Loaded;
        // detached at Unloading, once its listeners have heard it; gone at Unloaded.
        static void Change(string name)
        {
            Type sessions = T("Torch.Session.TorchSession");
            if (name == "Loading")
            {
                Chat.Clear();
                session = Activator.CreateInstance(sessions, server, MySession.Static);
            }
            if (session == null)
                return;
            object managers = sessions.GetProperty("Managers").GetValue(session);
            MethodInfo add = T("Torch.API.Managers.IDependencyManager").GetMethod("AddManager");
            if (name == "Loaded")
            {
                // Torch's own factories come first: chat, commands, and the players (its dedicated server's multiplayer manager).
                object chat = Stand.Make(T("Torch.API.Managers.IChatManagerServer"), Chatting);
                Call(managers, add, chat);
                Call(managers, add, Activator.CreateInstance(T("Torch.Commands.CommandManager"), server, '!'));
                Call(managers, add, Stand.Make(T("Torch.API.Managers.IMultiplayerManagerBase"), Players));
                foreach (Delegate factory in Factories.ToArray())
                    if (factory.DynamicInvoke(session) is object manager)
                        Call(managers, add, manager);
                Call(session, sessions.GetMethod("Attach", BindingFlags.Instance | BindingFlags.NonPublic));
            }
            state = Enum.Parse(T("Torch.API.Session.TorchSessionState"), name);
            Call(session, sessions.GetProperty("State").GetSetMethod(true), state);
            if (name == "Loaded")
            {
                object commands = Call(managers, T("Torch.API.Managers.IDependencyProvider").GetMethod("GetManager"), T("Torch.Commands.CommandManager"));
                foreach (object plugin in Plugins)
                    Call(commands, commands.GetType().GetMethod("RegisterPluginCommands"), plugin);
            }
            Raise("Session" + name);
            foreach (Delegate listener in Listeners.ToArray())
                listener.DynamicInvoke(session, state);
            if (name == "Unloading")
                Call(session, sessions.GetMethod("Detach", BindingFlags.Instance | BindingFlags.NonPublic));
            if (name == "Unloaded")
                session = null;
        }

        // ---- what Torch is to a plugin

        static void Server()
        {
            server = Stand.Make(T("Torch.API.ITorchServer"), Server);
            T("Torch.API.ModAPI.TorchAPI").GetField("Instance", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.SetValue(null, server);
            Global[T("Torch.API.Session.ITorchSessionManager")] = Stand.Make(T("Torch.API.Session.ITorchSessionManager"), Sessions);
            Global[T("Torch.Managers.PatchManager.PatchManager")] = Activator.CreateInstance(T("Torch.Managers.PatchManager.PatchManager"), server);
            hooks = new Harmony("SETestKit.Torch");
            patches = new Harmony("SETestKit.Torch.Patches");
            // TorchBase's static constructor starts Torch for real (the game's platform, Torch's own patches): it does not run, so TorchBase.Instance stays null.
            if (T("Torch.TorchBase").TypeInitializer is ConstructorInfo starts)
                try { hooks.Patch(starts, new HarmonyMethod(typeof(Torch), nameof(Skip))); }
                catch (Exception e) { MyLog.Default.WriteLine("Torch: TorchBase's static constructor stays as it is: " + e.Message); }
            Type decorated = T("Torch.Managers.PatchManager.DecoratedMethod");
            hooks.Patch(decorated.GetMethod("Commit", BindingFlags.Instance | BindingFlags.NonPublic), new HarmonyMethod(typeof(Torch), nameof(Commit)));
            hooks.Patch(decorated.GetMethod("Revert", BindingFlags.Instance | BindingFlags.NonPublic), new HarmonyMethod(typeof(Torch), nameof(Revert)));
            hooks.Patch(AccessTools.Method("HarmonyLib.InjectedParameter:CalculateRealName"), postfix: new HarmonyMethod(typeof(Torch), nameof(Renamed)));
            MethodInfo heard = Look.Method(typeof(MyMultiplayerBase), "OnChatMessageReceived_Server", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (heard != null)
                hooks.Patch(heard, new HarmonyMethod(typeof(Torch), nameof(Heard)));
        }

        static bool Skip() => false;

        static void Raise(string name, params object[] arguments)
        {
            if (Events.TryGetValue(name, out List<Delegate> raised))
                foreach (Delegate handler in raised.ToArray())
                    handler.DynamicInvoke(arguments);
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

        // What IMultiplayerManagerBase answers: players by Steam id and name, and Steam names. PlayerJoined and PlayerLeft are never raised.
        static object Players(MethodInfo method, object[] a)
        {
            switch (method.Name)
            {
                case "GetPlayerBySteamId": return MySession.Static != null && MySession.Static.Players.TryGetPlayerBySteamId((ulong)a[0], out MyPlayer player) ? player : null;
                case "GetPlayerByName": return MySession.Static?.Players.GetOnlinePlayers().FirstOrDefault(p => p.DisplayName == (string)a[0]);
                case "GetSteamUsername": return MyMultiplayer.Static?.GetMemberName((ulong)a[0]) ?? "";
            }
            return null;
        }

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
            if (method.Name.StartsWith("add_") || method.Name.StartsWith("remove_"))
            {
                string name = method.Name.Substring(method.Name.IndexOf('_') + 1);
                if (!Events.TryGetValue(name, out List<Delegate> handlers))
                    Events[name] = handlers = new List<Delegate>();
                if (method.Name.StartsWith("add_"))
                    handlers.Add((Delegate)a[0]);
                else
                    handlers.Remove((Delegate)a[0]);
                return null;
            }
            switch (method.Name)
            {
                case "get_Managers": return globals ?? (globals = Stand.Make(T("Torch.API.Managers.IDependencyManager"), (m, b) => Managers(m, b)));
                case "GetManager": return Find(method.IsGenericMethod ? method.GetGenericArguments()[0] : (Type)a[0]);
                case "AddManager": Global[a[0].GetType()] = a[0]; return true;
                case "get_CurrentSession": return session;
                case "get_State": return Enum.Parse(method.ReturnType, session != null && state.ToString() == "Loaded" ? "Running" : "Starting");
                case "get_InstancePath": return Instance;
                case "get_Config": return Stand.Make(method.ReturnType, (m, b) => m.Name == "get_InstancePath" ? Instance : null);
                case "get_GameState": return Enum.Parse(method.ReturnType, MySession.Static?.Ready == true ? "Loaded" : "Created");
                case "IsOnGameThread": return OnGameThread;
                case "Invoke": Later((Action)a[0]); return null;
                case "InvokeBlocking": Blocking((Action)a[0], (int)a[1]); return null;
                case "InvokeAsync": return Async(a[0], method.ReturnType);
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

        static object Managers(MethodInfo method, object[] a)
        {
            switch (method.Name)
            {
                case "GetManager": return Find(method.IsGenericMethod ? method.GetGenericArguments()[0] : (Type)a[0]);
                case "AddManager": Global[a[0].GetType()] = a[0]; return true;
                case "RemoveManager": return Global.Remove(a[0].GetType());
            }
            return null;
        }

        static object Find(Type type) => Global.FirstOrDefault(m => type.IsAssignableFrom(m.Key)).Value;

        // ---- the game thread, as TorchBase: Invoke and InvokeAsync always wait for the next tick; InvokeBlocking runs at once on it

        static bool OnGameThread => MySandboxGame.Static == null || Thread.CurrentThread == MySandboxGame.Static.UpdateThread;

        static void Later(Action action)
        {
            if (MySandboxGame.Static == null)
                action();
            else
                MySandboxGame.Static.Invoke(action, "Torch");
        }

        static void Blocking(Action action, int timeout)
        {
            if (OnGameThread)
            {
                action();
                return;
            }
            var task = (Task)Async(action, typeof(Task));
            if (!task.Wait(timeout))
                throw new TimeoutException("The game action timed out");
            if (task.IsFaulted && task.Exception != null)
                throw task.Exception;
        }

        static object Async(object work, Type task)
        {
            Type result = task.IsGenericType ? task.GetGenericArguments()[0] : typeof(bool);
            var source = Activator.CreateInstance(typeof(TaskCompletionSource<>).MakeGenericType(result));
            Action run = () =>
            {
                object value;
                try
                {
                    if (work is Action act)
                    {
                        act();
                        value = true;
                    }
                    else
                        value = ((Delegate)work).DynamicInvoke();
                }
                catch (Exception e)
                {
                    source.GetType().GetMethod("SetException", new[] { typeof(Exception) }).Invoke(source, new object[] { e is TargetInvocationException && e.InnerException != null ? e.InnerException : e });
                    return;
                }
                source.GetType().GetMethod("SetResult").Invoke(source, new[] { value });
            };
            Later(run);
            return source.GetType().GetProperty("Task").GetValue(source);
        }

        // ---- PatchManager, by Harmony, with Torch's own checks first: nothing changes when one fails

        static readonly string[] TorchOnly = { "__prefixSkipped", "__original", "__local" };
        const string Field = "__field_";

        // The patches PatchManager was given, known as Harmony knows them: it finds them again whenever anyone patches the same method.
        static readonly HashSet<(Guid, int)> given = new HashSet<(Guid, int)>();

        static (Guid, int) Id(MethodInfo patch) => (patch.Module.ModuleVersionId, patch.MetadataToken);

        // Torch's __field_<name> is Harmony's ___<name>: the same field, by value or by ref. Only in PatchManager's patches.
        static void Renamed(MethodInfo method, ref string __result)
        {
            if (__result != null && __result.StartsWith(Field, StringComparison.Ordinal) && given.Contains(Id(method)))
                __result = "___" + __result.Substring(Field.Length);
        }

        static bool Commit(object __instance)
        {
            Type pattern = __instance.GetType().BaseType;
            var method = (MethodBase)__instance.GetType().GetField("_method", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(__instance);
            string[] sets = { "Prefixes", "Suffixes", "Transpilers", "PostTranspilers" };
            var lists = sets.Select(s => pattern.GetProperty(s).GetValue(__instance)).ToArray();
            MethodInfo changes = lists[0].GetType().GetMethod("HasChanges", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(bool) }, null);
            if (!lists.Any(list => (bool)changes.Invoke(list, new object[] { false })))
                return false;
            var all = lists.Select(list => ((IEnumerable<MethodInfo>)list).ToArray()).ToArray();
            for (int i = 0; i < sets.Length; i++)
                foreach (MethodInfo patch in all[i])
                    Check(method, patch, i);
            foreach (object list in lists)
                changes.Invoke(list, new object[] { true });
            patches.Unpatch(method, HarmonyPatchType.All, patches.Id);
            given.UnionWith(all[0].Concat(all[1]).Select(Id));
            foreach (MethodInfo prefix in all[0])
                patches.Patch(method, prefix: new HarmonyMethod(prefix));
            foreach (MethodInfo suffix in all[1])
                patches.Patch(method, postfix: new HarmonyMethod(suffix));
            return false;
        }

        // What DecoratedMethod refuses, it refuses here too; what Harmony cannot do for it stops the commit and says so.
        static void Check(MethodBase method, MethodInfo patch, int set)
        {
            string name = patch.DeclaringType + "." + patch.Name + " on " + method.DeclaringType + "." + method.Name;
            if (set >= 2)
                throw new NotSupportedException("setk applies Torch patches with Harmony, which has no Torch's MSIL transpilers: " + name);
            if (set == 0 && patch.ReturnType != typeof(void) && patch.ReturnType != typeof(bool))
                throw new Exception("Prefixes must return void or bool.  " + name + " returns " + patch.ReturnType);
            if (set == 1 && patch.ReturnType != typeof(void))
                throw new Exception("Suffixes must return void.  " + name + " returns " + patch.ReturnType);
            Type returns = method is MethodInfo info ? info.ReturnType : typeof(void);
            foreach (ParameterInfo parameter in patch.GetParameters())
            {
                string torchOnly = TorchOnly.FirstOrDefault(parameter.Name.StartsWith);
                if (torchOnly != null)
                    throw new NotSupportedException("setk applies Torch patches with Harmony, which has no parameter " + parameter.Name + ": " + name);
                if (parameter.Name.StartsWith(Field, StringComparison.Ordinal))
                {
                    // The fields Torch looks in: the type's own, and those of its base types it inherits, so none that is private there.
                    FieldInfo field = method.DeclaringType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                        .FirstOrDefault(f => f.Name == parameter.Name.Substring(Field.Length));
                    if (field == null)
                        throw new Exception("Could not find field " + parameter.Name.Substring(Field.Length) + ": " + name);
                    // Torch reads it off a static method's first argument and does not check that this is one of the type.
                    if (!field.IsStatic && method.IsStatic && !method.DeclaringType.IsAssignableFrom(method.GetParameters().FirstOrDefault()?.ParameterType))
                        throw new Exception("Can't use the instance field " + field.Name + " for a static method: " + name);
                    continue;
                }
                if (parameter.Name == "__instance" && method.IsStatic)
                    throw new Exception("Can't use an instance parameter for a static method: " + name);
                if (parameter.Name == "__result")
                {
                    Type wanted = parameter.ParameterType.IsByRef ? parameter.ParameterType.GetElementType() : parameter.ParameterType;
                    if (returns == typeof(void) || !wanted.IsAssignableFrom(returns))
                        throw new Exception("Return type " + returns + " can't be assigned to result parameter type " + wanted + ": " + name);
                }
                else if (parameter.Name != "__instance" && method.GetParameters().All(p => p.Name != parameter.Name))
                    throw new Exception("Parameter name " + parameter.Name + " not found: " + name);
            }
        }

        static bool Revert(object __instance)
        {
            var method = (MethodBase)__instance.GetType().GetField("_method", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(__instance);
            patches.Unpatch(method, HarmonyPatchType.All, patches.Id);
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

        /// <summary>A line with an exception ends in " [exception]", which fails the run (setkit/faults.py), with the exception under it.</summary>
        internal static void Logged(string level, string logger, string message, string exception)
        {
            MyLog.Default.WriteLine("Torch " + level + " " + logger + ": " + message + (string.IsNullOrEmpty(exception) ? "" : " [exception]" + Environment.NewLine + exception));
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
