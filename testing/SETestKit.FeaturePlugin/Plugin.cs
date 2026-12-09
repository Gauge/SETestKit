using HarmonyLib;
using Sandbox.Game.Entities.Cube;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Components;
using VRage.Plugins;
using VRage.Utils;

namespace SETestKit.FeaturePlugin
{
    /// <summary>
    /// A client plugin as Pulsar would load one, for tests/features (modding/plugins): it answers a mod message, as Multigrid Projector
    /// answers mods that ask for its API, with what the engine did to it, and renames a block called "plugin probe" with a Harmony patch.
    /// </summary>
    public class Plugin : IPlugin
    {
        internal static int Inits, Updates, UpdatesAsked;
        internal static string Game;

        public void Init(object gameInstance)
        {
            Inits++;
            Game = gameInstance?.GetType().Name;
            new Harmony("SETestKit.FeaturePlugin").Patch(AccessTools.Method(typeof(MyTerminalBlock), nameof(MyTerminalBlock.SetCustomName), new[] { typeof(string) }), new HarmonyMethod(typeof(Plugin), nameof(Named)));
            MyLog.Default.WriteLine("SETestKit plugin: Init");
        }

        public void Update() => Updates++;

        public void Dispose() => MyLog.Default.WriteLine("SETestKit plugin: Dispose after " + Updates + " updates");

        static void Named(ref string text)
        {
            if (text == "plugin probe")
                text = "plugin probe, patched";
        }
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
            MyAPIGateway.Utilities.SendModMessage(Answer, "init=" + Plugin.Inits + " game=" + Plugin.Game + " updates=" + (updates >= 60 ? "60+" : updates.ToString()));
        }
    }
}
