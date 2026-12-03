using System;
using System.Diagnostics;

namespace SETestKit.Testing
{
    /// <summary>
    /// What mods read as DateTime.Now and UtcNow (Scripting sees to that): a tick takes 1/60 s, or longer if it did, and the
    /// time between ticks does not count. Joined players have the server's.
    /// </summary>
    public static class Clock
    {
        static DateTime at = DateTime.UtcNow;
        static long began;

        public static DateTime UtcNow { get { return began == 0 ? at : at + Stopwatch.GetElapsedTime(began); } }
        public static DateTime Now { get { return UtcNow.ToLocalTime(); } }

        internal static void Begin() { began = Stopwatch.GetTimestamp(); }

        internal static void End()
        {
            Follow(at.AddSeconds(1 / 60.0));
            began = 0;
        }

        internal static void Follow(DateTime least)
        {
            DateTime now = UtcNow;
            at = now > least ? now : least;
        }
    }
}
