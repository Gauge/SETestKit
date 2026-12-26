using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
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
    /// heard on the chat method Torch hears commands on. Another prefix renames a block called "torch probe". !setk fields
    /// answers what its patches read and wrote through Torch's __field_ parameters.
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
            context.GetPattern(named).Suffixes.Add(typeof(Fields).GetMethod(nameof(Fields.Game), BindingFlags.Static | BindingFlags.NonPublic));
            var read = context.GetPattern(typeof(Fielded).GetMethod(nameof(Fielded.Read)));
            read.Prefixes.Add(typeof(Fields).GetMethod(nameof(Fields.Before), BindingFlags.Static | BindingFlags.NonPublic));
            read.Suffixes.Add(typeof(Fields).GetMethod(nameof(Fields.After), BindingFlags.Static | BindingFlags.NonPublic));
            context.GetPattern(typeof(Fielded).GetMethod(nameof(Fielded.Shared))).Suffixes.Add(typeof(Fields).GetMethod(nameof(Fields.Static), BindingFlags.Static | BindingFlags.NonPublic));
        }

        static void Named(ref string text)
        {
            if (text == "torch probe")
                text = "torch probe, patched";
        }

        static void Chatted() => Heard++;
    }

    public class FieldedBase
    {
        protected int inherited = 3;
        protected static int common = 5;    // static in a base type: Torch does not find it either
        int hidden = 4;     // private in a base type: Torch does not find it

        public int Hidden => hidden;
    }

    /// <summary>What the __field_ patches are on.</summary>
    public class Fielded : FieldedBase
    {
        int own = 1;
        internal static int shared = 2;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public string Read() => own + "," + shared + "," + inherited;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int Shared() => shared;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int Of(Fielded fielded) => fielded.own;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int Same(int number) => number;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public int Own() => own;

        public string Now => own + "," + shared + "," + inherited;
    }

    /// <summary>Torch's __field_ parameters: a field of the patched method's type, by value or by ref, private, static or inherited.</summary>
    static class Fields
    {
        internal static string Read, GameRead = "nothing";

        internal static void Before(int __field_own, ref int __field_shared, ref int __field_inherited)
        {
            Read = __field_own + "," + __field_shared + "," + __field_inherited;
            __field_own = 9;     // a copy: the field stays
            __field_shared = 20;
            __field_inherited = 30;
        }

        internal static void After(ref string __result, ref int __field_own, int __field_shared)
        {
            __result += " then " + __field_shared;
            __field_own = 10;
        }

        // A private field of a game type.
        internal static void Game(MyTerminalBlock __instance, StringBuilder __field_m_customName) =>
            GameRead = ReferenceEquals(__field_m_customName, __instance.CustomName) ? __field_m_customName.ToString() : "another";

        internal static void Static(ref int __result, int __field_shared) => __result += __field_shared * 100;

        internal static void Own(ref int __result, int __field_own) => __result += __field_own * 100;

        // Never given to PatchManager.
        internal static void Harmonys(ref int __result, int __field_own) => __result += __field_own * 100;

        internal static void Missing(int __field_nope) { }

        internal static void Private(int __field_hidden) { }

        internal static void Common(int __field_common) { }

        internal static void Instance(int __field_own) { }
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

        [Command("fields", "What patches with __field_ parameters read and wrote, and what a commit refuses")]
        [Permission(MyPromoteLevel.None)]
        public void FieldParameters()
        {
            Fielded.shared = 2;
            var fielded = new Fielded();
            string shared = "static method " + Fielded.Shared();
            Context.Respond("fields: game " + Fields.GameRead + "; method " + fielded.Read() + "; prefix read " + Fields.Read + "; now " + fielded.Now + "; " + shared);

            // A library the plugin loads itself is loaded apart from the plugin and what it references.
            MethodInfo library = Assembly.LoadFrom(typeof(Library.Beside).Assembly.Location).GetType(typeof(Library.Beside).FullName).GetMethod(nameof(Library.Beside.Suffix));
            Context.Respond("first argument " + Patched(nameof(Fielded.Of), Patch(nameof(Fields.Own)), () => Fielded.Of(new Fielded()))
                + "; loaded library " + Patched(nameof(Fielded.Own), library, () => new Fielded().Own()) + "; Harmony " + Harmonys());

            Func<object> read = () => new Fielded().Read();
            Context.Respond("refused: " + Patched(nameof(Fielded.Read), Patch(nameof(Fields.Missing)), read));
            Context.Respond("refused: " + Patched(nameof(Fielded.Read), Patch(nameof(Fields.Private)), read));
            Context.Respond("refused: " + Patched(nameof(Fielded.Read), Patch(nameof(Fields.Common)), read));
            Context.Respond("refused: " + Patched(nameof(Fielded.Shared), Patch(nameof(Fields.Instance)), read));
            Context.Respond("refused: " + Patched(nameof(Fielded.Same), Patch(nameof(Fields.Instance)), read));
        }

        static MethodInfo Patch(string name) => typeof(Fields).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);

        /// <summary>What read answers while the suffix is on the method, after why the commit failed if it did.</summary>
        string Patched(string method, MethodInfo suffix, Func<object> read)
        {
            var manager = Context.Torch.Managers.GetManager<PatchManager>();
            PatchContext context = manager.AcquireContext();
            context.GetPattern(typeof(Fielded).GetMethod(method)).Suffixes.Add(suffix);
            try
            {
                manager.Commit();
                return "" + read();
            }
            catch (Exception e) { return e.Message + ", then " + read(); }
            finally
            {
                manager.FreeContext(context);
                manager.Commit();
            }
        }

        /// <summary>What a patch with a __field_ parameter does when the plugin gives it to Harmony, not to PatchManager.</summary>
        static string Harmonys()
        {
            var harmony = new Harmony("SETestKit.TorchPlugin");
            try
            {
                harmony.Patch(typeof(Fielded).GetMethod(nameof(Fielded.Own)), postfix: new HarmonyMethod(Patch(nameof(Fields.Harmonys))));
                return "" + new Fielded().Own();
            }
            catch (Exception e) { return e.Message; }
            finally { harmony.UnpatchAll(harmony.Id); }
        }

        [Command("admin", "Admins only")]
        [Permission(MyPromoteLevel.Admin)]
        public void Admin() => Context.Respond("admitted " + Context.Player?.DisplayName);
    }
}
