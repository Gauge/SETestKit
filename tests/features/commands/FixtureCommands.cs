using System;
using Sandbox.ModAPI;
using SETestKitFeatures;
using VRage.Game.Components;
using VRage.Game.ModAPI;

namespace SETestKit
{
	[MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
	public class FixtureCommands : ModCommands
	{
		int ticks;

		public override void UpdateAfterSimulation() { ticks++; }

		protected override void Register()
		{
			Adds<IMySession>("ticks", "how often the fixture's own test code has run", world => ticks);
			Adds<IMySession>("presses", "how often a fixture's button was pressed", world => Fixture.Presses, (world, text) => Fixture.Presses = int.Parse(text));
			Adds<IMyTerminalBlock>("shout", "a block's name in capitals", block => block.CustomName.ToUpper());
			On("notify", "notify <text>", "a notification, as a mod shows it", words => { MyAPIGateway.Utilities.ShowNotification(string.Join(" ", words), 2000); return null; });
			On("shout", "shout <word>", "prints it in capitals", words => words[0].ToUpper());
		}
	}
}
