using System.Reflection;
using NLog;
using Sandbox.Game.Entities.Cube;
using Torch;
using Torch.API;
using Torch.API.Managers;
using Torch.API.Session;
using Torch.Commands;
using Torch.Commands.Permissions;
using Torch.Managers.PatchManager;
using VRage.Game.ModAPI;

namespace SETestKit.TorchPlugin
{
    /// <summary>
    /// The kit's test Torch plugin (tests/torch): counts its Init, Updates and the session's Loaded, renames a block called
    /// "torch probe" with a PatchManager prefix, and answers !setk ping (anyone) and !setk admin (admins only) in chat.
    /// </summary>
    public class Plugin : TorchPluginBase
    {
        static readonly Logger Log = LogManager.GetCurrentClassLogger();
        internal static int Inits, Updates, Loaded;

        public override void Init(ITorchBase torch)
        {
            base.Init(torch);
            Inits++;
            torch.Managers.GetManager<ITorchSessionManager>().SessionStateChanged += (session, state) =>
            {
                if (state == TorchSessionState.Loaded)
                    Loaded++;
            };
            Log.Info("SETestKit Torch plugin: Init, storage " + (StoragePath != null));
        }

        public override void Update() => Updates++;

        public override void Dispose() => Log.Info("SETestKit Torch plugin: Dispose after " + Updates + " updates");
    }

    [PatchShim]
    public static class Probe
    {
        public static void Patch(PatchContext context)
        {
            var method = typeof(MyTerminalBlock).GetMethod(nameof(MyTerminalBlock.SetCustomName), new[] { typeof(string) });
            context.GetPattern(method).Prefixes.Add(typeof(Probe).GetMethod(nameof(Named), BindingFlags.Static | BindingFlags.NonPublic));
        }

        static void Named(ref string text)
        {
            if (text == "torch probe")
                text = "torch probe, patched";
        }
    }

    [Category("setk")]
    public class Commands : CommandModule
    {
        [Command("ping", "What the kit's test plugin has seen")]
        [Permission(MyPromoteLevel.None)]
        public void Ping() => Context.Respond("pong init=" + Plugin.Inits + " loaded=" + Plugin.Loaded + " updates="
            + (Plugin.Updates >= 60 ? "60+" : Plugin.Updates.ToString()) + " session=" + Context.Torch.CurrentSession?.State);

        [Command("admin", "Admins only")]
        [Permission(MyPromoteLevel.Admin)]
        public void Admin() => Context.Respond("admitted " + Context.Player?.DisplayName);
    }
}
