using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Sandbox;
using Sandbox.Engine.Multiplayer;
using Sandbox.Engine.Networking;
using Sandbox.Engine.Utils;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using Sandbox.Graphics.GUI;
using SpaceEngineers.Game;
using VRage;
using VRage.FileSystem;
using VRage.Game;
using VRage.Game.ObjectBuilder;
using VRage.GameServices;
using VRage.Library.Utils;
using VRage.Plugins;
using VRage.Scripting;
using VRage.Serialization;
using VRage.Utils;

namespace SETestKit.Testing
{
    /// <summary>The game's engine in this process: no window, no graphics, no sound, no Steam.</summary>
    internal static class Engine
    {
        internal const ulong PlayerId = 76561190000000001;
        internal static string Data;
        internal static string Clipboard = "";

        /// <summary>data: the folder with Saves, Mods and Storage. Without one, a temporary folder.</summary>
        internal static void Start(string data = null, ulong userId = PlayerId, string userName = "Player", bool dedicated = false)
        {
            if (MySandboxGame.Static != null)
                return;
            // MyInitializer.InitExceptionHandling and ParallelTasks' workers set InvariantCulture on their own threads, not DefaultThreadCurrentCulture.
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentUICulture = CultureInfo.InvariantCulture;
            Sandbox.Engine.Platform.Game.IsDedicated = dedicated;
            Network.Configure(userId, userName, dedicated);
            Data = data ?? Path.Combine(Path.GetTempPath(), "setk-engine-" + Environment.UserName, "data-" + Environment.ProcessId);
            Directory.CreateDirectory(Data);
            if (data == null)
                AppDomain.CurrentDomain.ProcessExit += (s, e) => { try { Directory.Delete(Data, true); } catch (IOException) { } };

            Patches.Apply();
            MyUtils.MainThread = Thread.CurrentThread;
            VRageMath.MyMath.InitializeFastSin();
            MyLog.Default = new MyLog(true);
            System.Diagnostics.Trace.Listeners.Clear();
            MyFileSystem.ExePath = Natives.Game;
            MyFileSystem.RootPath = Path.GetDirectoryName(Natives.Game) ?? Natives.Game;
            MyFileSystem.Init(Path.Combine(Natives.Game, "..", "Content"), Data);
            MyFileSystem.InitUserSpecific(userId.ToString());
            MyLog.Default.Init("game.log", new System.Text.StringBuilder("1"));
            MySandboxGame.Log = MyLog.Default;
            MyDefaultLogInject.Init(MyLog.Default.WriteLine);
            MyFileSystem.ReplaceFileProvider<MyClassicFileProvider>(Files);
            ParallelTasks.Parallel.Scheduler = new Later();
            Platform();

            SpaceEngineersGame.SetupBasicGameInfo();
            SpaceEngineersGame.SetupPerGameSettings();
            MyFinalBuildConstants.APP_VERSION = Sandbox.Game.MyPerGameSettings.BasicGameInfo.GameVersion.Value;
            MyFakes.ENABLE_RAGDOLL = false;
            MyFakes.ENABLE_WAIT_UNTIL_CLIPMAPS_READY = false;
            MyFakes.ENABLE_HAVOK_MULTITHREADING = false;
            MyFakes.ENABLE_HAVOK_PARALLEL_SCHEDULING = false;
            MyFakes.ENABLE_PRELOAD_DEFINITIONS = true;
            MyFakes.NETWORK_SINGLE_THREADED = true;
            MySandboxGame.Config = new MyConfig("SpaceEngineers.cfg");
            MySandboxGame.Config.Load();
            if (dedicated)
            {
                var cfg = new MyConfigDedicated<MyObjectBuilder_SessionSettings>("SpaceEngineers-Dedicated.cfg");
                cfg.ServerName = "SETestKit";
                cfg.ServerPasswordSalt = Convert.ToBase64String(new byte[16]);
                cfg.ServerPasswordHash = "";
                cfg.AutoRestartSave = false;    // else unloading saves the last scenario's world over the one setk has just built, as the other modes never do
                MySandboxGame.ConfigDedicated = cfg;
            }
            new VRage.UserInterface.MyEngine();
            VRageRender.MyRenderProxy.Initialize(new VRageRender.MyNullRender(true));
            VRage.Audio.MyAudio.LoadData(new VRage.Audio.MyAudioInitParams { Instance = dedicated ? new VRage.Audio.MyNullAudio() : new Sounds() }, new List<VRage.Data.Audio.MySoundData>(), new List<VRage.Data.Audio.MyAudioEffect>());

            string texts = Path.Combine(MyFileSystem.ContentPath, "Data", "Localization");
            MyTexts.LoadTexts(texts);
            MyTexts.LoadTexts(Path.Combine(texts, "CoreTexts"));

            Assemblies();
            MyGlobalTypeMetadata.Static.Init(false);

            var game = (MySandboxGame)RuntimeHelpers.GetUninitializedObject(typeof(SpaceEngineersGame));
            Fill(game);
            MySandboxGame.Static = game;
            game.IsActive = true;
            game.UpdateThread = Thread.CurrentThread;
            VRage.Game.Components.MyPositionComponentBase.OnReportInvalidMatrix = game.ReportInvalidMatrix;     // with it, the game refuses positions that are no numbers
            game.SessionCompatHelper = (MySessionCompatHelper)Activator.CreateInstance(Sandbox.Game.MyPerGameSettings.CompatHelperType);
            MyFakes.PRECISE_SIM_SPEED = true;   // the other way counts ticks in a second of the clock on the wall
            Look.Field(typeof(Sandbox.Engine.Platform.Game), "m_targetMs", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, 1000 / 60f);
            Havok.HkBaseSystem.Init(1 << 24, s => { }, false, new MyCriticalSection_Mutex());
            if (!dedicated)
            {
                Look.Method(typeof(MySandboxGame), "InitInput", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(game, null);
                Sandbox.Engine.Utils.MySpaceBindingCreator.CreateBindingDefault();
                if (VRage.Input.MyInput.Static != null)
                {
                    VRage.Input.MyInput.Static.LoadContent();
                    VRage.Input.MyInput.Static.LoadData(MySandboxGame.Config.ControlsGeneral, MySandboxGame.Config.ControlsButtons, MySandboxGame.Config.ControllerBindings);
                }
            }
            else
            {
                MyScreenManager.UpdateThread = Thread.CurrentThread;
                VRage.Input.MyInput.Initialize(new VRage.Input.MyNullInput());
            }
            new MySpaceGameDefaultIlCompiler().InitIlCompiler();
            MyFakes.ENABLE_SCRIPTS = false;     // LoadingStep loads them
            MySession.LoadingStep += LoadingStep;
            Look.Report();
            Thread screens = MyScreenManager.UpdateThread;
            MyScreenManager.UpdateThread = Thread.CurrentThread;     // in the game the screens are up before plugins start; here they come with the world
            foreach (IPlugin plugin in MyPlugins.Plugins)
            {
                MyLog.Default.WriteLine("Plugin Init: " + plugin.GetType());
                plugin.Init(game);
            }
            Torch.Start();
            MyScreenManager.UpdateThread = screens;
        }

        /// <summary>What the game does at exit: each plugin's Dispose.</summary>
        internal static void Stop()
        {
            Torch.Stop();
            if (MyPlugins.Loaded)
                MyPlugins.Unload();
        }

        static readonly AnyCaseFiles Files = new AnyCaseFiles();

        internal static void Load(string path, bool hosted = false)
        {
            ulong size;
            Files.Refresh();
            Clock.Begin();
            Later.Loading = true;
            var checkpoint = MyLocalCache.LoadCheckpoint(path, out size);
            if (hosted || Network.Dedicated)
            {
                checkpoint.Settings.OnlineMode = MyOnlineModeEnum.PUBLIC;
                if (checkpoint.Settings.MaxPlayers < 8)
                    checkpoint.Settings.MaxPlayers = 8;
            }
            else
                checkpoint.Settings.OnlineMode = MyOnlineModeEnum.OFFLINE;     // a world saved while players could join says PUBLIC, which the game refuses to load offline
            if (Network.Dedicated)
            {
                MyMultiplayer.Static = new MyDedicatedServer(new IPEndPoint(IPAddress.Loopback, 27016), s => s);
                MySession.Load(path, checkpoint, size, false);
                MySession.Static.StartServer(MyMultiplayer.Static);
            }
            else
                MySession.Load(path, checkpoint, size, false);
            Later.Loading = false;
            Clock.End();
            if (!Network.Dedicated)
                Screens.Loaded();
        }

        internal static void LoadMultiplayer(MyObjectBuilder_World world, MyMultiplayerBase multiplayer)
        {
            Files.Refresh();
            Clock.Begin();
            Later.Loading = true;
            MySession.LoadMultiplayer(world, multiplayer);
            Later.Loading = false;
            Clock.End();
            Screens.Loaded();
        }

        internal static void Unload()
        {
            Profiler.Reset();
            Hands.Both.Clear();
            Clipboard = "";
            if (MySession.Static != null)
                MySession.Static.Unload();
            MySession.Static = null;
            if (MyMultiplayer.Static != null)
                MyMultiplayer.Static.Dispose();
        }

        internal static void PumpPreSession()
        {
            using (Havok.HkAccessControl.PushState(Havok.HkAccessControl.AccessState.Exclusive))
            {
                MySandboxGame.Static.ProcessInvoke();
                Sync.Layer?.TransportLayer.Tick();
                MyGameService.Update();
                MyNetworkMonitor.Update();
                MyNetworkReader.Process();
                Later.EndTick();
                MyNetworkWriter.SendAll();
            }
        }

        internal static void Tick()
        {
            Clock.Begin();
            using (Havok.HkAccessControl.PushState(Havok.HkAccessControl.AccessState.Exclusive))
            {
                MySandboxGame.Static.ProcessInvoke();
                if (Network.Active)
                {
                    Sync.Layer?.TransportLayer.Tick();
                    MyGameService.Update();
                    MyNetworkMonitor.Update();
                    MyNetworkReader.Process();
                }
                if (!Network.Dedicated)
                    MyGuiSandbox.Update(16);
                foreach (IHandleInputPlugin plugin in MyPlugins.HandleInputPlugins)
                    plugin.HandleInput();
                if (!Network.Dedicated)
                {
                    MyGuiSandbox.HandleInput();
                    MySession.Static.HandleInput();
                }
                MySandboxGame.Static.m_totalTime += MyTimeSpan.FromSeconds(1 / 60.0);
                MySandboxGame.Static.m_updateCounter++;
                if (Network.Active && !Network.IsServer && Network.ServerSimTicks > 0)
                    MySandboxGame.Static.m_simulationTimeWithSpeed = new MyTimeSpan(Network.ServerSimTicks);
                else
                    MySandboxGame.Static.m_simulationTimeWithSpeed += MyTimeSpan.FromMilliseconds(1000.0 / 60.0 * MyFakes.SIMULATION_SPEED);
                if (Network.Active)
                    MyMultiplayer.Static?.ReplicationLayer.AdvanceSyncTime();
                MySession.Static.Update(MySandboxGame.Static.TotalTime);
                if (!Network.Dedicated)
                    MyGuiSandbox.HandleInputAfterSimulation();
                foreach (IPlugin plugin in MyPlugins.Plugins)
                    plugin.Update();
                Torch.Update();
                if (!Network.Dedicated)
                {
                    Screens.Draw();
                    Sounds.Static.Tick();
                }
                Particles.Tick();
                Later.EndTick();
                if (Network.Active)
                    MyNetworkWriter.SendAll();
            }
            Clock.End();
        }

        /// <summary>What the game object's field initialisers would do: its constructor starts too much.</summary>
        static void Fill(object made)
        {
            for (Type type = made.GetType(); type != typeof(object); type = type.BaseType)
                foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (field.GetValue(made) == null && field.FieldType.IsGenericType && field.FieldType.GetConstructor(Type.EmptyTypes) != null)
                        field.SetValue(made, Activator.CreateInstance(field.FieldType));
        }

        static void LoadingStep(LoadingProgress step)
        {
            if (step == LoadingProgress.PROGRESS_STEP2_2_AFTER_COMPILE_SCRIPTS)
                Scripting.LoadMods(MySession.Static);
            if (step == LoadingProgress.PROGRESS_STEP2_4_POST_LOAD_DEFINITIONS)
            {
                Profiler.Register();
                Promote.Register();
                foreach (var atlas in MyDefinitionManagerBase.Static.GetAllDefinitions<VRage.Game.Definitions.MyGuiTextureAtlasDefinition>())
                    VRage.Game.GUI.MyGuiTextures.Static.AddTextures(atlas);
            }
            if (!Network.Dedicated && step == LoadingProgress.PROGRESS_STEP2_4_POST_LOAD_DEFINITIONS && MyScreenManager.UpdateThread == null)
                Screens.Start();
        }

        static void Platform()
        {
            Type dynamicTypeModel = Look.Type("VRage.Platform.Windows.Serialization.DynamicTypeModel, VRage.Platform.Windows");
            object types = dynamicTypeModel != null ? Activator.CreateInstance(dynamicTypeModel, true) : null;
            var system = Idle.Of<IVRageSystem>(
                ("CreateSharedCriticalSection", a => new MyCriticalSection_Mutex()),
                ("get_Clipboard", a => Clipboard),
                ("set_Clipboard", a => { Clipboard = (string)a[0] ?? ""; return null; }));
            var scripting = new Scripting();
            var window = Idle.Of<IVRageWindow>(("IsActive", a => true), ("ClientSize", a => new VRageMath.Vector2I(Screens.Width, Screens.Height)));
            var windows = Idle.Of<IVRageWindows>(("Window", a => window));
            var render = Idle.Of<IVRageRender>(("GetMemoryBudgetForGeneratedTextures", a => 1UL << 30));    // without it no LCD is near enough to draw
            MyVRage.Init(Idle.Of<IVRagePlatform>(("Render", a => render), ("GetTypeModel", a => types), ("System", a => system), ("Scripting", a => scripting), ("Windows", a => windows), ("Input", a => Hands.Both), ("Input2", a => Hands.Both)));
            NetworkServices.Register();
        }

        static void Assemblies()
        {
            foreach (var part in new[] { ("m_gamePluginAssembly", "SpaceEngineers.Game"), ("m_gameObjBuildersPlugin", "SpaceEngineers.ObjectBuilders"), ("m_sandboxAssembly", "Sandbox.Common"), ("m_sandboxGameAssembly", "Sandbox.Game") })
                Look.Field(typeof(MyPlugins), part.Item1, BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, Assembly.Load(part.Item2));
            // Client plugins (SIM_PLUGINS), loaded as the dedicated server loads its plugins: their types join the game's (session components, blocks), their IPlugin runs.
            // Torch plugins among them run as Torch runs them (Torch.cs).
            string plugins = Environment.GetEnvironmentVariable("SIM_PLUGINS");
            if (string.IsNullOrWhiteSpace(plugins))
                return;
            List<string> client = Torch.Take(plugins.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Path.GetFullPath).ToList());
            if (client.Count == 0)
                return;
            MyPlugins.RegisterUserAssemblyFiles(client);
            MyPlugins.Load();
        }
    }
}
