using System;
using System.Collections.Generic;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Interfaces.Terminal;
using VRage.Game.Components;
using VRage.Utils;

namespace SETestKitFeatures
{
	/// <summary>What the plain game has no example of. Blocks named "fixture" get terminal controls as their terminal opens.</summary>
	[MySessionComponentDescriptor(MyUpdateOrder.NoUpdate)]
	public class Fixture : MySessionComponentBase
	{
		internal static int Presses;
		static readonly Dictionary<long, float> Levels = new Dictionary<long, float>();
		IMyTerminalControlSlider level;
		IMyTerminalControlButton press;
		IMyTerminalAction act;

		public override void LoadData()
		{
			Presses = 0;
			Levels.Clear();
			MyAPIGateway.TerminalControls.CustomControlGetter += AddControls;
			MyAPIGateway.TerminalControls.CustomActionGetter += AddActions;
		}

		protected override void UnloadData()
		{
			MyAPIGateway.TerminalControls.CustomControlGetter -= AddControls;
			MyAPIGateway.TerminalControls.CustomActionGetter -= AddActions;
		}

		void AddControls(IMyTerminalBlock block, List<IMyTerminalControl> controls)
		{
			if (block.CustomName != "fixture")
				return;
			if (level == null)
			{
				level = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlSlider, IMyTerminalBlock>("Fixture_Level");
				level.Title = MyStringId.GetOrCompute("Level");
				level.SetLimits(0, 10);
				level.Getter = b => { float value; Levels.TryGetValue(b.EntityId, out value); return value; };
				level.Setter = (b, value) => Levels[b.EntityId] = value;
				press = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlButton, IMyTerminalBlock>("Fixture_Press");
				press.Title = MyStringId.GetOrCompute("Press");
				press.Action = b => Presses++;
			}
			controls.Add(level);
			controls.Add(press);
		}

		void AddActions(IMyTerminalBlock block, List<IMyTerminalAction> actions)
		{
			if (block.CustomName != "fixture")
				return;
			if (act == null)
			{
				act = MyAPIGateway.TerminalControls.CreateAction<IMyTerminalBlock>("Fixture_Act");
				act.Name = new System.Text.StringBuilder("Act");
				act.Action = b => Presses += 10;
			}
			actions.Add(act);
		}
	}
}
