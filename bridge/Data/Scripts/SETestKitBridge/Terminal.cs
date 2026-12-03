using System;
using System.Collections.Generic;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Interfaces.Terminal;
using VRage;
using VRage.ModAPI;

namespace SETestKitBridge
{
	/// <summary>
	/// A block's terminal controls, buttons, comboboxes and actions, the mod's own included. The game only lists
	/// controls for an interface named in code, so each kind of block (and its base interfaces) is asked by type.
	/// (Listboxes cannot be driven: the game lets scripts write their callbacks but not read them.)
	/// </summary>
	static class Terminal
	{
		public class Control
		{
			public string Id;
			public Action<IMyTerminalBlock> Button;
			public Func<IMyTerminalBlock, bool> Enabled, Visible;
		}

		class Kind
		{
			public Func<IMyTerminalBlock, bool> Is;
			public Func<List<IMyTerminalControl>> Controls;
			public Func<List<IMyTerminalAction>> Actions;
		}

		static Kind For<T>() where T : class
		{
			return new Kind
			{
				Is = block => block is T,
				Controls = () =>
				{
					List<IMyTerminalControl> controls;
					MyAPIGateway.TerminalControls.GetControls<T>(out controls);
					return controls;
				},
				Actions = () =>
				{
					List<IMyTerminalAction> actions;
					MyAPIGateway.TerminalControls.GetActions<T>(out actions);
					return actions;
				}
			};
		}

		static readonly Kind[] Kinds =
		{
			For<Sandbox.ModAPI.IMyTerminalBlock>(),
			For<Sandbox.ModAPI.IMyFunctionalBlock>(),
			For<Sandbox.ModAPI.IMyShipController>(),
			For<Sandbox.ModAPI.IMyPowerProducer>(),
			For<Sandbox.ModAPI.IMyProductionBlock>(),
			For<Sandbox.ModAPI.IMyLightingBlock>(),
			For<Sandbox.ModAPI.IMyLargeTurretBase>(),
			For<Sandbox.ModAPI.IMyUserControllableGun>(),
			For<Sandbox.ModAPI.IMyShipToolBase>(),
			For<Sandbox.ModAPI.IMyMechanicalConnectionBlock>(),
			For<Sandbox.ModAPI.IMyMotorBase>(),
			For<Sandbox.ModAPI.IMyAirtightDoorBase>(),
			For<Sandbox.ModAPI.IMyAdvancedDoor>(),
			For<Sandbox.ModAPI.IMyAirtightHangarDoor>(),
			For<Sandbox.ModAPI.IMyAirtightSlideDoor>(),
			For<Sandbox.ModAPI.IMyAssembler>(),
			For<Sandbox.ModAPI.IMyBasicMissionBlock>(),
			For<Sandbox.ModAPI.IMyBatteryBlock>(),
			For<Sandbox.ModAPI.IMyBeacon>(),
			For<Sandbox.ModAPI.IMyCameraBlock>(),
			For<Sandbox.ModAPI.IMyCargoContainer>(),
			For<Sandbox.ModAPI.IMyCockpit>(),
			For<Sandbox.ModAPI.IMyCollector>(),
			For<Sandbox.ModAPI.IMyConveyorSorter>(),
			For<Sandbox.ModAPI.IMyCryoChamber>(),
			For<Sandbox.ModAPI.IMyDecoy>(),
			For<Sandbox.ModAPI.IMyDefensiveCombatBlock>(),
			For<Sandbox.ModAPI.IMyDoor>(),
			For<Sandbox.ModAPI.IMyEmotionControllerBlock>(),
			For<Sandbox.ModAPI.IMyEventControllerBlock>(),
			For<Sandbox.ModAPI.IMyExhaustBlock>(),
			For<Sandbox.ModAPI.IMyExtendedPistonBase>(),
			For<Sandbox.ModAPI.IMyFlightMovementBlock>(),
			For<Sandbox.ModAPI.IMyGyro>(),
			For<Sandbox.ModAPI.IMyJumpDrive>(),
			For<Sandbox.ModAPI.IMyLaserAntenna>(),
			For<Sandbox.ModAPI.IMyMotorAdvancedStator>(),
			For<Sandbox.ModAPI.IMyMotorStator>(),
			For<Sandbox.ModAPI.IMyMotorSuspension>(),
			For<Sandbox.ModAPI.IMyOffensiveCombatBlock>(),
			For<Sandbox.ModAPI.IMyOreDetector>(),
			For<Sandbox.ModAPI.IMyGasGenerator>(),
			For<Sandbox.ModAPI.IMyGasTank>(),
			For<Sandbox.ModAPI.IMyPathRecorderBlock>(),
			For<Sandbox.ModAPI.IMyPistonBase>(),
			For<Sandbox.ModAPI.IMyProgrammableBlock>(),
			For<Sandbox.ModAPI.IMyProjector>(),
			For<Sandbox.ModAPI.IMyRadioAntenna>(),
			For<Sandbox.ModAPI.IMyReactor>(),
			For<Sandbox.ModAPI.IMyRefinery>(),
			For<Sandbox.ModAPI.IMyReflectorLight>(),
			For<Sandbox.ModAPI.IMyRemoteControl>(),
			For<Sandbox.ModAPI.IMySearchlight>(),
			For<Sandbox.ModAPI.IMySensorBlock>(),
			For<Sandbox.ModAPI.IMyShipConnector>(),
			For<Sandbox.ModAPI.IMyShipDrill>(),
			For<Sandbox.ModAPI.IMyShipGrinder>(),
			For<Sandbox.ModAPI.IMyShipWelder>(),
			For<Sandbox.ModAPI.IMySmallGatlingGun>(),
			For<Sandbox.ModAPI.IMySmallMissileLauncher>(),
			For<Sandbox.ModAPI.IMySmallMissileLauncherReload>(),
			For<Sandbox.ModAPI.IMyStoreBlock>(),
			For<Sandbox.ModAPI.IMyTargetDummyBlock>(),
			For<Sandbox.ModAPI.IMyTextPanel>(),
			For<Sandbox.ModAPI.IMyThrust>(),
			For<Sandbox.ModAPI.IMyUpgradeModule>(),
			For<Sandbox.ModAPI.IMyVendingMachine>(),
			For<Sandbox.ModAPI.IMyWarhead>(),
			For<Sandbox.ModAPI.IMyWindTurbine>(),
			For<SpaceEngineers.Game.ModAPI.IMyAirVent>(),
			For<SpaceEngineers.Game.ModAPI.IMyArtificialMassBlock>(),
			For<SpaceEngineers.Game.ModAPI.IMyBroadcastController>(),
			For<SpaceEngineers.Game.ModAPI.IMyButtonPanel>(),
			For<SpaceEngineers.Game.ModAPI.IMyControlPanel>(),
			For<SpaceEngineers.Game.ModAPI.IMyGravityGeneratorBase>(),
			For<SpaceEngineers.Game.ModAPI.IMyGravityGenerator>(),
			For<SpaceEngineers.Game.ModAPI.IMyGravityGeneratorSphere>(),
			For<SpaceEngineers.Game.ModAPI.IMyHeatVent>(),
			For<SpaceEngineers.Game.ModAPI.IMyInteriorLight>(),
			For<SpaceEngineers.Game.ModAPI.IMyLandingGear>(),
			For<SpaceEngineers.Game.ModAPI.IMyLargeConveyorTurretBase>(),
			For<SpaceEngineers.Game.ModAPI.IMyLargeGatlingTurret>(),
			For<SpaceEngineers.Game.ModAPI.IMyLargeInteriorTurret>(),
			For<SpaceEngineers.Game.ModAPI.IMyLargeMissileTurret>(),
			For<SpaceEngineers.Game.ModAPI.IMyMedicalRoom>(),
			For<SpaceEngineers.Game.ModAPI.IMyOxygenFarm>(),
			For<SpaceEngineers.Game.ModAPI.IMyParachute>(),
			For<SpaceEngineers.Game.ModAPI.IMySafeZoneBlock>(),
			For<SpaceEngineers.Game.ModAPI.IMyShipMergeBlock>(),
			For<SpaceEngineers.Game.ModAPI.IMySolarPanel>(),
			For<SpaceEngineers.Game.ModAPI.IMySoundBlock>(),
			For<SpaceEngineers.Game.ModAPI.IMySpaceBall>(),
			For<SpaceEngineers.Game.ModAPI.IMyTimerBlock>(),
			For<SpaceEngineers.Game.ModAPI.IMyTransponder>(),
			For<SpaceEngineers.Game.ModAPI.IMyTurretControlBlock>(),
			For<SpaceEngineers.Game.ModAPI.IMyVirtualMass>(),
		};

		/// <summary>What a block's terminal showed when it was last open: the only time mods add controls to it.</summary>
		public static readonly Dictionary<long, List<IMyTerminalControl>> Shown = new Dictionary<long, List<IMyTerminalControl>>();
		public static readonly Dictionary<long, List<IMyTerminalAction>> ShownActions = new Dictionary<long, List<IMyTerminalAction>>();
		static readonly Dictionary<long, int> RegisteredThen = new Dictionary<long, int>();

		public static void Saw(IMyTerminalBlock block, List<IMyTerminalControl> controls)
		{
			Shown[block.EntityId] = controls;
			RegisteredThen[block.EntityId] = Registered(block).Count;
		}

		/// <summary>Whether what the terminal showed is all there is: not once a mod has registered more controls.</summary>
		public static bool Known(IMyTerminalBlock block)
		{
			return Shown.ContainsKey(block.EntityId) && RegisteredThen[block.EntityId] == Registered(block).Count;
		}

		/// <summary>The terminal has never been open and may have more than is known: the queue opens it and runs the command again.</summary>
		public class NeverOpened : Exception
		{
			public readonly IMyTerminalBlock Block;
			public NeverOpened(IMyTerminalBlock block, string message) : base(message) { Block = block; }
		}

		/// <summary>The exception for something a block does not have, as far as is known.</summary>
		public static Exception Unknown(IMyTerminalBlock block, string message)
		{
			return block == null || Known(block) ? (Exception)new Mistake(message) : new NeverOpened(block, message);
		}

		public static List<IMyTerminalControl> All(IMyTerminalBlock block)
		{
			return Known(block) ? Shown[block.EntityId] : Registered(block);
		}

		static List<IMyTerminalControl> Registered(IMyTerminalBlock block)
		{
			var found = new List<IMyTerminalControl>();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (Kind kind in Kinds)
			{
				if (!kind.Is(block))
					continue;
				foreach (IMyTerminalControl control in kind.Controls() ?? new List<IMyTerminalControl>())
					if (!string.IsNullOrEmpty(control.Id) && seen.Add(control.Id))
						found.Add(control);
			}
			return found;
		}

		public static List<IMyTerminalAction> ActionsOf(IMyTerminalBlock block)
		{
			var found = new List<IMyTerminalAction>();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (Kind kind in Kinds)
			{
				if (!kind.Is(block))
					continue;
				foreach (IMyTerminalAction action in kind.Actions() ?? new List<IMyTerminalAction>())
					if (!string.IsNullOrEmpty(action.Id) && seen.Add(action.Id))
						found.Add(action);
			}
			List<IMyTerminalAction> shown;
			if (ShownActions.TryGetValue(block.EntityId, out shown))
				found.AddRange(shown.FindAll(a => !string.IsNullOrEmpty(a.Id) && seen.Add(a.Id)));
			return found;
		}

		public static List<Control> Of(IMyTerminalBlock block)
		{
			var found = new List<Control>();
			foreach (IMyTerminalControl control in All(block))
			{
				var button = control as IMyTerminalControlButton;
				if (button != null)
					found.Add(new Control { Id = control.Id, Button = button.Action, Enabled = control.Enabled, Visible = control.Visible });
			}
			return found;
		}

		public static List<string> ComboboxOptions(IMyTerminalControlCombobox combo)
		{
			var items = new List<MyTerminalControlComboBoxItem>();
			if (combo != null && combo.ComboBoxContent != null)
				combo.ComboBoxContent(items);
			var names = new List<string>();
			foreach (MyTerminalControlComboBoxItem item in items)
				names.Add(item.Key + "=" + MyTexts.GetString(item.Value));
			return names;
		}
	}
}
