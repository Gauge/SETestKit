using System;
using System.Collections.Generic;
using System.IO;
using Sandbox.Engine.Networking;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.FileSystem;
using VRage.Game;

namespace SETestKit.Testing
{
    /// <summary>A world of the real game, running inside the test.</summary>
    public sealed class GameWorld
    {
        public GameWorld()
        {
            Engine.Start();
            string path = Path.Combine(MyFileSystem.SavesPath, "Test");
            Directory.CreateDirectory(path);
            foreach (string file in Directory.GetFiles(Path.Combine(MyFileSystem.ContentPath, "CustomWorlds", "Empty World"), "*.sb*"))
                File.Copy(file, Path.Combine(path, Path.GetFileName(file)), true);
            ulong size;
            var checkpoint = MyLocalCache.LoadCheckpoint(path, out size, VRage.Library.Utils.MyGameModeEnum.Creative, MyOnlineModeEnum.OFFLINE);
            checkpoint.SessionName = "Test";
            checkpoint.Settings.AutoSaveInMinutes = 0;
            Engine.Step("load");
            MySession.Load(path, checkpoint, size, false);
        }

        /// <summary>Runs the world for so many game ticks (60 are a second of game time).</summary>
        public void Tick(int count = 1)
        {
            while (count-- > 0)
                Engine.Tick();
        }

        public MyCubeGrid Grid(params MyObjectBuilder_CubeBlock[] blocks)
        {
            var grid = new MyObjectBuilder_CubeGrid
            {
                GridSizeEnum = MyCubeSize.Large,
                PersistentFlags = VRage.ObjectBuilders.MyPersistentEntityFlags2.InScene | VRage.ObjectBuilders.MyPersistentEntityFlags2.Enabled,
                PositionAndOrientation = new VRage.MyPositionAndOrientation(VRageMath.MatrixD.CreateTranslation(50, 0, 0)),
            };
            grid.CubeBlocks.AddRange(blocks);
            return (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(grid, false);
        }
    }
}
