using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Engine.Multiplayer;
using Sandbox.Engine.Networking;
using Sandbox.Game.Multiplayer;
using Sandbox.Graphics.GUI;
using VRage.FileSystem;
using VRage.Game;
using VRage.GameServices;
using VRage.Utils;

namespace SETestKit.Testing
{
    /// <summary>
    /// The game's engine as a program, for setk sim: it loads a test world and answers the bridge's command files.
    /// Time passes only while a command runs, as fast as it can. In multiplayer, the server steps joined clients in lockstep.
    /// </summary>
    public static partial class Host
    {
        static string data, storage, answer;
        static int paused;
        static bool reload, leaving, answered;
        static int ticks;
        static string mode;     // offline, hosted (players can join) or dedicated

        /// <summary>A folder for its files, then a world and how to run it, or --client and a number.</summary>
        public static int Run(string[] args)
        {
            data = args[0];
            storage = Path.Combine(data, "Storage", "SETestKitBridge_SETestKitBridge");
            using (Alive(Path.Combine(data, "alive")))
            {
                try
                {
                    if (args[1] == "--client")
                        return Guest(int.Parse(args[2]));
                    string world = args[1];
                    mode = args[2];
                    Engine.Start(data, Engine.PlayerId, "Player", mode == "dedicated");
                    while (Play(world))
                        Engine.Unload();
                    Engine.Stop();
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

        static TimeSpan Idle
        {
            get
            {
                double minutes;
                return TimeSpan.FromMinutes(double.TryParse(Environment.GetEnvironmentVariable("SIM_IDLE"), NumberStyles.Float, CultureInfo.InvariantCulture, out minutes) ? minutes : 10);
            }
        }

        /// <summary>Whether to load the world again; not when nothing was asked for a long time.</summary>
        static bool Play(string world)
        {
            string input = Path.Combine(data, "input.txt");
            string portFile = Path.Combine(data, "port");
            Expect("ready.txt");
            reload = false;
            Network.Stop();
            File.Delete(portFile);
            if (mode != "offline")
                Network.StartServer(mode == "dedicated", portFile);
            Engine.Load(world, mode == "hosted");
            Finish();
            if (!Network.Dedicated)
                Ticks(60);      // the screens open
            DateTime used = DateTime.UtcNow;
            while (DateTime.UtcNow - used < Idle)
            {
                if (File.Exists(input))
                    Use(input);
                Notice();
                if (reload)
                    return true;
                if (answer != null)
                    Finish();
                else if (Network.Active && Network.HasWork())
                    Tick();
                else
                {
                    int rest = DateTime.UtcNow - used < TimeSpan.FromSeconds(5) ? 2 : 50;
                    if (Network.Active)
                        Network.WaitWake(rest);
                    else
                        Thread.Sleep(rest);
                    continue;
                }
                used = DateTime.UtcNow;
            }
            return false;
        }

        /// <summary>Hands a command to the bridge between two ticks, and remembers which answer to wait for.</summary>
        static void Notice()
        {
            string asked = Path.Combine(storage, "ask.txt");
            if (!File.Exists(asked))
                return;
            try
            {
                string id = (File.ReadLines(asked).FirstOrDefault() ?? "").TrimStart('@');
                if (id == "hosted" || id == "offline" || id == "dedicated")
                {
                    mode = id;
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
                    Expect("res-" + id + ".txt");
                    File.Move(asked, Path.Combine(storage, "cmd.txt"), true);
                }
            }
            catch (IOException) { }             // Windows: Python may still be finishing its rename; try next tick
            catch (UnauthorizedAccessException) { }
        }

        static void Expect(string file)
        {
            answered = false;
            answer = file;
        }

        /// <summary>Asking the disk after every tick would take longer than many a tick.</summary>
        [HarmonyPatch(typeof(MyFileSystem), "OpenWrite", typeof(string), typeof(FileMode))]
        static class Answered
        {
            static void Postfix(string path)
            {
                if (answer != null && Path.GetFileName(path) == answer)
                    answered = true;
            }
        }

        static void Tick()
        {
            if (++ticks % 60 == 0)  // another setk may have given up on the last command
                Notice();
            Engine.Tick();
            if (Network.Active)
                Network.StepClients(MySandboxGame.Static.SimulationTimeWithSpeed.Ticks);
            paused = MySandboxGame.IsPaused ? paused + 1 : 0;
            if (paused == 600)
                File.WriteAllText(Path.Combine(data, "paused.txt"), string.Join(", ", MyScreenManager.Screens.Select(s => s.GetType().Name)));
        }

        static void Ticks(int count)
        {
            while (count-- > 0)
                Tick();
        }

        static void Finish()
        {
            while (!reload && !answered)
                Tick();
            answer = null;
        }

        static int BeginInput(string input)
        {
            string text;
            try { text = File.ReadAllText(input); }
            catch (IOException) { return 0; }
            catch (UnauthorizedAccessException) { return 0; }
            string[] words = text.Split(' ', 2);
            string[] rest = words[1].Split(' ');
            int time = 12;
            if (words[0] == "type")
                foreach (char letter in words[1])
                    Hands.Both.AddChar(letter);
            else if (words[0] == "click")
                Hands.Both.Click(int.Parse(rest[0]), int.Parse(rest[1]), int.Parse(rest[2]));
            else if (words[0] == "hold" || words[0] == "release")
            {
                if (!Hands.Both.Hold(rest[0], words[0] == "hold", int.Parse(rest[1]), int.Parse(rest[2])))
                    File.WriteAllText(Path.Combine(data, "refused.txt"), "no such key: " + rest[0]);
                time = 1;
            }
            else if (Hands.Both.Press(rest[0]))
                time = Math.Max(1, int.Parse(rest[1]) * 60 / 1000);
            else
                File.WriteAllText(Path.Combine(data, "refused.txt"), "no such key: " + rest[0]);
            return time + 2;
        }

        /// <summary>key ctrl+t 200, click 960 540 1, hold mouse3 960 540, release mouse3 960 540, or type some text. Done when the file is gone.</summary>
        static void Use(string input)
        {
            int total = BeginInput(input);
            if (total == 0)
                return;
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
