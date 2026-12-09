using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Sandbox;
using Sandbox.Engine.Multiplayer;
using Sandbox.Engine.Networking;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage.FileSystem;
using VRage.Game;
using VRage.GameServices;

namespace SETestKit.Testing
{
    /// <summary>A joined player's machine. It ticks when the server does. After leaving it waits to join again, which is quick.</summary>
    public static partial class Host
    {
        static int Guest(int number)
        {
            string join = Path.Combine(data, "join.txt");
            Engine.Start(data, Engine.PlayerId + (ulong)number, "Player" + number, false);
            Engine.Load(Path.Combine(MyFileSystem.ContentPath, "CustomWorlds", "Empty World"));     // the first world takes long, so while nobody waits
            Engine.Tick();
            Engine.Unload();
            int server = 0;
            for (DateTime used = DateTime.UtcNow; DateTime.UtcNow - used < (server == 0 ? Idle : TimeSpan.FromMinutes(1));)
            {
                if (!File.Exists(join))
                {
                    if (server != 0 && Runs(server))
                        used = DateTime.UtcNow;
                    Thread.Sleep(20);
                    continue;
                }
                string[] where;
                try
                {
                    where = File.ReadAllText(join).Split(' ');
                    File.Delete(join);
                }
                catch (IOException) { Thread.Sleep(20); continue; }
                catch (UnauthorizedAccessException) { Thread.Sleep(20); continue; }
                server = int.Parse(where[1]);
                Network.ConnectClient(int.Parse(where[0]));
                if (Join())
                    Stay();
                Engine.Unload();
                MyNetworkWriter.SendAll();
                Network.ClientStepDone(false);
                Network.Stop();
                if (Directory.Exists(storage))
                    File.Delete(Path.Combine(storage, "ready.txt"));
                used = DateTime.UtcNow;
            }
            Engine.Stop();
            return 0;
        }

        static bool Runs(int process)
        {
            try { return !Process.GetProcessById(process).HasExited; }
            catch (ArgumentException) { return false; }
        }

        /// <summary>Gets the world from the server and loads it; not when the server is gone.</summary>
        static bool Join()
        {
            MyObjectBuilder_World world = null;
            MyMultiplayerBase multiplayer = null;
            string refused = null;
            Network.OnWorldReceived = (w, m) =>
            {
                world = w;
                multiplayer = m;
                refused = w == null ? "the server sent no world" : null;
            };
            if (Network.ServerIsDedicated)
            {
                var server = new MyGameServerItem
                {
                    SteamID = Network.ServerId,
                    ConnectionString = "127.0.0.1:27016",
                    ServerVersion = MyFinalBuildConstants.APP_VERSION,
                    Name = "SETestKit",
                };
                var client = new MyMultiplayerClient(server, new MySyncLayer(new MyTransportLayer(2)));
                client.ExperimentalMode = MySandboxGame.Config.ExperimentalMode;
                MyMultiplayer.Static = client;
                client.OnJoin += () => client.DownloadWorld(MyFinalBuildConstants.APP_VERSION);
            }
            else
                MyMultiplayer.JoinLobby(Network.LobbyId, (ok, lobby, code, client) =>
                {
                    if (ok && client != null)
                        client.DownloadWorld(MyFinalBuildConstants.APP_VERSION);
                    else
                        refused = "the server refused: " + code;
                });
            while (Network.ServerAlive)
            {
                if (!Network.ClientWaitStep(100) || !Network.ServerAlive)
                    continue;
                Engine.PumpPreSession();
                if (refused != null)
                    throw new InvalidOperationException(refused);
                if (world != null)
                    Engine.LoadMultiplayer(world, multiplayer);
                Network.ClientStepDone(true);
                if (world != null)
                    return true;
            }
            return false;
        }

        /// <summary>Plays until the player leaves or the server is gone.</summary>
        static void Stay()
        {
            string input = Path.Combine(data, "input.txt");
            Expect("ready.txt");
            leaving = false;
            int pressed = 0;    // ticks until the last key is done with
            while (Network.ServerAlive)
            {
                bool busy = answer != null || pressed > 0;
                bool step = Network.ClientWaitStep(busy ? 50 : 5);
                if (busy ? step && ++ticks % 60 == 0 : !step || ++ticks % 6 == 0)
                {
                    if (!busy && File.Exists(input))
                        pressed = BeginInput(input);
                    Notice();
                    if (leaving)
                        return;
                    if (pressed > 0 || answer != null)
                        Network.ClientWake();
                }
                if (!step || !Network.ServerAlive)
                    continue;
                Engine.Tick();
                if (pressed > 0)
                {
                    pressed--;
                    if (pressed == 2)
                        Hands.Both.Release();
                    if (pressed == 0)
                        File.Delete(input);
                }
                if (answered)
                    answer = null;
                Network.ClientStepDone(answer != null || pressed > 0);
            }
        }
    }
}
