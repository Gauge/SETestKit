using System;
using System.IO;
using System.Linq;
using System.Threading;
using Sandbox;
using Sandbox.Graphics.GUI;
using VRage.Utils;

namespace SETestKit.Testing
{
    /// <summary>
    /// The game's engine as a program, for setk sim: it loads a test world and answers the bridge's command files.
    /// Time passes only while a command runs, as fast as it can.
    /// </summary>
    public static class Host
    {
        static string data, storage, answer;
        static int paused;
        static bool reload;

        public static int Run(string folder, string world)
        {
            data = folder;
            storage = Path.Combine(data, "Storage", "SETestKitBridge_SETestKitBridge");
            using (Alive(Path.Combine(data, "alive")))
            {
                try
                {
                    Engine.Start(data);
                    while (Play(world))
                        Engine.Unload();
                    return 0;
                }
                catch (Exception e)     // what would have crashed the game
                {
                    MyLog.Default?.WriteLine("MyInitializer.OnCrash\n" + e);
                    Console.WriteLine(e);
                    return 1;
                }
            }
        }

        /// <summary>Whether to load the world again; not when nothing was asked for a long time.</summary>
        static bool Play(string world)
        {
            double minutes;
            TimeSpan idle = TimeSpan.FromMinutes(double.TryParse(Environment.GetEnvironmentVariable("SIM_IDLE"), out minutes) ? minutes : 10);
            string input = Path.Combine(data, "input.txt");
            answer = Path.Combine(storage, "ready.txt");
            reload = false;
            Engine.Load(world);
            Finish();
            Ticks(60);      // the screens open
            DateTime used = DateTime.UtcNow;
            while (DateTime.UtcNow - used < idle)
            {
                if (File.Exists(input))
                    Use(input);
                Notice();
                if (reload)
                    return true;
                if (answer == null)
                {
                    Thread.Sleep(DateTime.UtcNow - used < TimeSpan.FromSeconds(5) ? 2 : 50);
                    continue;
                }
                Finish();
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
            string id = (File.ReadLines(asked).FirstOrDefault() ?? "").TrimStart('@');
            reload = id == "reload";
            if (reload)
                File.Delete(asked);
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
            while (!reload && !File.Exists(answer))
                Tick();
            answer = null;
        }

        /// <summary>key ctrl+t 200, click 960 540 1, or type some text. Done when the file is gone.</summary>
        static void Use(string input)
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
            Ticks(time);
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
