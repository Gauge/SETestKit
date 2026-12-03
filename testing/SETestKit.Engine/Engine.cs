using System;
using System.Collections.Generic;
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
        internal static Action<string> Step = text => { };

        /// <summary>data: the folder with Saves, Mods and Storage. Without one, a temporary folder.</summary>
        internal static void Start(string data = null, ulong userId = PlayerId, string userName = "Player", bool dedicated = false)
        {
            if (MySandboxGame.Static != null)
                return;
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

            Step("settings");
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
                MySandboxGame.ConfigDedicated = cfg;
            }
            new VRage.UserInterface.MyEngine();
            VRageRender.MyRenderProxy.Initialize(new VRageRender.MyNullRender(true));
            VRage.Audio.MyAudio.LoadData(new VRage.Audio.MyAudioInitParams { Instance = new VRage.Audio.MyNullAudio() }, new List<VRage.Data.Audio.MySoundData>(), new List<VRage.Data.Audio.MyAudioEffect>());

            string texts = Path.Combine(MyFileSystem.ContentPath, "Data", "Localization");
            MyTexts.LoadTexts(texts);
            MyTexts.LoadTexts(Path.Combine(texts, "CoreTexts"));

            Step("types");
            Assemblies();
            MyGlobalTypeMetadata.Static.Init(false);

            Step("game");
            var game = (MySandboxGame)RuntimeHelpers.GetUninitializedObject(typeof(SpaceEngineersGame));
            Fill(game);
            MySandboxGame.Static = game;
            game.IsActive = true;
            game.UpdateThread = Thread.CurrentThread;
            game.SessionCompatHelper = (MySessionCompatHelper)Activator.CreateInstance(Sandbox.Game.MyPerGameSettings.CompatHelperType);
            Havok.HkBaseSystem.Init(1 << 24, s => { }, false, new MyCriticalSection_Mutex());
            if (!dedicated)
            {
                typeof(MySandboxGame).GetMethod("InitInput", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(game, null);
                Sandbox.Engine.Utils.MySpaceBindingCreator.CreateBindingDefault();
                VRage.Input.MyInput.Static.LoadContent();
                VRage.Input.MyInput.Static.LoadData(MySandboxGame.Config.ControlsGeneral, MySandboxGame.Config.ControlsButtons, MySandboxGame.Config.ControllerBindings);
            }
            else
            {
                MyScreenManager.UpdateThread = Thread.CurrentThread;
                VRage.Input.MyInput.Initialize(new VRage.Input.MyNullInput());
            }
            new MySpaceGameDefaultIlCompiler().InitIlCompiler();
            MyFakes.ENABLE_SCRIPTS = false;     // LoadingStep loads them
            MySession.LoadingStep += LoadingStep;
        }

        static readonly AnyCaseFiles Files = new AnyCaseFiles();

        internal static void Load(string path, bool hosted = false)
        {
            ulong size;
            Files.Refresh();
            Later.Loading = true;
            var checkpoint = MyLocalCache.LoadCheckpoint(path, out size);
            if (hosted || Network.Dedicated)
            {
                checkpoint.Settings.OnlineMode = MyOnlineModeEnum.PUBLIC;
                if (checkpoint.Settings.MaxPlayers < 8)
                    checkpoint.Settings.MaxPlayers = 8;
                if (hosted)
                    MyFakes.SHOW_FACTIONS_GUI = false;
            }
            if (Network.Dedicated)
            {
                MyMultiplayer.Static = new MyDedicatedServer(new IPEndPoint(IPAddress.Loopback, 27016), s => s);
                MySession.Load(path, checkpoint, size, false);
                MySession.Static.StartServer(MyMultiplayer.Static);
            }
            else
                MySession.Load(path, checkpoint, size, false);
            Later.Loading = false;
            if (!Network.Dedicated)
                Screens.Loaded();
        }

        internal static void LoadMultiplayer(MyObjectBuilder_World world, MyMultiplayerBase multiplayer)
        {
            Files.Refresh();
            Later.Loading = true;
            MyFakes.SHOW_FACTIONS_GUI = false;
            MySession.LoadMultiplayer(world, multiplayer);
            Later.Loading = false;
            Screens.Loaded();
        }

        internal static void Unload()
        {
            ParticleAges.Clear();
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
                Later.Work();
                MyNetworkWriter.SendAll();
            }
        }

        internal static void Tick()
        {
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
                {
                    MyGuiSandbox.Update(16);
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
                RetireParticles();
                if (!Network.Dedicated)
                {
                    MyGuiSandbox.HandleInputAfterSimulation();
                    Screens.Draw();
                }
                Particles.Tick();
                Later.Work();
                if (Network.Active)
                    MyNetworkWriter.SendAll();
            }
        }

        static readonly Dictionary<uint, float> ParticleAges = new Dictionary<uint, float>();

        /// <summary>MyNullRender never notifies MyParticlesManager when effects finish, so expire them here.</summary>
        static void RetireParticles()
        {
            if (MyParticlesManager.InstanceCount == 0)
            {
                ParticleAges.Clear();
                return;
            }
            var remove = new List<uint>();
            foreach (MyParticleEffect effect in MyParticlesManager.Effects)
            {
                float age;
                ParticleAges.TryGetValue(effect.Id, out age);
                age += 1f / 60f;
                ParticleAges[effect.Id] = age;
                if (effect.IsStopped || (effect.Autodelete && !effect.Loop && age >= Math.Max(effect.DurationMax, 0.5f)))
                    remove.Add(effect.Id);
            }
            for (int i = 0; i < remove.Count; i++)
            {
                ParticleAges.Remove(remove[i]);
                MyParticlesManager.OnRemoved(remove[i]);
            }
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
                foreach (var atlas in MyDefinitionManagerBase.Static.GetAllDefinitions<VRage.Game.Definitions.MyGuiTextureAtlasDefinition>())
                    VRage.Game.GUI.MyGuiTextures.Static.AddTextures(atlas);
            if (!Network.Dedicated && step == LoadingProgress.PROGRESS_STEP2_4_POST_LOAD_DEFINITIONS && MyScreenManager.UpdateThread == null)
                Screens.Start();
        }

        static void Platform()
        {
            object types = Activator.CreateInstance(Type.GetType("VRage.Platform.Windows.Serialization.DynamicTypeModel, VRage.Platform.Windows", true), true);
            var system = Idle.Of<IVRageSystem>(("CreateSharedCriticalSection", a => new MyCriticalSection_Mutex()));
            var scripting = new Scripting();
            var window = Idle.Of<IVRageWindow>(("IsActive", a => true), ("ClientSize", a => new VRageMath.Vector2I(Screens.Width, Screens.Height)));
            var windows = Idle.Of<IVRageWindows>(("Window", a => window));
            MyVRage.Init(Idle.Of<IVRagePlatform>(("GetTypeModel", a => types), ("System", a => system), ("Scripting", a => scripting), ("Windows", a => windows), ("Input", a => Hands.Both), ("Input2", a => Hands.Both)));
            NetworkServices.Register();
        }

        static void Assemblies()
        {
            foreach (var part in new[] { ("m_gamePluginAssembly", "SpaceEngineers.Game"), ("m_gameObjBuildersPlugin", "SpaceEngineers.ObjectBuilders"), ("m_sandboxAssembly", "Sandbox.Common"), ("m_sandboxGameAssembly", "Sandbox.Game") })
                typeof(MyPlugins).GetField(part.Item1, BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, Assembly.Load(part.Item2));
        }
    }
}
