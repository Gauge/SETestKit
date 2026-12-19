using System;
using System.Collections.Generic;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;

namespace SETestKit.Testing
{
    /// <summary>For the bridge: gives a player a promote level at the server, as the game's Players screen does in the end. Mods cannot.</summary>
    internal static class Promote
    {
        const long Id = 5354446980;
        static bool registered;

        internal static void Register()
        {
            if (registered || MyAPIUtilities.Static == null)
                return;
            registered = true;
            MyAPIUtilities.Static.RegisterMessageHandler(Id, Handle);
        }

        /// <summary>steam and level in, * out when done. The game sends the new level to every player.</summary>
        static void Handle(object payload)
        {
            var ask = payload as Dictionary<string, string>;
            if (ask == null || MySession.Static == null || Network.Active && !Network.IsServer)
                return;
            MySession.Static.SetUserPromoteLevel(ulong.Parse(ask["steam"]), (MyPromoteLevel)Enum.Parse(typeof(MyPromoteLevel), ask["level"], true));
            ask["*"] = "";
        }
    }
}
