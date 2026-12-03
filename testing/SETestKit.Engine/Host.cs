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
        public static int Run(string data, string world)
        {
            using (Alive(Path.Combine(data, "alive")))
            {
                try
                {
                    Engine.Start(data);
                    Answer(data, world);
                    return 0;
                }
                catch (Exception e)     // what would have crashed the game
                {
                    MyLog.Default.WriteLine("MyInitializer.OnCrash\n" + e);
                    MyLog.Default.Flush();
                    Console.WriteLine(e);
                    return 1;
                }
            }
        }

        static void Answer(string data, string world)
        {
            double minutes;
            TimeSpan idle = TimeSpan.FromMinutes(double.TryParse(Environment.GetEnvironmentVariable("SIM_IDLE"), out minutes) ? minutes : 30);
            string storage = Path.Combine(data, "Storage", "SETestKitBridge_SETestKitBridge");
            string ready = Path.Combine(storage, "ready.txt"), command = Path.Combine(storage, "cmd.txt"), input = Path.Combine(data, "input.txt");
            while (true)
            {
                Engine.Load(world);
                Until(ready);
                Ticks(60);      // the screens open
                while (true)
                {
                    DateTime begun = DateTime.UtcNow;
                    MyLog.Default.Flush();
                    while (!File.Exists(command))
                    {
                        if (File.Exists(input))
                            Use(input);
                        Thread.Sleep(2);
                        if (DateTime.UtcNow - begun > idle)
                            return;
                    }
                    string first = File.ReadLines(command).FirstOrDefault() ?? "";
                    if (first == "@reload")
                        break;
                    Until(Path.Combine(storage, "res-" + first.TrimStart('@') + ".txt"));
                }
                File.Delete(command);
                Engine.Unload();
            }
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

        static void Ticks(int count)
        {
            while (count-- > 0)
                Engine.Tick();
        }

        static void Until(string file)
        {
            for (int paused = 0; !File.Exists(file); paused = MySandboxGame.IsPaused ? paused + 1 : 0)
            {
                Engine.Tick();
                if (paused == 600)
                    File.WriteAllText(Path.Combine(Engine.Data, "paused.txt"), string.Join(", ", MyScreenManager.Screens.Select(s => s.GetType().Name)));
            }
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
