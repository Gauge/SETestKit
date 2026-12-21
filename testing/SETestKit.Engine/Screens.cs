using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Gui;
using Sandbox.Game.World;
using Sandbox.Graphics.GUI;
using Sandbox.ModAPI.Ingame;
using VRage;
using VRage.Game.Entity;
using VRage.Game.GUI.TextPanel;
using VRage.Plugins;
using VRage.Utils;
using VRageMath;
using VRageRender;

namespace SETestKit.Testing
{
    /// <summary>The game's menus and HUD. They work as in the game, but are never drawn.</summary>
    internal static class Screens
    {
        internal const int Width = 1920, Height = 1080;

        internal static void Start()
        {
            MyScreenManager.UpdateThread = Thread.CurrentThread;
            MySandboxGame.UpdateScreenSize(Width, Height, new VRageRender.MyViewport(0, 0, Width, Height));
            MyGuiSandbox.LoadData(false);
            MyGuiSandbox.LoadContent();
            Sandbox.ModAPI.MyAPIUtilities.Static.RegisterMessageHandler(ShownId, o => Shown(((KeyValuePair<string, Dictionary<string, int>>)o).Key, ((KeyValuePair<string, Dictionary<string, int>>)o).Value));
            Sandbox.ModAPI.MyAPIUtilities.Static.RegisterMessageHandler(DialogId, o => Dialog((Dictionary<string, string>)o));
        }

        /// <summary>What the loading screen does once a world is loaded.</summary>
        internal static void Loaded()
        {
            var play = new MyGuiScreenGamePlay();
            MyGuiSandbox.AddScreen(play);
            MyGuiSandbox.AddScreen(MyGuiSandbox.CreateScreen(MyPerGameSettings.GUI.HUDScreen));
            play.LoadingDone = true;
        }

        const long ShownId = 5354446977;
        const long DialogId = 5354446981;

        /// <summary>For the bridge: what a player would see or hear, and how many of each. The question is "kind" or "kind:entity:number".</summary>
        static void Shown(string what, Dictionary<string, int> counts)
        {
            string[] part = what.Split(':');
            MyEntity entity = null;
            if (part.Length > 1 && !MyEntities.TryGetEntityById(long.Parse(part[1]), out entity))
                return;
            IEnumerable<string> found;
            switch (part[0])
            {
                case "drawn":
                    found = MyRenderProxy.BillboardsRead.Concat(MyRenderProxy.m_render.SharedData.m_persistentBillboards).Select(b => b.Material.String);
                    break;
                case "notes":
                    found = MyHud.Notifications.m_notificationsByPriority.Values.SelectMany(n => n).Select(n => n.Notification.GetText());
                    break;
                case "chat":
                    found = MyHud.Chat.Messages.Select(m => m.Sender + ": " + m.Message);
                    break;
                case "texts":
                    found = MyScreenManager.m_screens.Where(IsDialog).SelectMany(s => Texts(s.Controls));
                    break;
                case "sounds":
                    found = Sounds.Static == null ? Enumerable.Empty<string>() : Sounds.Static.Playing(entity);
                    break;
                case "glow":
                    found = Glow.Of(entity, "");
                    break;
                case "sprites":
                    found = Sprites(entity, int.Parse(part[2]));
                    break;
                default:
                    return;
            }
            counts["*"] = 0;        // says that somebody answered
            foreach (string name in found)
            {
                int count;
                counts.TryGetValue(name, out count);
                counts[name] = count + 1;
            }
        }

        /// <summary>The texts on a window, as far as the player can see them.</summary>
        static IEnumerable<string> Texts(MyGuiControls controls)
        {
            foreach (MyGuiControlBase control in Walk(controls, new HashSet<MyGuiControlBase>()))
            {
                string text = control is MyGuiControlMultilineText lines ? lines.Text.ToString()
                    : control is MyGuiControlLabel label ? LabelText(label)
                    : control is MyGuiControlButton button ? ButtonText(button)
                    : control is MyGuiControlTextbox box ? box.Text
                    : control is MyGuiControlCombobox choice ? choice.GetSelectedValue()?.ToString()
                    : null;
                if (!string.IsNullOrWhiteSpace(text))
                    yield return text;
                if (control is MyGuiControlListbox list)
                    foreach (MyGuiControlListbox.Item item in list.Items)
                        yield return item.Text.ToString();
                if (control is MyGuiControlTable table)
                    foreach (MyGuiControlTable.Row row in table.Rows)
                        yield return string.Join(" ", row.Cells.Select(c => c.Text));
            }
        }

        /// <summary>
        /// The one meaning of "a dialog" for texts, press, set, close and clear: a window that is not the game view or the HUD and
        /// is opening or open. One still opening counts, so close and clear agree about it; one closing or closed does not (it is
        /// going away, and closing it again does nothing).
        /// </summary>
        static bool IsDialog(MyGuiScreenBase screen)
        {
            return (screen.State == MyGuiScreenState.OPENING || screen.State == MyGuiScreenState.OPENED)
                && !(screen is MyGuiScreenGamePlay) && !(screen is MyGuiScreenHudBase);
        }

        /// <summary>The dialogs, the topmost first.</summary>
        static IEnumerable<MyGuiScreenBase> OpenDialogs()
        {
            return MyScreenManager.m_screens.Where(IsDialog).Reverse();
        }

        static IEnumerable<MyGuiControlBase> Walk(MyGuiControls controls, HashSet<MyGuiControlBase> seen)
        {
            if (controls == null)
                yield break;
            foreach (MyGuiControlBase control in controls)
            {
                if (control == null || !control.Visible || !seen.Add(control))
                    continue;
                yield return control;
                foreach (MyGuiControlBase inner in Walk(control.Elements, seen))
                    yield return inner;
                if (control is IMyGuiControlsParent parent)
                    foreach (MyGuiControlBase inner in Walk(parent.Controls, seen))
                        yield return inner;
            }
        }

        static string ButtonText(MyGuiControlButton button)
        {
            string text = !string.IsNullOrEmpty(button.Text) ? button.Text
                : button.TextEnum != MyStringId.NullOrEmpty ? MyTexts.GetString(button.TextEnum) : null;
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }

        static string LabelText(MyGuiControlLabel label)
        {
            string text = label.Text ?? label.TextToDraw?.ToString();
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }

        static bool IsEditable(MyGuiControlBase control)
        {
            return control is MyGuiControlCheckbox || control is MyGuiControlCombobox || control is MyGuiControlSliderBase || control is MyGuiControlTextbox;
        }

        /// <summary>For the bridge: presses buttons, sets labeled controls, opens a plugin's config dialog, closes dialogs, or reads the clipboard.</summary>
        static void Dialog(Dictionary<string, string> ask)
        {
            if (ask == null)
                return;
            ask["*"] = "";
            string op;
            if (!ask.TryGetValue("op", out op))
                return;
            if (op == "clipboard")
            {
                ask["val"] = string.IsNullOrEmpty(Engine.Clipboard) ? "none" : Engine.Clipboard;
                return;
            }
            if (op == "ready")
            {
                bool busy = MyScreenManager.m_screensToAdd.Count > 0 || MyScreenManager.m_screensToRemove.Count > 0
                    || MyScreenManager.m_screens.Any(s => s.State == MyGuiScreenState.OPENING || s.State == MyGuiScreenState.CLOSING);
                ask["ready"] = busy ? "0" : "1";
                return;
            }
            if (op == "close")
            {
                bool all = ask.ContainsKey("all") && ask["all"] == "1";
                if (all)
                {
                    foreach (MyGuiScreenBase screen in OpenDialogs().ToList())
                        screen.CloseScreenNow();
                    return;
                }
                MyGuiScreenBase top = OpenDialogs().FirstOrDefault();
                if (top == null)
                    ask["err"] = "no open dialog";
                else
                    top.CloseScreen();
                return;
            }
            if (op == "plugin")
            {
                OpenPluginDialog(ask.ContainsKey("name") ? ask["name"] : "", ask);
                return;
            }
            if (op == "press")
            {
                PressDialogButton(ask["label"], ask);
                return;
            }
            if (op == "set")
            {
                SetDialogControl(ask["label"], ask["val"], ask);
                return;
            }
            ask["err"] = "unknown dialog operation '" + op + "'";
        }

        static void PressDialogButton(string label, Dictionary<string, string> ask)
        {
            MyGuiScreenBase top = OpenDialogs().FirstOrDefault();
            if (top == null)
            {
                ask["err"] = "no open dialog";
                return;
            }
            var found = new List<MyGuiControlButton>();
            var buttons = new List<string>();
            foreach (MyGuiControlBase control in Walk(top.Controls, new HashSet<MyGuiControlBase>()))
            {
                var button = control as MyGuiControlButton;
                string text = button == null ? null : ButtonText(button);
                if (text == null)
                    continue;
                if (string.Equals(text, label, StringComparison.OrdinalIgnoreCase))
                    found.Add(button);
                else if (!buttons.Contains(text))
                    buttons.Add(text);
            }
            if (found.Count > 1)
                ask["err"] = "more than one button '" + label + "' in the top dialog: " + string.Join("; ", found.Select(Where));
            else if (found.Count == 0)
                ask["err"] = "no button '" + label + "' in the top dialog" + (buttons.Count > 0 ? "; visible buttons: " + string.Join(", ", buttons) : "; no visible buttons");
            else if (!found[0].Enabled)
                ask["err"] = "button '" + label + "' is disabled";
            else
                found[0].RaiseButtonClicked();
        }

        static string Where(MyGuiControlBase control)
        {
            Vector2 at = control.GetPositionAbsoluteTopLeft();
            return control.GetType().Name + " at " + at.X.ToString("0.###", CultureInfo.InvariantCulture) + "," + at.Y.ToString("0.###", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// The control a label belongs to: of the controls on the label's row (its centre inside theirs), else of all of them,
        /// the nearest, whether the label comes before or after it. Two about equally near are not guessed between.
        /// </summary>
        static MyGuiControlBase ControlFor(MyGuiControlLabel tag, List<MyGuiControlBase> editable, out string problem)
        {
            problem = null;
            Vector2 top = tag.GetPositionAbsoluteTopLeft(), end = top + tag.Size;
            float middle = (top.Y + end.Y) / 2;
            var row = editable.Where(c => { Vector2 t = c.GetPositionAbsoluteTopLeft(); return middle >= t.Y && middle <= t.Y + c.Size.Y; }).ToList();
            var near = (row.Count > 0 ? row : editable).Select(c =>
            {
                Vector2 t = c.GetPositionAbsoluteTopLeft(), e = t + c.Size;
                float dx = Math.Max(0f, Math.Max(top.X, t.X) - Math.Min(end.X, e.X)), dy = Math.Max(0f, Math.Max(top.Y, t.Y) - Math.Min(end.Y, e.Y));
                return new KeyValuePair<MyGuiControlBase, float>(c, (float)Math.Sqrt(dx * dx + dy * dy));
            }).OrderBy(c => c.Value).ToList();
            if (near.Count == 0)
                problem = "the top dialog has no checkbox, combobox, slider or textbox";
            else if (near.Count > 1 && near[1].Value <= near[0].Value * 1.5f + 0.0001f)
                problem = "it is as near " + Where(near[0].Key) + " as " + Where(near[1].Key);
            return problem == null ? near[0].Key : null;
        }

        static void SetDialogControl(string label, string value, Dictionary<string, string> ask)
        {
            MyGuiScreenBase top = OpenDialogs().FirstOrDefault();
            if (top == null)
            {
                ask["err"] = "no open dialog";
                return;
            }
            var controls = Walk(top.Controls, new HashSet<MyGuiControlBase>()).ToList();
            var tags = controls.OfType<MyGuiControlLabel>().Where(l => LabelText(l) != null).ToList();
            var matches = tags.Where(l => string.Equals(LabelText(l), label, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0)
            {
                var texts = tags.Select(LabelText).Distinct().ToList();
                ask["err"] = "no control '" + label + "' in the top dialog" + (texts.Count > 0 ? "; labels: " + string.Join(", ", texts) : "") + "; a label with spaces needs quotes";
                return;
            }
            if (matches.Count > 1)
            {
                ask["err"] = "more than one label '" + label + "' in the top dialog: " + string.Join("; ", matches.Select(Where));
                return;
            }
            string problem;
            MyGuiControlBase target = ControlFor(matches[0], controls.Where(IsEditable).ToList(), out problem);
            if (target == null)
                ask["err"] = "cannot tell which control belongs to '" + label + "': " + problem;
            else if (!target.Enabled)
                ask["err"] = "control '" + label + "' is disabled";
            else
                ApplyDialogValue(label, target, value, ask);
        }

        static void ApplyDialogValue(string label, MyGuiControlBase target, string value, Dictionary<string, string> ask)
        {
            if (target is MyGuiControlCheckbox checkbox)
            {
                string low = value.Trim().ToLowerInvariant();
                if (low == "true" || low == "on" || low == "yes" || low == "1") checkbox.IsChecked = true;
                else if (low == "false" || low == "off" || low == "no" || low == "0") checkbox.IsChecked = false;
                else ask["err"] = "'" + value + "' is not true or false for '" + label + "'";
                return;
            }
            if (target is MyGuiControlCombobox combo)
            {
                var options = new List<string>();
                for (int i = 0; i < combo.Items.Count; i++)
                {
                    string itemText = combo.Items[i].Value?.ToString().Trim() ?? "";
                    options.Add(itemText);
                    if (string.Equals(itemText, value.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        combo.SelectItemByIndex(i);
                        return;
                    }
                }
                int index;
                if (int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out index) && index >= 0 && index < combo.Items.Count)
                {
                    combo.SelectItemByIndex(index);
                    return;
                }
                ask["err"] = "no option '" + value + "' for '" + label + "'; options: " + string.Join(", ", options);
                return;
            }
            if (target is MyGuiControlSliderBase slider)
            {
                float number;
                if (!float.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
                {
                    ask["err"] = "'" + value + "' is not a number for '" + label + "'";
                    return;
                }
                slider.Value = number;
                if (Math.Abs(slider.Value - number) > 0.001f * Math.Max(1f, Math.Abs(number)))
                    ask["err"] = "'" + value + "' is out of range or off the steps for '" + label + "': it reads " + slider.Value.ToString("0.###", CultureInfo.InvariantCulture) + " after the set";
                return;
            }
            if (target is MyGuiControlTextbox box)
            {
                box.Text = value;
                return;
            }
            ask["err"] = "control '" + label + "' (" + target.GetType().Name + ") cannot be set";
        }

        static void OpenPluginDialog(string wanted, Dictionary<string, string> ask)
        {
            var candidates = new List<(IPlugin Plugin, MethodInfo Open, string Display)>();
            foreach (IPlugin plugin in MyPlugins.Plugins)
            {
                MethodInfo open = plugin.GetType().GetMethod("OpenConfigDialog", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
                if (open == null)
                    continue;
                string display = PluginNameOf(plugin);
                candidates.Add((plugin, open, display));
            }
            if (candidates.Count == 0)
            {
                ask["err"] = "no loaded client plugin has OpenConfigDialog()";
                return;
            }
            if (string.IsNullOrWhiteSpace(wanted))
            {
                if (candidates.Count > 1)
                {
                    ask["err"] = "more than one plugin has OpenConfigDialog(): " + string.Join(", ", candidates.Select(c => c.Display));
                    return;
                }
                OpenConfig(candidates[0].Plugin, candidates[0].Open, candidates[0].Display, ask);
                return;
            }
            var matched = candidates.Where(c => PluginMatches(c.Plugin, c.Display, wanted)).ToList();
            if (matched.Count == 0)
            {
                ask["err"] = "no plugin '" + wanted + "' with OpenConfigDialog(); loaded: " + string.Join(", ", candidates.Select(c => c.Display));
                return;
            }
            if (matched.Count > 1)
            {
                ask["err"] = "more than one plugin matches '" + wanted + "': " + string.Join(", ", matched.Select(c => c.Display));
                return;
            }
            OpenConfig(matched[0].Plugin, matched[0].Open, matched[0].Display, ask);
        }

        /// <summary>Calls the plugin's OpenConfigDialog; what it throws is the plugin's own error, not the reflection wrapper's.</summary>
        static void OpenConfig(IPlugin plugin, MethodInfo open, string display, Dictionary<string, string> ask)
        {
            try
            {
                open.Invoke(plugin, null);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                ask["err"] = "plugin '" + display + "' threw in OpenConfigDialog(): " + e.InnerException.GetType().Name + ": " + e.InnerException.Message;
            }
        }

        static string PluginNameOf(IPlugin plugin)
        {
            Type type = plugin.GetType();
            FieldInfo name = type.GetField("Name", BindingFlags.Static | BindingFlags.Public | BindingFlags.FlattenHierarchy);
            string constant = name != null && name.FieldType == typeof(string) ? name.GetValue(null) as string : null;
            return !string.IsNullOrWhiteSpace(constant) ? constant : type.Assembly.GetName().Name;
        }

        static bool PluginMatches(IPlugin plugin, string display, string wanted)
        {
            Type type = plugin.GetType();
            string asm = type.Assembly.GetName().Name;
            return string.Equals(display, wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(asm, wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(type.Name, wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(type.FullName, wanted, StringComparison.OrdinalIgnoreCase)
                || display.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0
                || asm.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>What was last drawn on an LCD: texts as they are, pictures as name, size and colour.</summary>
        static IEnumerable<string> Sprites(MyEntity block, int index)
        {
            var surface = (block as IMyTextSurfaceProvider)?.GetSurface(index);
            MyTextPanelComponent panel = surface as MyTextPanelComponent ?? (surface as MyTextPanel)?.PanelComponent;
            if (panel == null)
                yield break;
            foreach (MySprite sprite in panel.m_lastRenderLayers)
                if (sprite.Type == SpriteType.TEXT)
                    yield return sprite.Data;
                else if (sprite.Type == SpriteType.TEXTURE)
                    yield return sprite.Data + (sprite.Size == null ? "" : " " + Math.Round(sprite.Size.Value.X) + "x" + Math.Round(sprite.Size.Value.Y))
                        + (sprite.Color == null ? "" : " " + Glow.Name(sprite.Color.Value));
        }

        /// <summary>The colours that blocks and mods gave to the parts of models that glow.</summary>
        [HarmonyPatch(typeof(MyRenderProxy), "UpdateColorEmissivity")]
        static class Glow
        {
            static readonly Dictionary<uint, Dictionary<string, string>> Parts = new Dictionary<uint, Dictionary<string, string>>();

            static void Prefix(uint id, string materialName, Color diffuseColor, float emissivity)
            {
                if (id == uint.MaxValue || string.IsNullOrEmpty(materialName))
                    return;
                lock (Parts)
                {
                    Dictionary<string, string> parts;
                    if (!Parts.TryGetValue(id, out parts))
                        Parts[id] = parts = new Dictionary<string, string>();
                    parts[materialName] = Name(diffuseColor) + (emissivity == 1 ? "" : "*" + emissivity.ToString("0.##", CultureInfo.InvariantCulture));
                }
            }

            internal static string Name(Color color) { return color.R + "," + color.G + "," + color.B; }

            internal static IEnumerable<string> Of(MyEntity entity, string path)
            {
                var found = new List<string>();
                lock (Parts)
                    foreach (uint id in entity.Render?.RenderObjectIDs ?? new uint[0])
                    {
                        Dictionary<string, string> parts;
                        if (Parts.TryGetValue(id, out parts))
                            found.AddRange(parts.Select(p => path + p.Key + "=" + p.Value));
                    }
                if (entity.Subparts != null)
                    foreach (KeyValuePair<string, MyEntitySubpart> subpart in entity.Subparts)
                        found.AddRange(Of(subpart.Value, path + subpart.Key + "/"));
                return found;
            }

            [HarmonyPatch(typeof(MyRenderProxy), "RemoveRenderObject")]
            static class Gone
            {
                static void Prefix(uint id)
                {
                    lock (Parts)
                        Parts.Remove(id);
                }
            }
        }

        /// <summary>What the gameplay screen does for each picture: moves the camera, and lets entities and mods draw.</summary>
        internal static void Draw()
        {
            if (MySector.MainCamera == null)
                return;
            MySession.Static.CameraController.ControlCamera(MySector.MainCamera);
            MySector.MainCamera.Update(1 / 60f);
            MySector.MainCamera.UploadViewMatrixToRender();
            MySession.Static.DrawAsync();
            MySession.Static.DrawSync();
            MySharedData frame = MyRenderProxy.m_render.SharedData;
            frame.AfterUpdate(null, false);
            frame.BeforeRender(null);
            frame.GetDrawRenderFrame();
        }
    }
}
