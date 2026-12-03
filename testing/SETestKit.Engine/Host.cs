using System;
using System.IO;
using System.Linq;
using System.Threading;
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
            string ready = Path.Combine(storage, "ready.txt"), command = Path.Combine(storage, "cmd.txt");
            while (true)
            {
                Engine.Load(world);
                Until(ready);
                while (true)
                {
                    DateTime begun = DateTime.UtcNow;
                    MyLog.Default.Flush();
                    while (!File.Exists(command))
                    {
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

        static void Until(string file)
        {
            while (!File.Exists(file))
                Engine.Tick();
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
