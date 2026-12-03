using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
using VRage.Game.Entity;
using VRage.Game.GUI.TextPanel;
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
                    found = MyScreenManager.m_screens.Where(s => s.State == MyGuiScreenState.OPENED && !(s is MyGuiScreenGamePlay) && !(s is MyGuiScreenHudBase)).SelectMany(s => Texts(s.Controls));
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
            foreach (MyGuiControlBase control in controls.Where(c => c.Visible))
            {
                string text = control is MyGuiControlMultilineText lines ? lines.Text.ToString()
                    : control is MyGuiControlLabel label ? label.Text ?? label.TextToDraw?.ToString()
                    : control is MyGuiControlButton button ? button.Text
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
                foreach (string inner in Texts(control.Elements))
                    yield return inner;
                if (control is IMyGuiControlsParent parent)
                    foreach (string inner in Texts(parent.Controls))
                        yield return inner;
            }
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
