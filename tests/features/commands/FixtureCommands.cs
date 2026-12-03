using System;
using Sandbox.ModAPI;
using SETestKitFeatures;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.Utils;

namespace SETestKit
{
	[MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
	public class FixtureCommands : ModCommands
	{
		int ticks;
		string memory = "none";

		public override void LoadData()
		{
			base.LoadData();
			MyAPIGateway.Utilities.MessageEntered += Heard;
			if (MyAPIGateway.Utilities.FileExistsInWorldStorage("memory.txt", typeof(FixtureCommands)))
				using (var file = MyAPIGateway.Utilities.ReadFileInWorldStorage("memory.txt", typeof(FixtureCommands)))
					memory = file.ReadToEnd();
		}

		protected override void UnloadData()
		{
			MyAPIGateway.Utilities.MessageEntered -= Heard;
			base.UnloadData();
		}

		/// <summary>A chat command, which a mod keeps from the other players.</summary>
		void Heard(string text, ref bool sendToOthers) { sendToOthers &= !text.StartsWith("/fixture"); }

		public override void UpdateAfterSimulation() { ticks++; }

		protected override void Register()
		{
			Adds<IMySession>("ticks", "how often the fixture's own test code has run", world => ticks);
			Adds<IMySession>("presses", "how often a fixture's button was pressed", world => Fixture.Presses, (world, text) => Fixture.Presses = int.Parse(text));
			Adds<IMyTerminalBlock>("shout", "a block's name in capitals", block => block.CustomName.ToUpper());
			On("remember", "remember <text>", "the mod writes a file in the world", words =>
			{
				using (var file = MyAPIGateway.Utilities.WriteFileInWorldStorage("memory.txt", typeof(FixtureCommands)))
					file.Write(string.Join(" ", words));
				return null;
			});
			Adds<IMySession>("memory", "what the mod read from its file when the world loaded", world => memory);
			On("complain", "complain <text>", "the mod logs an exception it caught", words =>
			{
				try { throw new InvalidOperationException(string.Join(" ", words)); }
				catch (Exception e) { MyLog.Default.WriteLineAndConsole(e.ToString()); }
				return null;
			});
			On("notify", "notify <text>", "a notification, as a mod shows it", words => { MyAPIGateway.Utilities.ShowNotification(string.Join(" ", words), 2000); return null; });
			On("shout", "shout <word>", "prints it in capitals", words => words[0].ToUpper());
		}
	}
}
