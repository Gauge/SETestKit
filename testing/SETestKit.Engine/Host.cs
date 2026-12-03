using System;
using System.IO;
using System.Linq;
using System.Threading;
using Sandbox;
using Sandbox.Engine.Multiplayer;
using Sandbox.Engine.Networking;
using Sandbox.Game.Multiplayer;
using Sandbox.Graphics.GUI;
using VRage.Game;
using VRage.GameServices;
using VRage.Utils;

namespace SETestKit.Testing
{
    /// <summary>
    /// The game's engine as a program, for setk sim: it loads a test world and answers the bridge's command files.
    /// Time passes only while a command runs, as fast as it can. In multiplayer, the server steps joined clients in lockstep.
    /// </summary>
    public static class Host
    {
        static string data, storage, answer;
        static int paused;
        static bool reload, leaving, hostedMode, dedicatedMode;

        public static int Run(string folder, string world)
        {
            return Run(new[] { folder, world });
        }

        public static int Run(string[] args)
        {
            data = args[0];
            storage = Path.Combine(data, "Storage", "SETestKitBridge_SETestKitBridge");
            using (Alive(Path.Combine(data, "alive")))
            {
                try
                {
                    if (args.Length >= 4 && args[1] == "--client")
                        return RunClient(int.Parse(args[2]), int.Parse(args[3]));
                    string world = args[1];
                    hostedMode = args.Contains("--hosted");
                    dedicatedMode = args.Contains("--dedicated");
                    Engine.Start(data, Engine.PlayerId, "Player", dedicatedMode);
                    while (Play(world))
                        Engine.Unload();
                    Network.Stop();
                    return 0;
                }
                catch (Exception e)     // what would have crashed the game
                {
                    MyLog.Default?.WriteLine("MyInitializer.OnCrash\n" + e);
                    Console.WriteLine(e);
                    Network.Stop();
                    return 1;
                }
            }
        }

        /// <summary>Whether to load the world again; not when nothing was asked for a long time.</summary>
        static bool Play(string world)
        {
            double minutes;
            TimeSpan idle = TimeSpan.FromMinutes(double.TryParse(Environment.GetEnvironmentVariable("SIM_IDLE"), out minutes) ? minutes : 30);
            string input = Path.Combine(data, "input.txt");
            string portFile = Path.Combine(data, "net.port");
            answer = Path.Combine(storage, "ready.txt");
            reload = false;
            if (hostedMode || dedicatedMode)
                Network.StartServer(dedicatedMode, portFile);
            else
            {
                Network.Stop();
                if (File.Exists(portFile))
                    File.Delete(portFile);
            }
            Engine.Load(world, hostedMode);
            Finish();
            if (!dedicatedMode)
                Ticks(60);      // the screens open
            DateTime used = DateTime.UtcNow;
            while (DateTime.UtcNow - used < idle)
            {
                if (!dedicatedMode && File.Exists(input))
                    Use(input);
                Notice();
                if (reload)
                    return true;
                if (answer != null)
                {
                    Finish();
                    used = DateTime.UtcNow;
                    continue;
                }
                if (Network.Active && Network.HasWork())
                {
                    Tick();
                    used = DateTime.UtcNow;
                    continue;
                }
                if (Network.Active)
                    Network.WaitWake(5);
                else
                    Thread.Sleep(2);
            }
            return false;
        }

        static int RunClient(int index, int port)
        {
            ulong userId = Engine.PlayerId + (ulong)index;
            string userName = "Player" + index;
            Engine.Start(data, userId, userName, false);
            Network.ConnectClient(port);

            MyObjectBuilder_World receivedWorld = null;
            MyMultiplayerBase receivedMp = null;
            bool worldArrived = false;
            string joinError = null;
            Network.OnWorldReceived = (w, mp) => { receivedWorld = w; receivedMp = mp; worldArrived = true; };

            if (!Network.ServerIsDedicated)
            {
                MyMultiplayer.JoinLobby(Network.LobbyId, (ok, lobby, code, mp) =>
                {
                    if (!ok || mp == null)
                        joinError = "JoinLobby failed: " + code;
                    else
                        mp.DownloadWorld(MyFinalBuildConstants.APP_VERSION);
                });
            }
            else
            {
                var server = new MyGameServerItem
                {
                    SteamID = Network.ServerId,
                    ConnectionString = "127.0.0.1:27016",
                    ServerVersion = MyFinalBuildConstants.APP_VERSION,
                    Name = "SETestKit",
                };
                var mp = new MyMultiplayerClient(server, new MySyncLayer(new MyTransportLayer(2)));
                mp.ExperimentalMode = MySandboxGame.Config.ExperimentalMode;
                MyMultiplayer.Static = mp;
                mp.OnJoin = (Action)Delegate.Combine(mp.OnJoin, (Action)(() => mp.DownloadWorld(MyFinalBuildConstants.APP_VERSION)));
            }

            while (Network.ServerAlive && !worldArrived)
            {
                if (!Network.ClientWaitStep(100))
                    continue;
                if (!Network.ServerAlive)
                    return 0;
                Engine.PumpPreSession();
                if (joinError != null)
                    throw new InvalidOperationException(joinError);
                if (worldArrived)
                {
                    if (receivedWorld == null)
                        throw new InvalidOperationException("server sent null or unreadable world");
                    Engine.LoadMultiplayer(receivedWorld, receivedMp);
                }
                Network.ClientStepDone(true);
            }
            if (!Network.ServerAlive)
                return 0;

            string input = Path.Combine(data, "input.txt");
            answer = Path.Combine(storage, "ready.txt");
            leaving = false;
            int inputSteps = 0;

            while (Network.ServerAlive)
            {
                if (answer == null && inputSteps == 0)
                {
                    Notice();
                    if (leaving)
                    {
                        ClientLeave();
                        return 0;
                    }
                    if (answer != null || File.Exists(input))
                        Network.ClientWake();
                }
                if (!Network.ClientWaitStep(answer != null || inputSteps > 0 ? 50 : 5))
                    continue;
                if (!Network.ServerAlive)
                    return 0;
                if (inputSteps == 0 && File.Exists(input))
                    inputSteps = BeginInput(input);
                Notice();
                if (leaving)
                {
                    ClientLeave();
                    return 0;
                }
                Engine.Tick();
                if (inputSteps > 0)
                {
                    inputSteps--;
                    if (inputSteps == 2)
                        Hands.Both.Release();
                    if (inputSteps == 0 && File.Exists(input))
                        File.Delete(input);
                }
                if (answer != null && File.Exists(answer))
                    answer = null;
                bool busy = answer != null || inputSteps > 0 || File.Exists(Path.Combine(storage, "ask.txt")) || File.Exists(input);
                Network.ClientStepDone(busy);
            }
            Network.Stop();
            return 0;
        }

        static void ClientLeave()
        {
            if (MyMultiplayer.Static != null)
            {
                MyMultiplayer.Static.Dispose();
                MyNetworkWriter.SendAll();
            }
            Network.ClientStepDone(false);
            Network.Stop();
        }

        /// <summary>Hands a command to the bridge between two ticks, and remembers which answer to wait for.</summary>
        static void Notice()
        {
            string asked = Path.Combine(storage, "ask.txt");
            if (!File.Exists(asked))
                return;
            string id = (File.ReadLines(asked).FirstOrDefault() ?? "").TrimStart('@');
            if (id == "reload" || id == "hosted" || id == "offline")
            {
                if (id == "hosted") hostedMode = true;
                else if (id == "offline") hostedMode = false;
                reload = true;
                File.Delete(asked);
            }
            else if (id == "leave")
            {
                leaving = true;
                File.Delete(asked);
            }
            else
            {
                answer = Path.Combine(storage, "res-" + id + ".txt");
                File.Move(asked, Path.Combine(storage, "cmd.txt"), true);
            }
        }

        static void Tick()
        {
            Notice();
            Engine.Tick();
            if (Network.Active)
                Network.StepClients(MySandboxGame.Static.SimulationTimeWithSpeed.Ticks);
            if (!dedicatedMode)
            {
                paused = MySandboxGame.IsPaused ? paused + 1 : 0;
                if (paused == 600)
                    File.WriteAllText(Path.Combine(data, "paused.txt"), string.Join(", ", MyScreenManager.Screens.Select(s => s.GetType().Name)));
            }
        }

        static void Ticks(int count)
        {
            while (count-- > 0)
                Tick();
        }

        static void Finish()
        {
            while (!reload && !File.Exists(answer))
                Tick();
            answer = null;
        }

        static int BeginInput(string input)
        {
            string[] words = File.ReadAllText(input).Split(' ', 2);
            string[] rest = words[1].Split(' ');
            int time = 12;
            if (words[0] == "type")
                foreach (char letter in words[1])
                    Hands.Both.AddChar(letter);
            else if (words[0] == "click")
                Hands.Both.Click(int.Parse(rest[0]), int.Parse(rest[1]), int.Parse(rest[2]));
            else
            {
                Hands.Both.Press(rest[0]);
                time = Math.Max(1, int.Parse(rest[1]) * 60 / 1000);
            }
            return time + 2;
        }

        /// <summary>key ctrl+t 200, click 960 540 1, or type some text. Done when the file is gone.</summary>
        static void Use(string input)
        {
            int total = BeginInput(input);
            Ticks(total - 2);
            Hands.Both.Release();
            Ticks(2);
            File.Delete(input);
        }

        /// <summary>Locked for as long as this process lives: how setk knows.</summary>
        static FileStream Alive(string file)
        {
            while (true)
                try { return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) { Thread.Sleep(10); }
        }
    }
}
