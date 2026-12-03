using System;
using Sandbox.ModAPI;
using SETestKitFeatures;
using VRage.Game.Components;
using VRage.Game.ModAPI;

namespace SETestKit
{
	[MySessionComponentDescriptor(MyUpdateOrder.NoUpdate)]
	public class FixtureCommands : ModCommands
	{
		protected override void Register()
		{
			Adds<IMySession>("presses", "how often a fixture's button was pressed", world => Fixture.Presses, (world, text) => Fixture.Presses = int.Parse(text));
			Adds<IMyTerminalBlock>("shout", "a block's name in capitals", block => block.CustomName.ToUpper());
			On("shout", "shout <word>", "prints it in capitals", words => words[0].ToUpper());
		}
	}
}
