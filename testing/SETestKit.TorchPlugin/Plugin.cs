using System;
using System.Reflection;
using NLog;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities.Cube;
using Torch;
using Torch.API;
using Torch.API.Managers;
using Torch.API.Session;
using Torch.Commands;
using Torch.Commands.Permissions;
using Torch.Managers;
using Torch.Managers.PatchManager;
using VRage.Game.ModAPI;

namespace SETestKit.TorchPlugin
{
    /// <summary>
    /// The kit's test Torch plugin (tests/torch). What it saw, !setk ping answers: its Init, Updates and the session's states;
    /// a session manager from a factory, its [Dependency] and when it was attached and detached; a factory added while the
    /// session loads; whether Torch.Invoke waited for the next tick; a library beside it; chat its own PatchManager prefix
    /// heard on the chat method Torch hears commands on. Another prefix renames a block called "torch probe".
    /// </summary>
    public class Plugin : TorchPluginBase
    {
        static readonly Logger Log = LogManager.GetCurrentClassLogger();
        internal static int Inits, Updates, Loaded;
        internal static bool ChatWhileLoading, LateAdded;

        public override void Init(ITorchBase torch)
        {
            base.Init(torch);
            Inits++;
            var sessions = torch.Managers.GetManager<ITorchSessionManager>();
            sessions.AddFactory(session => new Probe(session.Torch));
            sessions.SessionStateChanged += (session, state) =>
            {
                if (state == TorchSessionState.Loading)
                {
                    // Torch makes the session's managers only once it has loaded.
                    ChatWhileLoading = session.Managers.GetManager<IChatManagerServer>() != null;
                    if (!LateAdded)
                        LateAdded = sessions.AddFactory(later => new Late(later.Torch));
                }
                if (state == TorchSessionState.Loaded)
                    Loaded++;
            };
            Log.Info("SETestKit Torch plugin: Init, storage " + (StoragePath != null));
        }

        public override void Update() => Updates++;

        public override void Dispose() => Log.Info("SETestKit Torch plugin: Dispose after " + Updates + " updates, session " + (Torch.CurrentSession?.State.ToString() ?? "gone")
            + ", probe detached at " + Probe.Detached);
    }

    /// <summary>A session manager: Torch fills its [Dependency] before Attach, and detaches it while the session unloads.</summary>
    public class Probe : Manager
    {
        [Dependency] IChatManagerServer chat;
        internal static string Attached = "never", Detached = "never";

        public Probe(ITorchBase torch) : base(torch) { }

        public override void Attach() => Attached = (chat != null ? "with chat" : "without chat") + " at " + Torch.CurrentSession?.State;

        public override void Detach() => Detached = "" + Torch.CurrentSession?.State;
    }

    public class Late : Manager
    {
        internal static int Made;

        public Late(ITorchBase torch) : base(torch) => Made++;
    }

    [PatchShim]
    public static class Patches
    {
        internal static int Heard;

        public static void Patch(PatchContext context)
        {
            var named = typeof(MyTerminalBlock).GetMethod(nameof(MyTerminalBlock.SetCustomName), new[] { typeof(string) });
            context.GetPattern(named).Prefixes.Add(typeof(Patches).GetMethod(nameof(Named), BindingFlags.Static | BindingFlags.NonPublic));
            var chat = typeof(MyMultiplayerBase).GetMethod("OnChatMessageReceived_Server", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            context.GetPattern(chat).Prefixes.Add(typeof(Patches).GetMethod(nameof(Chatted), BindingFlags.Static | BindingFlags.NonPublic));
        }

        static void Named(ref string text)
        {
            if (text == "torch probe")
                text = "torch probe, patched";
        }

        static void Chatted() => Heard++;
    }

    [Category("setk")]
    public class Commands : CommandModule
    {
        [Command("ping", "What the kit's test plugin has seen")]
        [Permission(MyPromoteLevel.None)]
        public void Ping()
        {
            bool ran = false;
            Context.Torch.Invoke(() => ran = true);
            Context.Respond("pong init=" + Plugin.Inits + " loaded=" + Plugin.Loaded + " updates=" + (Plugin.Updates >= 60 ? "60+" : Plugin.Updates.ToString())
                + " session=" + Context.Torch.CurrentSession?.State + " invoke=" + (ran ? "at once" : "next tick"));
            Context.Respond("managers: probe " + Probe.Attached + ", detached at " + Probe.Detached + "; chat while loading " + Plugin.ChatWhileLoading
                + "; late " + Late.Made + "; library " + Library.Beside.Name + "; heard " + (Patches.Heard > 0 ? "chat" : "nothing"));
        }

        [Command("admin", "Admins only")]
        [Permission(MyPromoteLevel.Admin)]
        public void Admin() => Context.Respond("admitted " + Context.Player?.DisplayName);
    }
}
