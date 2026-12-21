using HarmonyLib;
using Sandbox.Engine.Utils;
using Sandbox.Game.Entities.Cube;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Components;
using VRage.Plugins;
using VRage.Utils;

namespace SETestKit.FeaturePlugin
{
    /// <summary>
    /// A client plugin as Pulsar would load one, for tests/plugins: it answers a mod message, as Multigrid Projector
    /// answers mods that ask for its API, with what the engine did to it, renames a block called "plugin probe" with a
    /// Harmony patch, and counts MyThirdPersonSpectator.Update ticks.
    /// </summary>
    public class Plugin : IPlugin
    {
        internal static int Inits, Updates, UpdatesAsked, SpectatorUpdates, SpectatorAsked;
        internal static string Game;

        public void Init(object gameInstance)
        {
            Inits++;
            Game = gameInstance?.GetType().Name;
            var harmony = new Harmony("SETestKit.FeaturePlugin");
            harmony.Patch(AccessTools.Method(typeof(MyTerminalBlock), nameof(MyTerminalBlock.SetCustomName), new[] { typeof(string) }), new HarmonyMethod(typeof(Plugin), nameof(Named)));
            harmony.Patch(AccessTools.Method(typeof(MyThirdPersonSpectator), nameof(MyThirdPersonSpectator.Update)), postfix: new HarmonyMethod(typeof(Plugin), nameof(SpectatorUpdated)));
            MyLog.Default.WriteLine("SETestKit plugin: Init");
        }

        public void Update() => Updates++;

        public void Dispose() => MyLog.Default.WriteLine("SETestKit plugin: Dispose after " + Updates + " updates");

        static void Named(ref string text)
        {
            if (text == "plugin probe")
                text = "plugin probe, patched";
        }

        static void SpectatorUpdated() => SpectatorUpdates++;
    }

    /// <summary>A session component from a plugin's assembly: the game registers it with the world, as it does Multigrid Projector's.</summary>
    [MySessionComponentDescriptor(MyUpdateOrder.NoUpdate)]
    public class Session : MySessionComponentBase
    {
        const long Asked = 5354446978, Answer = 5354446979;

        public override void LoadData() => MyAPIGateway.Utilities.RegisterMessageHandler(Asked, Ask);

        protected override void UnloadData() => MyAPIGateway.Utilities.UnregisterMessageHandler(Asked, Ask);

        static void Ask(object message)
        {
            int updates = Plugin.Updates - Plugin.UpdatesAsked;     // since it was last asked: a second of the game is 60
            Plugin.UpdatesAsked = Plugin.Updates;
            int spectator = Plugin.SpectatorUpdates - Plugin.SpectatorAsked;
            Plugin.SpectatorAsked = Plugin.SpectatorUpdates;
            MyAPIGateway.Utilities.SendModMessage(Answer, "init=" + Plugin.Inits + " game=" + Plugin.Game + " updates=" + (updates >= 60 ? "60+" : updates.ToString())
                + " spectator=" + (spectator >= 10 ? "10+" : spectator.ToString()));
        }
    }
}
