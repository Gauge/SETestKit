using System.Threading;
using Sandbox;
using Sandbox.Game;
using Sandbox.Game.Gui;
using Sandbox.Game.World;
using Sandbox.Graphics.GUI;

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
        }

        /// <summary>What the loading screen does once a world is loaded.</summary>
        internal static void Loaded()
        {
            var play = new MyGuiScreenGamePlay();
            MyGuiSandbox.AddScreen(play);
            MyGuiSandbox.AddScreen(MyGuiSandbox.CreateScreen(MyPerGameSettings.GUI.HUDScreen));
            play.LoadingDone = true;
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
        }
    }
}
