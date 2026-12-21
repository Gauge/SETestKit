using System.Globalization;
using System.Text;
using HarmonyLib;
using Sandbox.Engine.Utils;
using Sandbox.Game.Entities.Cube;
using Sandbox.Graphics.GUI;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Components;
using VRage.Plugins;
using VRage.Utils;
using VRageMath;

namespace SETestKit.FeaturePlugin
{
    /// <summary>
    /// A client plugin as Pulsar would load one, for tests/plugins: it answers a mod message, as Multigrid Projector
    /// answers mods that ask for its API, with what the engine did to it, renames a block called "plugin probe" with a
    /// Harmony patch, counts MyThirdPersonSpectator.Update ticks, and opens a config dialog via OpenConfigDialog() (which
    /// throws after the message "failopen", or opens a window on top of the dialog after "cover").
    /// </summary>
    public class Plugin : IPlugin
    {
        public const string Name = "FeaturePlugin";
        internal static int Inits, Updates, UpdatesAsked, SpectatorUpdates, SpectatorAsked, Applied;
        internal static bool FailOpen, Cover, TrailA, TrailB;
        internal static int Twins;
        internal static bool FeatureEnabled = true;
        internal static string FeatureMode = "Alpha", FeatureNote = "draft";
        internal static float FeatureGain = 1f;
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

        public void OpenConfigDialog()
        {
            if (FailOpen)
            {
                FailOpen = false;
                throw new System.InvalidOperationException("config dialog failed on purpose");
            }
            if (Cover)
            {
                Cover = false;
                MyGuiSandbox.AddScreen(new CoverScreen());
                return;
            }
            MyGuiSandbox.AddScreen(new ConfigScreen());
        }

        static void Named(ref string text)
        {
            if (text == "plugin probe")
                text = "plugin probe, patched";
        }

        static void SpectatorUpdated() => SpectatorUpdates++;

        // The next OpenConfigDialog() (after "cover") opens this instead: a window on top of the config dialog, with a button of its own.
        sealed class CoverScreen : MyGuiScreenBase
        {
            public CoverScreen() : base(new Vector2(0.5f, 0.5f), MyGuiConstants.SCREEN_BACKGROUND_COLOR, new Vector2(0.3f, 0.2f))
            {
                m_closeOnEsc = true;
                RecreateControls(true);
            }

            public override string GetFriendlyName() => "FeaturePluginCover";

            public override void RecreateControls(bool constructor)
            {
                base.RecreateControls(constructor);
                Controls.Add(new MyGuiControlLabel(new Vector2(0f, -0.04f), text: "Cover window"));
                Controls.Add(new MyGuiControlButton(new Vector2(0f, 0.04f), text: new StringBuilder("Dismiss"), onButtonClick: _ => CloseScreen()));
            }
        }

        sealed class ConfigScreen : MyGuiScreenBase
        {
            public ConfigScreen() : base(new Vector2(0.5f, 0.5f), MyGuiConstants.SCREEN_BACKGROUND_COLOR, new Vector2(0.4f, 0.5f))
            {
                m_closeOnEsc = true;
                RecreateControls(true);
            }

            public override string GetFriendlyName() => "FeaturePluginConfig";

            public override void RecreateControls(bool constructor)
            {
                base.RecreateControls(constructor);
                var parent = new MyGuiControlParent { Size = new Vector2(0.38f, 0.44f) };
                var scroll = new MyGuiControlScrollablePanel(parent) { Size = new Vector2(0.38f, 0.44f) };
                // Rows 0.08 apart: label before its control (enabled, mode, gain), after it (trail A, B), and two labels and buttons called "Twin".
                parent.Controls.Add(new MyGuiControlLabel(new Vector2(-0.18f, 0f), text: "Feature enabled"));
                parent.Controls.Add(new MyGuiControlCheckbox(new Vector2(0.1f, 0f), isChecked: FeatureEnabled) { IsCheckedChanged = cb => FeatureEnabled = cb.IsChecked });
                parent.Controls.Add(new MyGuiControlLabel(new Vector2(-0.18f, 0.08f), text: "Feature mode"));
                var combo = new MyGuiControlCombobox(new Vector2(0.1f, 0.08f));
                combo.AddItem(0, "Alpha");
                combo.AddItem(1, "Beta");
                combo.SelectItemByIndex(FeatureMode == "Beta" ? 1 : 0);
                combo.ItemSelected += () => FeatureMode = combo.GetSelectedValue().ToString();
                parent.Controls.Add(combo);
                parent.Controls.Add(new MyGuiControlLabel(new Vector2(-0.18f, 0.16f), text: "Feature gain"));
                var slider = new MyGuiControlSlider(new Vector2(0.1f, 0.16f), minValue: 0f, maxValue: 10f, defaultValue: FeatureGain);
                slider.ValueChanged += s => FeatureGain = s.Value;
                parent.Controls.Add(slider);
                parent.Controls.Add(new MyGuiControlCheckbox(new Vector2(-0.17f, 0.24f)) { IsCheckedChanged = cb => TrailA = cb.IsChecked });
                parent.Controls.Add(new MyGuiControlLabel(new Vector2(-0.14f, 0.24f), text: "Trail A"));
                parent.Controls.Add(new MyGuiControlCheckbox(new Vector2(-0.17f, 0.32f)) { IsCheckedChanged = cb => TrailB = cb.IsChecked });
                parent.Controls.Add(new MyGuiControlLabel(new Vector2(-0.14f, 0.32f), text: "Trail B"));
                parent.Controls.Add(new MyGuiControlLabel(new Vector2(-0.18f, 0.4f), text: "Twin"));
                parent.Controls.Add(new MyGuiControlCheckbox(new Vector2(0.1f, 0.4f)));
                parent.Controls.Add(new MyGuiControlLabel(new Vector2(-0.18f, 0.48f), text: "Twin"));
                parent.Controls.Add(new MyGuiControlCheckbox(new Vector2(0.1f, 0.48f)));
                var apply = new MyGuiControlButton(new Vector2(0f, 0.56f), text: new StringBuilder("Apply feature"), onButtonClick: _ =>
                {
                    Applied++;
                    MyClipboardHelper.SetClipboard("applied=" + Applied + " mode=" + FeatureMode + " gain=" + FeatureGain.ToString("0.#", CultureInfo.InvariantCulture));
                });
                parent.Controls.Add(apply);
                var locked = new MyGuiControlButton(new Vector2(0f, 0.64f), text: new StringBuilder("Locked action"), onButtonClick: _ => Applied += 100) { Enabled = false };
                parent.Controls.Add(locked);
                parent.Controls.Add(new MyGuiControlButton(new Vector2(-0.1f, 0.72f), text: new StringBuilder("Twin"), onButtonClick: _ => Twins++));
                parent.Controls.Add(new MyGuiControlButton(new Vector2(0.1f, 0.72f), text: new StringBuilder("Twin"), onButtonClick: _ => Twins++));
                parent.Controls.Add(new MyGuiControlLabel(new Vector2(-0.18f, 0.8f), text: "Feature note"));
                var note = new MyGuiControlTextbox(new Vector2(0.1f, 0.8f), defaultText: FeatureNote);
                note.TextChanged += box => FeatureNote = box.Text;
                parent.Controls.Add(note);
                Controls.Add(scroll);
            }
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
            if (message as string == "failopen" || message as string == "cover")
            {
                Plugin.FailOpen = (string)message == "failopen";
                Plugin.Cover = !Plugin.FailOpen;
                return;
            }
            int updates = Plugin.Updates - Plugin.UpdatesAsked;     // since it was last asked: a second of the game is 60
            Plugin.UpdatesAsked = Plugin.Updates;
            int spectator = Plugin.SpectatorUpdates - Plugin.SpectatorAsked;
            Plugin.SpectatorAsked = Plugin.SpectatorUpdates;
            string reply = "init=" + Plugin.Inits + " game=" + Plugin.Game + " updates=" + (updates >= 60 ? "60+" : updates.ToString())
                + " spectator=" + (spectator >= 10 ? "10+" : spectator.ToString())
                + " applied=" + Plugin.Applied + " enabled=" + Plugin.FeatureEnabled.ToString().ToLowerInvariant()
                + " mode=" + Plugin.FeatureMode + " gain=" + Plugin.FeatureGain.ToString("0.#", CultureInfo.InvariantCulture)
                + " trail=" + (Plugin.TrailA ? "1" : "0") + (Plugin.TrailB ? "1" : "0") + " twin=" + Plugin.Twins + " note=[" + Plugin.FeatureNote + "]";
            MyAPIGateway.Utilities.SendModMessage(Answer, reply);
        }
    }
}
