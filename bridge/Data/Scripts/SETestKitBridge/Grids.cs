using System;
using System.Collections.Generic;
using System.Globalization;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Ingame;
using Sandbox.ModAPI.Interfaces;
using SpaceEngineers.Game.ModAPI;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.Game.ModAPI.Interfaces;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRage.Utils;
using VRageMath;

using IMyBasicMissionBlock = Sandbox.ModAPI.IMyBasicMissionBlock;
using IMyBasicMissionComponent = Sandbox.ModAPI.IMyBasicMissionComponent;
using IMyBasicMissionFollowHome = Sandbox.ModAPI.IMyBasicMissionFollowHome;
using IMyBasicMissionFollowPlayer = Sandbox.ModAPI.IMyBasicMissionFollowPlayer;
using IMyBlockGroup = Sandbox.ModAPI.IMyBlockGroup;
using IMyBroadcastController = SpaceEngineers.Game.ModAPI.IMyBroadcastController;
using IMyCameraBlock = Sandbox.ModAPI.IMyCameraBlock;
using IMyCockpit = Sandbox.ModAPI.IMyCockpit;
using IMyControllableEntity = VRage.Game.ModAPI.Interfaces.IMyControllableEntity;
using IMyCubeBlock = VRage.Game.ModAPI.IMyCubeBlock;
using IMyCubeGrid = VRage.Game.ModAPI.IMyCubeGrid;
using IMyDefensiveCombatBlock = Sandbox.ModAPI.IMyDefensiveCombatBlock;
using IMyDoor = Sandbox.ModAPI.IMyDoor;
using IMyEventControllerBlock = Sandbox.ModAPI.IMyEventControllerBlock;
using IMyFlightMovementBlock = Sandbox.ModAPI.IMyFlightMovementBlock;
using IMyGridTerminalSystem = Sandbox.ModAPI.IMyGridTerminalSystem;
using IMyJumpDrive = Sandbox.ModAPI.IMyJumpDrive;
using IMyLandingGear = SpaceEngineers.Game.ModAPI.IMyLandingGear;
using IMyLargeTurretBase = Sandbox.ModAPI.IMyLargeTurretBase;
using IMyLaserAntenna = Sandbox.ModAPI.IMyLaserAntenna;
using IMyMechanicalConnectionBlock = Sandbox.ModAPI.IMyMechanicalConnectionBlock;
using IMyMotorStator = Sandbox.ModAPI.IMyMotorStator;
using IMyMotorSuspension = Sandbox.ModAPI.IMyMotorSuspension;
using IMyOffensiveCombatBlock = Sandbox.ModAPI.IMyOffensiveCombatBlock;
using IMyParachute = SpaceEngineers.Game.ModAPI.IMyParachute;
using IMyPathRecorderBlock = Sandbox.ModAPI.IMyPathRecorderBlock;
using IMyPathRecorderComponent = Sandbox.ModAPI.IMyPathRecorderComponent;
using IMyPistonBase = Sandbox.ModAPI.IMyPistonBase;
using IMyProgrammableBlock = Sandbox.ModAPI.IMyProgrammableBlock;
using IMyProjector = Sandbox.ModAPI.IMyProjector;
using IMyRadioAntenna = Sandbox.ModAPI.IMyRadioAntenna;
using IMyRemoteControl = Sandbox.ModAPI.IMyRemoteControl;
using IMySensorBlock = Sandbox.ModAPI.IMySensorBlock;
using IMyShipConnector = Sandbox.ModAPI.IMyShipConnector;
using IMyShipController = Sandbox.ModAPI.IMyShipController;
using IMyShipMergeBlock = SpaceEngineers.Game.ModAPI.IMyShipMergeBlock;
using IMyShipToolBase = Sandbox.ModAPI.IMyShipToolBase;
using IMySlimBlock = VRage.Game.ModAPI.IMySlimBlock;
using IMyTerminalBlock = Sandbox.ModAPI.IMyTerminalBlock;
using IMyThrust = Sandbox.ModAPI.IMyThrust;
using IMyTimerBlock = SpaceEngineers.Game.ModAPI.IMyTimerBlock;
using IMyTransponder = SpaceEngineers.Game.ModAPI.IMyTransponder;
using IMyTurretControlBlock = SpaceEngineers.Game.ModAPI.IMyTurretControlBlock;
using IMyUserControllableGun = Sandbox.ModAPI.IMyUserControllableGun;

namespace SETestKitBridge
{
	/// <summary>Grids and engineering: placement, construction, mechanics, propulsion, control, AI, automation, ownership.</summary>
	public partial class Bridge
	{
		readonly Dictionary<long, MyDetectedEntityInfo> lastRaycast = new Dictionary<long, MyDetectedEntityInfo>();
		Action pilotTick;
		Action pilotCleanup;

		void StopPilot()
		{
			pilotTick = null;
			Action clean = pilotCleanup;
			pilotCleanup = null;
			if (clean != null)
				clean();
		}

		public override void UpdateBeforeSimulation()
		{
			if (pilotTick != null)
				pilotTick();
		}

		partial void AddGrids()
		{
			SetUpdateOrder(MyUpdateOrder.BeforeSimulation | MyUpdateOrder.AfterSimulation);
			// ---- commands --------------------------------------------------------------------------

			On("place", "place <grid> <block>@x,y,z[:F,U] [built=100] [charge=100] [fill=100] [owner=] [share=Faction]",
				"adds a block to an existing grid at a cell with orientation, build level and ownership", args => PlaceOnExisting(args));

			On("toolbar", "toolbar <block> [tb=0] set <slot> <target> <action> | group <slot> <target> <group> <action> | clear <slot> | trigger <slot> | list",
				"sets, clears, lists or triggers slots on a block or cockpit toolbar", args => RunToolbar(args));

			On("construct", "construct <blocks> weld|grind|dismount|site|fixbones [amount=100] [inv=<target>]",
				"welds, grinds, dismounts, resets to construction site or repairs deformation on blocks", args => RunConstruct(args));

			On("pilot", "pilot <block> [move=dir|x,y,z] [rot=p,y] [roll=0] [for=1s] [until=<cond>] [within=10s] [fire] [use] | pilot exit [block] | pilot fire [for=0.5s] | pilot use",
				"takes control of a cockpit, remote control, turret or camera, feeds movement, rotation, fire or use input, or releases control", args => RunPilot(args));

			On("walk", "walk <target> [move=dir|x,y,z] [rot=p,y] [roll=0] [for=1s] [until=<cond>] [within=10s]",
				"drives a character through MoveAndRotate (walk, fly, turn, look) for a duration or until a condition; engine character physics is approximate (raycast ground support, no inertia ramp or air drag)", args => RunWalk(args));

			On("waypoint", "waypoint <block> add <place> [name=WP] | clear | play | stop | record | follow <player|id>",
				"manages waypoints, playback, recording or targets on remote controls and AI blocks", args => RunWaypoint(args));

			On("gridop", "gridop <grid> split <newName> <blocks> | merge <other> <dx,dy,dz> | jump <place> [delay=0] | deform <blocks> <offset> | force <x,y,z>",
				"splits, merges, jumps, deforms or applies a physics impulse to a grid", args => RunGridOp(args));

			On("project", "project <projector> <grid|blueprint|prefab|file.sbc> [offset=x,y,z] [rot=x,y,z] [keepids] | project <projector> build [instant]",
				"loads a grid or blueprint onto a projector, sets offset and rotation, or builds buildable blocks; keepids loads it as the blueprint screen does, so the projected blocks keep EntityIds", args => RunProject(args));

			On("invoke", "invoke <block> [arg] [action=<id>]",
				"runs a programmable block, camera raycast, broadcast message, transponder signal, laser antenna connect or parameterized action", args => RunInvoke(args));

			// ---- values ----------------------------------------------------------------------------

			Adds("share", "ownership share mode on a grid or block (None, Faction, All)", ReadShare, WriteShare);
			Adds("access:", "whether an identity (player, nobody, pirate or id) can access a terminal block", ReadAccess);
			Adds("pcu", "PCU of a grid or block definition", ReadPcu);
			Adds("angular", "angular speed of a grid in rad/s; set as x,y,z rad/s or yaw speed", ReadAngular, WriteAngular);
			Adds("artgravity", "artificial gravity magnitude at an entity or block in m/s^2", ReadArtGravity);
			Adds("com", "world center of mass of a grid", ReadCom);
			Adds("maxspeed", "world maximum speed for a grid's size", ReadMaxSpeed);
			Adds("tier", "grid and player presence update tiers", ReadTier);
			Adds("subgrids", "number of physically connected grids in this grid's group", ReadSubgrids);
			Adds("construct", "number of mechanically connected grids in this grid's construct", ReadConstruct);
			Adds("groups", "names of block groups on a grid", ReadGroups);
			Adds("neighbors", "number of structurally neighboring blocks", ReadNeighbors);
			Adds("missing", "total count of missing construction components on a block", ReadMissing);
			Adds("deformed", "whether a block has bone deformation", ReadDeformed);
			Adds("skin", "armor skin subtype on a block (writable on a block or grid)", ReadSkin, WriteSkin);
			Adds("charge", "stored power percent on a battery or jump drive (writable)", ReadChargeExtra, WriteChargeExtra);
			Adds("status", "state of landing gear, merge, jump drive, laser, sensor, timer, projector, AI, cockpit, antenna, tool or parachute", ReadStatusExtra);
			Adds("attached", "whether a mechanical block, landing gear, connector or merge block is attached or locked", ReadAttached);
			Adds("thrust", "current thrust of a thruster in Newtons", ReadThrust);
			Adds("maxthrust", "maximum effective thrust of a thruster in Newtons", ReadMaxThrust);
			Adds("open", "open ratio (0 to 1) of a door or parachute", ReadOpen);
			Adds("angle", "current angle in degrees of a rotor, hinge or wheel steering", ReadAngle);
			Adds("extension", "current extension in meters of a piston", ReadExtension);
			Adds("enableraycast", "whether raycast charging is enabled on a camera (writable)", ReadEnableRaycast, WriteEnableRaycast);
			Adds("scanrange", "available raycast range in meters on a camera", ReadScanRange);
			Adds("raycast", "last entity hit by invoke on a camera", ReadRaycast);
			Adds("remaining", "remaining blocks to build on a projector", ReadRemaining);
			Adds("buildable", "currently buildable blocks on a projector", ReadBuildable);
			Adds("controlled", "whether a grid, ship controller, turret or camera is currently controlled", ReadControlled);
			Adds("controlling", "what the local player currently controls (player, or the block or camera name)", ReadControlling);
			Adds("look", "current view direction vector (x,y,z) of a camera, character, turret or active view", ReadView);
			Adds("camera.pos", "world position (x,y,z) of the active camera", ReadCameraPos);
			Adds("camera.up", "up direction vector (x,y,z) of the active camera", ReadCameraUp);
			Adds("camera.distance", "metres from the active camera to the local player's eyes: about 0 in first person, 2.5 or more in third", ReadCameraDistance);
			Adds("thirdperson", "whether the active camera is in third-person view (writable on world or player)", ReadThirdPerson, WriteThirdPerson, local: true);
			Adds("waypoints", "number of waypoints on a remote control, AI flight or AI recorder block", ReadWaypoints);
			Adds("monitor", "adds target block(s) to an event controller's active event", null, WriteMonitor);
			Adds("channel", "signal channel on a transponder (writable)", ReadChannel, WriteChannel);
			Adds("steer", "steering override (-1 to 1) on a wheel suspension (writable)", ReadSteer, WriteSteer);
			Adds("propulsion", "propulsion override (-1 to 1) on a wheel suspension (writable)", ReadPropulsion, WritePropulsion);
			Adds("airtight:", "whether the room at grid cell x,y,z is airtight", ReadAirtight);
		}

		// ---- command implementations ---------------------------------------------------------------

		void PlaceOnExisting(Args args)
		{
			var finish = new Making(args);
			Target target = Find(args[0]);
			if (target.Grid == null)
				throw new Exception("'" + args[0] + "' is not a grid");
			var spec = new Spec(args[1]);
			if (!spec.Cell.HasValue)
				throw new Exception("place requires a cell: <block>@x,y,z[:F,U]");
			Vector3I cell = spec.Cell.Value;
			MyCubeBlockDefinition def = BlockDefinition(spec.Block, target.Grid.GridSizeEnum);
			if (def.CubeSize != target.Grid.GridSizeEnum)
				throw new Exception(def.Id.SubtypeName + " is " + def.CubeSize + " but " + target.Grid.DisplayName + " is " + target.Grid.GridSizeEnum);
			MyObjectBuilder_CubeBlock ob = Place(def, cell, spec.Turn ?? Seated(def), finish);
			IMySlimBlock added = target.Grid.AddBlock(ob, false);
			if (added == null)
				throw new Exception("could not place " + def.Id.SubtypeName + " at " + cell.X + "," + cell.Y + "," + cell.Z + " on " + target.Grid.DisplayName);
			if (added.FatBlock != null)
				added.FatBlock.OnBuildSuccess(finish.Owner, finish.Built >= 1f);
		}

		void RunToolbar(Args args)
		{
			int tbIdx = (int)Number(args.Option("tb", "0"));
			IMyTerminalBlock owner = FindBlock<IMyTerminalBlock>(args[0]);
			IMyToolbarProvider prov;
			if (!owner.Components.TryGet(out prov) || prov.ToolbarCount == 0)
				throw new Exception(owner.CustomName + " has no toolbar");
			if (tbIdx < 0 || tbIdx >= prov.ToolbarCount)
				throw new Exception("toolbar index " + tbIdx + " out of range (0.." + (prov.ToolbarCount - 1) + ")");
			IMyToolbar tb = prov.GetToolbar(tbIdx);
			string op = args[1].ToLowerInvariant();
			if (op == "list")
			{
				var items = new List<MyToolbarItemInfo>();
				tb.GetItems(items);
				var shown = new List<string>();
				for (int i = 0; i < items.Count; i++)
					if (items[i].Kind != MyToolbarItemKind.Empty)
						shown.Add(i + ":" + items[i].Kind + "(" + (items[i].ActionId ?? Short(items[i].DefinitionId)) + ")");
				Say(Some(shown, 20));
				return;
			}
			if (op != "trigger" && op != "clear" && op != "set" && op != "group")
				throw new Mistake("unknown toolbar action '" + op + "' (use set, group, clear, trigger or list)");
			int slot = (int)Number(args[2]);
			if (op == "trigger")
			{
				if (!tb.Trigger(slot))
					throw new Exception("toolbar slot " + slot + " did not trigger on " + owner.CustomName);
				return;
			}
			if (op == "clear")
			{
				if (!tb.BeginChanges().Clear(slot).Apply())
					throw new Exception("could not clear toolbar slot " + slot);
				return;
			}
			if (op == "set")
			{
				IMyTerminalBlock actTarget = FindBlock<IMyTerminalBlock>(args[3]);
				string actionId = args[4];
				if (!tb.BeginChanges().BlockAction(slot, actTarget, actionId).Apply())
					throw new Exception("could not set toolbar slot " + slot + " to " + actionId);
				return;
			}
			IMyTerminalBlock ctx = FindBlock<IMyTerminalBlock>(args[3]);
			string groupName = args[4], actionId2 = args[5];
			if (!tb.BeginChanges().GroupAction(slot, ctx, groupName, actionId2).Apply())
				throw new Exception("could not set toolbar slot " + slot + " to group '" + groupName + "' " + actionId2);
		}

		void RunConstruct(Args args)
		{
			float amount = (float)Number(args.Option("amount", "100"));
			string invName = args.Option("inv", null);
			Target target = Find(args[0]);
			if (target.Blocks == null)
				throw new Exception("name the blocks: " + args[0] + "/<block>");
			string mode = args[1].ToLowerInvariant();
			IMyInventory inv = null;
			if (!string.IsNullOrEmpty(invName))
			{
				Target invTarget = Find(invName);
				IMyEntity invEnt = invTarget.Blocks != null ? invTarget.Blocks[0].FatBlock : invTarget.Entity;
				if (invEnt == null || invEnt.InventoryCount == 0)
					throw new Exception("'" + invName + "' has no inventory");
				inv = (IMyInventory)invEnt.GetInventory(0);
			}
			long owner = mode == "weld" ? Me("construct ... weld welds as the player: build the block finished, or use a player-hosted world") : 0;
			foreach (IMySlimBlock slim in target.Blocks)
			{
				switch (mode)
				{
					case "weld":
						if (inv != null) slim.MoveItemsToConstructionStockpile(inv);
						slim.IncreaseMountLevel(amount, owner, inv, 0.1f, false, MyOwnershipShareModeEnum.All);
						break;
					case "grind":
						slim.DecreaseMountLevel(amount, inv, false);
						break;
					case "dismount":
						slim.FullyDismount(inv);
						break;
					case "site":
						slim.SetToConstructionSite();
						break;
					case "fixbones":
						slim.FixBones(0f, amount);
						break;
					default:
						throw new Mistake("unknown construct mode '" + mode + "' (use weld, grind, dismount, site or fixbones)");
				}
			}
		}

		/// <summary>From beside the seat: whoever leaves it is put back where they came from, and from far away the game throws.</summary>
		static void Seat(IMyCockpit cockpit, IMyCharacter character)
		{
			MatrixD beside = cockpit.WorldMatrix;
			beside.Translation += beside.Up * (cockpit.CubeGrid.GridSize + cockpit.LocalAABB.HalfExtents.Y);
			character.SetWorldMatrix(beside);
			cockpit.AttachPilot(character);
		}

		static Vector3 ParseMove(string text)
		{
			if (Same(text, "forward")) return Vector3.Forward;
			if (Same(text, "back") || Same(text, "backward")) return Vector3.Backward;
			if (Same(text, "left")) return Vector3.Left;
			if (Same(text, "right")) return Vector3.Right;
			if (Same(text, "up")) return Vector3.Up;
			if (Same(text, "down")) return Vector3.Down;
			return (Vector3)Vector(text);
		}

		static Vector2 ParseRot(string text)
		{
			string[] p = text.Split(',');
			if (p.Length != 2) throw new Exception("rot= must be pitch,yaw");
			return new Vector2((float)Number(p[0]), (float)Number(p[1]));
		}

		static void ParseUntil(string untilText, string defaultTarget, out string target, out List<Condition> conditions)
		{
			List<string> parts = Words(untilText);
			if (parts.Count == 0)
				throw new Mistake("until= requires a condition, e.g. until=speed>3");
			conditions = new List<Condition>();
			if (parts.Count == 1 || parts[0].IndexOfAny(new[] { '=', '<', '>', '!', '~' }) >= 0)
			{
				target = defaultTarget;
				foreach (string w in parts)
					conditions.Add(Condition.Parse(w));
			}
			else
			{
				target = parts[0];
				for (int i = 1; i < parts.Count; i++)
					conditions.Add(Condition.Parse(parts[i]));
			}
		}

		static bool IsControlledByLocal(IMyEntity entity)
		{
			if (entity == null) return false;
			var cam = entity as IMyCameraBlock;
			if (cam != null) return cam.IsActiveLocal;
			IMyControllableEntity current = MyAPIGateway.Session.ControlledObject;
			return current != null && current.Entity == entity;
		}

		static void ApplyBlockAction(IMyTerminalBlock block, string actionId)
		{
			Terminal.Control button = Terminal.Of(block).Find(c => c.Button != null && Same(c.Id, actionId));
			if (button != null)
			{
				if (button.Visible != null && !button.Visible(block))
					throw new Exception("button '" + actionId + "' is hidden on " + block.CustomName);
				if (button.Enabled != null && !button.Enabled(block))
					throw new Exception("button '" + actionId + "' is disabled on " + block.CustomName + " (check power, access, autopilot, range)");
				button.Button(block);
				return;
			}
			ITerminalAction act = block.GetActionWithName(actionId) ?? Terminal.ActionsOf(block).Find(a => Same(a.Id, actionId));
			if (act == null)
				throw new Exception(block.CustomName + " has no '" + actionId + "' button or action");
			act.Apply(block);
		}

		static void SetFire(IMyEntity entity, bool on, MyShootActionEnum mode)
		{
			if (entity == null || entity.Closed) return;
			var ctrl = entity as Sandbox.Game.Entities.IMyControllableEntity;
			if (ctrl != null)
			{
				if (on) ctrl.BeginShoot(mode);
				else ctrl.EndShoot(mode);
				return;
			}
			var gunObj = entity as IMyGunObject<MyDeviceBase>;
			if (gunObj != null)
			{
				if (on) gunObj.BeginShoot(mode);
				else gunObj.EndShoot(mode);
				return;
			}
			var gun = entity as IMyUserControllableGun;
			if (gun != null)
			{
				gun.Shoot = on;
				return;
			}
			var ctc = entity as IMyTurretControlBlock;
			if (ctc != null)
			{
				var tools = new List<Sandbox.ModAPI.Ingame.IMyFunctionalBlock>();
				ctc.GetTools(tools);
				foreach (Sandbox.ModAPI.Ingame.IMyFunctionalBlock t in tools)
				{
					var tg = t as IMyUserControllableGun;
					if (tg != null) tg.Shoot = on;
				}
			}
		}

		static IMyEntity RestoreCameraTarget(IMyEntity entity)
		{
			if (entity is IMyRemoteControl)
			{
				IMyPlayer player = MyAPIGateway.Session.Player;
				if (player != null && player.Character != null)
					return player.Character.UsingEntity ?? (IMyEntity)player.Character;
			}
			return entity;
		}

		static void ReleaseEntityControl(IMyEntity entity)
		{
			if (entity == null || entity.Closed) return;
			var cam = entity as IMyCameraBlock;
			if (cam != null)
			{
				((IMyCameraController)cam).HandleUse();
				return;
			}
			var cockpit = entity as IMyCockpit;
			if (cockpit != null)
			{
				cockpit.RemovePilot();
				return;
			}
			var ctrl = entity as IMyControllableEntity;
			if (ctrl != null)
				ctrl.Use();
		}

		static void ReleaseActiveControl()
		{
			var cam = MyAPIGateway.Session.CameraController as IMyCameraBlock;
			if (cam != null && cam.IsActiveLocal)
				((IMyCameraController)cam).HandleUse();
			IMyPlayer player = MyAPIGateway.Session.Player;
			IMyControllableEntity ctrl = MyAPIGateway.Session.ControlledObject;
			if (ctrl != null && ctrl.Entity != null && (player == null || ctrl.Entity != player.Character))
				ReleaseEntityControl(ctrl.Entity);
		}

		void DriveCamera(IMyCameraBlock cam, Vector2 rot, float roll, string forText, string untilText, string withinText, string defaultTarget)
		{
			string condTarget = null;
			List<Condition> conds = null;
			if (untilText != null)
				ParseUntil(untilText, defaultTarget, out condTarget, out conds);
			double dur = forText != null ? Seconds(forText) : (untilText != null ? Seconds(withinText ?? "10") : 1.0);
			int end = tick + Math.Max(1, (int)(dur * Hz));
			var camCtrl = (IMyCameraController)cam;
			bool hasRot = rot != Vector2.Zero || roll != 0f;
			Action finish = () =>
			{
				pilotTick = null;
				pilotCleanup = null;
				if (!cam.Closed && hasRot)
					camCtrl.RotateStopped();
			};
			pilotCleanup = finish;
			if (hasRot)
			{
				pilotTick = () =>
				{
					if (!cam.Closed && cam.IsActiveLocal)
						camCtrl.Rotate(rot, roll);
				};
				camCtrl.Rotate(rot, roll);
			}
			waiting = () =>
			{
				if (cam.Closed)
				{
					finish();
					return true;
				}
				if (conds != null && Unmet(condTarget, conds) == null)
				{
					finish();
					return true;
				}
				if (tick >= end)
				{
					finish();
					if (conds != null)
						throw new Exception("until " + untilText + " not met within " + Num(dur) + "s: " + Unmet(condTarget, conds));
					return true;
				}
				if (hasRot && cam.IsActiveLocal)
					camCtrl.Rotate(rot, roll);
				return false;
			};
		}

		void DriveControllable(IMyEntity entity, IMyControllableEntity ctrl, Vector3 move, Vector2 rot, float roll,
			string forText, string untilText, string withinText, string defaultTarget, bool fire, MyShootActionEnum shootMode)
		{
			string condTarget = null;
			List<Condition> conds = null;
			if (untilText != null)
				ParseUntil(untilText, defaultTarget, out condTarget, out conds);
			double dur = forText != null ? Seconds(forText) : (untilText != null ? Seconds(withinText ?? "10") : (fire ? 0.5 : 1.0));
			int end = tick + Math.Max(1, (int)(dur * Hz));
			bool useSpectator = IsControlledByLocal(entity) && (move != Vector3.Zero || rot != Vector2.Zero || roll != 0f);
			if (useSpectator)
			{
				// Spectator camera prevents MyGuiScreenGamePlay.HandleInput from zeroing MoveIndicator every frame.
				Vector3D camPos = entity.GetPosition() + entity.WorldMatrix.Backward * 15 + entity.WorldMatrix.Up * 5;
				MyAPIGateway.Session.SetCameraController(MyCameraControllerEnum.Spectator, null, camPos);
			}
			if (fire)
				SetFire(entity, true, shootMode);
			Action finish = () =>
			{
				pilotTick = null;
				pilotCleanup = null;
				if (fire && !entity.Closed)
					SetFire(entity, false, shootMode);
				if (!entity.Closed)
				{
					if (move != Vector3.Zero || rot != Vector2.Zero || roll != 0f)
						ctrl.MoveAndRotateStopped();
					if (useSpectator)
						MyAPIGateway.Session.SetCameraController(MyCameraControllerEnum.Entity, RestoreCameraTarget(entity));
				}
			};
			pilotCleanup = finish;
			bool hasInput = move != Vector3.Zero || rot != Vector2.Zero || roll != 0f;
			if (hasInput)
			{
				pilotTick = () =>
				{
					if (!entity.Closed)
						ctrl.MoveAndRotate(move, rot, roll);
				};
				ctrl.MoveAndRotate(move, rot, roll);
			}
			waiting = () =>
			{
				if (entity.Closed)
				{
					finish();
					return true;
				}
				if (conds != null && Unmet(condTarget, conds) == null)
				{
					finish();
					return true;
				}
				if (tick >= end)
				{
					finish();
					if (conds != null)
						throw new Exception("until " + untilText + " not met within " + Num(dur) + "s: " + Unmet(condTarget, conds));
					return true;
				}
				if (hasInput)
					ctrl.MoveAndRotate(move, rot, roll);
				return false;
			};
		}

		void RunWalk(Args args)
		{
			args.Need(1);
			string moveText = args.Option("move", null);
			string rotText = args.Option("rot", null);
			string rollText = args.Option("roll", null);
			string forText = args.Option("for", null);
			string untilText = args.Option("until", null);
			string withinText = args.Option("within", null);
			var ch = Find(args[0]).Entity as IMyCharacter;
			if (ch == null)
				throw new Exception("'" + args[0] + "' is not a character");
			if (moveText == null && rotText == null && rollText == null && forText == null && untilText == null)
				throw new Mistake("usage: walk <target> [move=dir|x,y,z] [rot=p,y] [roll=0] [for=1s] [until=<cond>] [within=10s]");
			Vector3 move = moveText == null ? Vector3.Zero : ParseMove(moveText);
			Vector2 rot = rotText == null ? Vector2.Zero : ParseRot(rotText);
			float roll = rollText == null ? 0f : (float)Number(rollText);
			DriveControllable(ch, ch, move, rot, roll, forText, untilText, withinText, args[0], false, MyShootActionEnum.PrimaryAction);
		}

		void RunPilot(Args args)
		{
			args.Need(1);
			if (Same(args[0], "exit"))
			{
				if (args.Count > 1)
				{
					IMyTerminalBlock exitBlock = FindBlock<IMyTerminalBlock>(args[1]);
					ReleaseEntityControl(exitBlock);
				}
				else
					ReleaseActiveControl();
				resumeAt = tick + 2;
				return;
			}
			if (Same(args[0], "use"))
			{
				var activeCam = MyAPIGateway.Session.CameraController as IMyCameraBlock;
				if (activeCam != null && activeCam.IsActiveLocal)
					((IMyCameraController)activeCam).HandleUse();
				else if (MyAPIGateway.Session.ControlledObject != null)
					MyAPIGateway.Session.ControlledObject.Use();
				else
					throw new Exception("nothing is currently controlled");
				resumeAt = tick + 2;
				return;
			}

			// Allow `pilot fire ...` or `pilot move=...` to act on what is currently controlled.
			bool implicitTarget = Same(args[0], "fire") || args[0].IndexOf('=') >= 0;
			if (implicitTarget)
				args.Words.Insert(0, "");

			string moveText = args.Option("move", null);
			string rotText = args.Option("rot", null);
			string rollText = args.Option("roll", null);
			string forText = args.Option("for", null);
			string untilText = args.Option("until", null);
			string withinText = args.Option("within", null);
			string fireOpt = args.Option("fire", null);
			bool doFire = fireOpt != null || args.Flag("fire");
			bool doUse = args.Flag("use");
			MyShootActionEnum shootMode = Same(fireOpt, "secondary") ? MyShootActionEnum.SecondaryAction : MyShootActionEnum.PrimaryAction;

			IMyEntity entity = null;
			IMyTerminalBlock block = null;
			string targetName = args[0];
			if (implicitTarget)
			{
				var activeCam = MyAPIGateway.Session.CameraController as IMyCameraBlock;
				if (activeCam != null && activeCam.IsActiveLocal)
					entity = activeCam;
				else if (MyAPIGateway.Session.ControlledObject != null)
					entity = MyAPIGateway.Session.ControlledObject.Entity;
				if (entity == null)
					throw new Exception("nothing is currently controlled");
				block = entity as IMyTerminalBlock;
				targetName = "player";
			}
			else
			{
				block = FindBlock<IMyTerminalBlock>(args[0]);
				entity = block;
			}

			var cockpit = entity as IMyCockpit;
			var cam = entity as IMyCameraBlock;
			var ctrl = entity as IMyControllableEntity;
			if (cam == null && ctrl == null)
				throw new Exception(LabelOf(entity) + " cannot be controlled (use a cockpit, remote control, turret or camera)");

			bool needAcquire = false;
			if (cockpit != null)
			{
				if (!cockpit.IsOccupied)
				{
					IMyPlayer player = MyAPIGateway.Session.Player;
					if (player == null || player.Character == null)
						throw new Exception("there is no player character to seat");
					Seat(cockpit, player.Character);
				}
			}
			else if (cam != null)
			{
				if (!cam.IsActiveLocal)
				{
					ApplyBlockAction(cam, "View");
					needAcquire = true;
				}
			}
			else if (block != null && !IsControlledByLocal(block))
			{
				ApplyBlockAction(block, "Control");
				needAcquire = true;
			}

			bool hasAction = moveText != null || rotText != null || rollText != null || forText != null || untilText != null || doFire || doUse;
			if (!hasAction)
			{
				if (needAcquire)
					WaitFor(() => IsControlledByLocal(entity), 2, "taking control of " + LabelOf(entity));
				else
					resumeAt = tick + 2;
				return;
			}

			Vector3 move = moveText == null ? Vector3.Zero : ParseMove(moveText);
			Vector2 rot = rotText == null ? Vector2.Zero : ParseRot(rotText);
			float roll = rollText == null ? 0f : (float)Number(rollText);

			Action startInput = () =>
			{
				if (doUse)
				{
					ReleaseEntityControl(entity);
					resumeAt = tick + 2;
					return;
				}
				if (cam != null)
					DriveCamera(cam, rot, roll, forText, untilText, withinText, targetName);
				else
					DriveControllable(entity, ctrl, move, rot, roll, forText, untilText, withinText, targetName, doFire, shootMode);
			};

			if (!needAcquire)
			{
				startInput();
				return;
			}

			int acquireLimit = tick + 2 * Hz;
			Func<bool> innerWait = null;
			Func<bool> outerWait = null;
			outerWait = () =>
			{
				if (innerWait != null)
					return innerWait();
				if (entity.Closed)
					throw new Exception(LabelOf(entity) + " was closed");
				if (!IsControlledByLocal(entity))
				{
					if (tick >= acquireLimit)
						throw new Exception("could not take control of " + LabelOf(entity) + " (check power, access, autopilot, range)");
					return false;
				}
				startInput();
				if (waiting != null && waiting != outerWait)
				{
					innerWait = waiting;
					waiting = outerWait;
					return innerWait();
				}
				return true;
			};
			waiting = outerWait;
		}

		void RunWaypoint(Args args)
		{
			string wpName = args.Option("name", "WP");
			IMyTerminalBlock block = FindBlock<IMyTerminalBlock>(args[0]);
			string op = args[1].ToLowerInvariant();
			var rc = block as IMyRemoteControl;
			var fm = block as IMyFlightMovementBlock;
			var pr = block as IMyPathRecorderBlock;
			IMyPathRecorderComponent prc = null;
			if (pr != null) pr.Components.TryGet(out prc);
			var bm = block as IMyBasicMissionBlock;
			var dc = block as IMyDefensiveCombatBlock;

			if (op == "add")
			{
				Vector3D pos = Site(args[2], 1, false).Translation;
				if (rc != null) { rc.AddWaypoint(pos, wpName); return; }
				if (fm != null)
					throw new Exception("SE 1.211 bug: IMyFlightMovementBlock.AddWaypoint throws missing RPC AddWaypointBroadcast; add waypoints via an AI Recorder (PathRecorder) or AI Basic Mission block instead");
				if (prc != null) { prc.AddWaypoint(new MyAutopilotWaypoint(pos, wpName)); return; }
				if (dc != null) { dc.CustomFleeCoordinates = pos; dc.SetValue<long>("FleeMode", 1L); return; }
				if (bm != null)
				{
					IMyBasicMissionComponent mission;
					if (bm.TryGetSelectedMission(out mission) && mission is IMyBasicMissionFollowHome)
					{
						((IMyBasicMissionFollowHome)mission).GoHome(MyAPIGateway.Session.GPS.Create(wpName, "", pos, true, true));
						return;
					}
					throw new Exception("basic mission block does not have Follow Home selected");
				}
				throw new Exception(block.CustomName + " does not accept waypoints");
			}
			if (op == "clear")
			{
				if (rc != null) { rc.ClearWaypoints(); return; }
				if (prc != null) { prc.DeleteAllWaypoints(); return; }
				if (fm != null)
				{
					var pts = new List<IMyAutopilotWaypoint>();
					fm.GetWaypoints(pts);
					foreach (IMyAutopilotWaypoint p in pts) fm.RemoveWaypoint(p);
					return;
				}
				throw new Exception(block.CustomName + " cannot clear waypoints");
			}
			if (op == "play")
			{
				if (rc != null)
				{
					var pts = new List<MyWaypointInfo>();
					rc.GetWaypointInfo(pts);
					if (pts.Count == 1) rc.FlightMode = FlightMode.OneWay;
					rc.SetAutoPilotEnabled(true);
					return;
				}
				if (prc != null) { prc.Play(); return; }
				throw new Exception(block.CustomName + " cannot play waypoints");
			}
			if (op == "stop")
			{
				if (rc != null) { rc.SetAutoPilotEnabled(false); return; }
				if (prc != null) { prc.StopPlay(); prc.StopRecord(); return; }
				if (bm != null)
				{
					IMyBasicMissionComponent mission;
					if (bm.TryGetSelectedMission(out mission) && mission is IMyBasicMissionFollowPlayer)
					{
						((IMyBasicMissionFollowPlayer)mission).StopFollowing();
						return;
					}
				}
				throw new Exception(block.CustomName + " cannot stop playback");
			}
			if (op == "record")
			{
				if (prc != null) { prc.Record(); return; }
				throw new Exception(block.CustomName + " is not an AI recorder");
			}
			if (op == "follow")
			{
				IMyBasicMissionComponent mission;
				if (bm != null && bm.TryGetSelectedMission(out mission) && mission is IMyBasicMissionFollowPlayer)
				{
					((IMyBasicMissionFollowPlayer)mission).FollowPlayer(ResolveIdentity(args[2]));
					return;
				}
				throw new Exception(block.CustomName + " does not have Follow Player selected");
			}
			throw new Mistake("unknown waypoint action '" + op + "' (use add, clear, play, stop, record or follow)");
		}

		void RunGridOp(Args args)
		{
			double delay = Number(args.Option("delay", "0"));
			Target target = Find(args[0]);
			if (target.Grid == null)
				throw new Exception("'" + args[0] + "' is not a grid");
			IMyCubeGrid grid = target.Grid;
			string op = args[1].ToLowerInvariant();
			if (op == "split")
			{
				string newName = args[2];
				Target part = Find(args[3]);
				if (part.Blocks == null || part.Blocks.Count == 0)
					throw new Exception("name the blocks to split: " + args[3]);
				IMyCubeGrid splitOff = grid.Split(part.Blocks, true);
				if (splitOff == null)
					throw new Exception("grid split produced no new grid");
				splitOff.CustomName = newName;
				named[newName] = splitOff;
				resumeAt = tick + 2;
				return;
			}
			if (op == "merge")
			{
				Target other = Find(args[2]);
				if (other.Grid == null)
					throw new Exception("'" + args[2] + "' is not a grid");
				Vector3I offset = Vector3I.Round(Vector(args[3]));
				if (!grid.CanMergeCubes(other.Grid, offset))
					throw new Exception("grids cannot merge at offset " + args[3] + " (overlapping blocks)");
				IMyCubeGrid merged = grid.MergeGrid_MergeBlock(other.Grid, offset);
				if (merged == null)
					throw new Exception("merge failed");
				resumeAt = tick + 2;
				return;
			}
			if (op == "jump")
			{
				Vector3D dest = Site(args[2], 1, false).Translation;
				if (delay <= 0)
				{
					grid.JumpSystem.PerformJump(dest);
					resumeAt = tick + 2;
				}
				else
				{
					grid.JumpSystem.Jump(dest, Me("a jump with a countdown needs one: gridop ... jump <place> without a delay"), (float)delay);
					WaitFor(() => grid.JumpSystem.Jumped || !grid.JumpSystem.IsJumping, delay + 5, "jump");
				}
				return;
			}
			if (op == "deform")
			{
				Target blocks = Find(args[2]);
				if (blocks.Blocks == null)
					throw new Exception("name the blocks to deform: " + args[2]);
				float offset = (float)Number(args[3]);
				foreach (IMySlimBlock slim in blocks.Blocks)
				{
					if (offset <= 0f)
						grid.ApplyDestructionDeformation(slim);
					else
					{
						int destroyed;
						Vector3D center;
						slim.ComputeScaledCenter(out center);
						grid.ApplyDeformation(offset, grid.GridSize * 1.2f, grid.GridSize * 1.2f, (Vector3)center, Vector3.Up, MyDamageType.Deformation, out destroyed);
					}
				}
				// DeformBones runs asynchronously on Parallel.Start; wait until it has finished writing all bones.
				int minTick = tick + 6, deadline = tick + 20;
				WaitFor(() => tick >= deadline || (tick >= minTick && blocks.Blocks.Exists(b => b.HasDeformation)), 2, "deform");
				return;
			}
			if (op == "force")
			{
				if (grid.Physics == null || grid.IsStatic)
					throw new Exception(grid.DisplayName + " is static or has no physics");
				grid.Physics.Activate();
				grid.Physics.AddForce(MyPhysicsForceType.APPLY_WORLD_IMPULSE_AND_WORLD_ANGULAR_IMPULSE,
					(Vector3)Vector(args[2]), grid.Physics.CenterOfMassWorld, null, null, false);
				resumeAt = tick + 2;
				return;
			}
			throw new Mistake("unknown gridop '" + op + "' (use split, merge, jump, deform or force)");
		}

		void RunProject(Args args)
		{
			string offText = args.Option("offset", null);
			string rotText = args.Option("rot", null);
			bool instant = args.Flag("instant");
			IMyProjector proj = FindBlock<IMyProjector>(args[0]);
			if (Same(args[1], "build"))
			{
				if (!proj.IsProjecting || proj.ProjectedGrid == null)
					throw new Exception("projector has no active projection");
				var grid = (MyCubeGrid)proj.CubeGrid;
				int had = grid.BlocksCount, from = tick;
				var blocks = new List<IMySlimBlock>();
				proj.ProjectedGrid.GetBlocks(blocks);
				long owner = Me("project ... build builds as the player: use a player-hosted world");
				int built = 0;
				foreach (IMySlimBlock b in blocks)
					if (proj.CanBuild(b, true) == BuildCheckResult.OK)
					{
						proj.Build(b, owner, proj.EntityId, instant, owner);
						built++;
					}
				if (built == 0)
					throw new Exception("no projected blocks are currently buildable (check offset/connection)");
				// The game refuses a build without a word: wait for the blocks, then say why none came.
				WaitFor(() =>
				{
					if (grid.Closed || grid.BlocksCount > had)
						return true;
					if (tick < from + 5)
						return false;
					throw new Exception(built + (built == 1 ? " projected block was" : " projected blocks were") + " buildable, but none was built: " + (MyAPIGateway.Session.CreativeMode
						? "the world's block or PCU limits, or a DLC the owner lacks, refused them"
						: "survival builds them only with a welder or a character carrying the components, or with instant for a player using creative tools (set world GameMode=Creative)"));
				}, 1, "project build");
				return;
			}
			string source = args[1];
			MyObjectBuilder_CubeGrid ob = null;
			Target existing = Look(source);
			if (existing.Grid != null)
				ob = (MyObjectBuilder_CubeGrid)existing.Grid.GetObjectBuilder();
			else if (Exists("bp-" + source + ".sbc"))
			{
				var defs = MyAPIGateway.Utilities.SerializeFromXML<MyObjectBuilder_Definitions>(Read("bp-" + source + ".sbc"));
				if (defs != null && defs.ShipBlueprints != null && defs.ShipBlueprints.Length > 0 && defs.ShipBlueprints[0].CubeGrids.Length > 0)
					ob = defs.ShipBlueprints[0].CubeGrids[0];
			}
			else
			{
				MyPrefabDefinition prefab = MyDefinitionManager.Static.GetPrefabDefinition(source);
				if (prefab != null && prefab.CubeGrids != null && prefab.CubeGrids.Length > 0)
					ob = (MyObjectBuilder_CubeGrid)prefab.CubeGrids[0].Clone();
			}
			if (ob == null)
				throw new Mistake("no grid, blueprint or prefab '" + source + "' to project");
			Vector3I? off = offText == null ? (Vector3I?)null : Vector3I.Round(Vector(offText));
			Vector3I? rot = rotText == null ? (Vector3I?)null : Vector3I.Round(Vector(rotText));
			bool keepids = args.Flag("keepids");
			bool closeTerminal = false, closing = false;
			IMyCubeGrid previous = keepids ? proj.ProjectedGrid : null;
			if (keepids)
				closeTerminal = LoadProjectionKeepingIds(proj, ob);
			else
				proj.SetProjectedGrid(ob);
			bool adjusted = false;
			int settleAt = 0;
			int maxSettleAt = 0;
			WaitFor(() =>
			{
				// The terminal LoadBlueprint opened closes only from a later tick: closed at once, it stays open and the next terminal command opens nothing.
				if (closeTerminal && MyAPIGateway.Gui.GetCurrentScreen != MyTerminalPageEnum.None)
				{
					if (!closing)
						MyAPIGateway.Gui.CloseTerminalScreen();
					closing = true;
					return false;
				}
				if (!proj.IsProjecting || proj.ProjectedGrid == null) return false;
				if (keepids && proj.ProjectedGrid == previous) return false;
				if (!adjusted)
				{
					if (off.HasValue) proj.ProjectionOffset = off.Value;
					if (rot.HasValue) proj.ProjectionRotation = rot.Value;
					proj.UpdateOffsetAndRotation();
					adjusted = true;
					settleAt = tick + 3;
					maxSettleAt = tick + 60;
					return false;
				}
				return tick >= settleAt && (proj.RemainingBlocks > 0 || tick >= maxSettleAt);
			}, 5, "projection");
		}

		/// <summary>
		/// SetProjectedGrid runs ProcessCubeGrid on the clone it keeps, which zeroes every block's EntityId. The blueprint screen
		/// (IMyProjector.LoadBlueprint) zeroes the originals and keeps the remapped clones, so the projected blocks have ids.
		/// LoadBlueprint takes a file path, so the grid goes through a throwaway blueprint file in the mod's storage folder.
		/// True when the game opened the terminal, which the caller closes.
		/// </summary>
		bool LoadProjectionKeepingIds(IMyProjector proj, MyObjectBuilder_CubeGrid ob)
		{
			var def = MyDefinitionManager.Static.GetCubeBlockDefinition(proj.BlockDefinition) as MyProjectorDefinition;
			if ((def == null || !def.IgnoreSize) && ob.GridSizeEnum != proj.CubeGrid.GridSizeEnum)
				throw new Exception("the projector refused the grid: its grid size (" + ob.GridSizeEnum + ") differs from the projector's (" + proj.CubeGrid.GridSizeEnum + ")");
			if (!ob.PositionAndOrientation.HasValue)
				ob.PositionAndOrientation = new MyPositionAndOrientation(Vector3D.Zero, Vector3.Forward, Vector3.Up);
			var defs = new MyObjectBuilder_Definitions
			{
				ShipBlueprints = new[]
				{
					new MyObjectBuilder_ShipBlueprintDefinition
					{
						Id = new SerializableDefinitionId(typeof(MyObjectBuilder_ShipBlueprintDefinition), "setk-keepids"),
						CubeGrids = new[] { ob }
					}
				}
			};
			const string file = "keepids.sbc", cache = file + "B5"; // the game reads a binary copy beside it first, and writes one
			try
			{
				Delete(cache);
				// SerializeToXML declares utf-16 and the storage file is utf-8: the game's XML reader refuses that.
				Write(file, MyAPIGateway.Utilities.SerializeToXML(defs).Replace("encoding=\"utf-16\"", "encoding=\"utf-8\""));
				string path = System.IO.Path.Combine(MyAPIGateway.Utilities.GamePaths.UserDataPath, "Storage", MyAPIGateway.Utilities.GamePaths.ModScopeName, file);
				bool hadTerminal = MyAPIGateway.Gui.GetCurrentScreen != MyTerminalPageEnum.None;
				bool loaded;
				try
				{
					loaded = proj.LoadBlueprint(path);
				}
				catch (Exception e)
				{
					// LoadBlueprint ends by opening the projector's control panel, as when the blueprint screen closes, whether
					// reading the file worked or not. A dedicated server has no terminal to open; MyBlueprintUtils.LoadPrefab
					// writes the B5 cache only after DeserializeXML succeeded.
					if (!MyAPIGateway.Utilities.IsDedicated || e.StackTrace == null || !e.StackTrace.Contains("MyGuiScreenTerminal.Show"))
						throw;
					loaded = Exists(cache);
				}
				if (!loaded)
				{
					if (!hadTerminal && MyAPIGateway.Gui.GetCurrentScreen != MyTerminalPageEnum.None)
						MyAPIGateway.Gui.CloseTerminalScreen();
					throw new Exception("the game could not load the projection from " + path);
				}
				return !hadTerminal && MyAPIGateway.Gui.GetCurrentScreen != MyTerminalPageEnum.None;
			}
			finally
			{
				Delete(file);
				Delete(cache);
			}
		}

		void RunInvoke(Args args)
		{
			string actionId = args.Option("action", null);
			IMyTerminalBlock block = FindBlock<IMyTerminalBlock>(args[0]);
			string arg = args.Count > 1 ? string.Join(" ", args.From(1)) : "";
			if (!string.IsNullOrEmpty(actionId))
			{
				ITerminalAction act = block.GetActionWithName(actionId);
				if (act == null)
					throw new Mistake("no action '" + actionId + "' on " + block.CustomName);
				act.Apply(block, new List<TerminalActionParameter> { TerminalActionParameter.Get(arg) });
				return;
			}
			var pb = block as IMyProgrammableBlock;
			if (pb != null)
			{
				if (Same(arg, "--recompile")) { pb.Recompile(); return; }
				if (!MyAPIGateway.Session.SessionSettings.EnableIngameScripts)
					throw new Exception("in-game scripts are disabled (set world EnableIngameScripts=true)");
				if (pb.HasCompileErrors)
					throw new Exception(block.CustomName + " has compile errors");
				pb.Run(arg, UpdateType.Mod);
				return;
			}
			var cam = block as IMyCameraBlock;
			if (cam != null)
			{
				cam.EnableRaycast = true;
				double dist = Number(string.IsNullOrEmpty(arg) ? "100" : arg);
				if (!cam.CanScan(dist))
					throw new Exception("camera only has " + Num(cam.AvailableScanRange) + "m scan range (needs " + Num(dist) + "m)");
				lastRaycast[cam.EntityId] = cam.Raycast(dist);
				return;
			}
			var bc = block as IMyBroadcastController;
			IMyChatBroadcastControllerComponent chat;
			if (bc != null && bc.Components.TryGet(out chat))
			{
				if (Same(arg, "--gps")) chat.SendGps();
				else chat.SendMessage(arg);
				return;
			}
			var tr = block as IMyTransponder;
			if (tr != null)
			{
				tr.SendSignal(string.IsNullOrEmpty(arg) ? (int?)null : (int)Number(arg));
				return;
			}
			var dc = block as IMyDefensiveCombatBlock;
			if (dc != null)
			{
				if (Same(arg, "search")) dc.DoSearch();
				else { dc.DoSearch(); dc.ForceFlee(); }
				return;
			}
			var la = block as IMyLaserAntenna;
			if (la != null)
			{
				string gps = arg;
				if (!arg.StartsWith("GPS:", StringComparison.OrdinalIgnoreCase))
				{
					Vector3D p = Site(arg, 1, false).Translation;
					gps = string.Format(CultureInfo.InvariantCulture, "GPS:Target:{0}:{1}:{2}:", p.X, p.Y, p.Z);
				}
				la.SetTargetCoords(gps);
				la.Connect();
				return;
			}
			throw new Exception(block.CustomName + " does not support invoke (use press or action=)");
		}

		// ---- value readers & writers ---------------------------------------------------------------

		static MyOwnershipShareModeEnum GridShare(IMyCubeGrid grid)
		{
			foreach (IMyCubeBlock fat in grid.GetFatBlocks<IMyCubeBlock>())
			{
				var cb = fat as MyCubeBlock;
				if (cb != null && cb.IDModule != null && cb.OwnerId != 0)
					return cb.IDModule.ShareMode;
			}
			return MyOwnershipShareModeEnum.All;
		}

		static object ReadShare(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			if (slim != null)
			{
				var cb = slim.FatBlock as MyCubeBlock;
				return cb != null && cb.IDModule != null ? cb.IDModule.ShareMode.ToString() : "None";
			}
			var grid = item as IMyCubeGrid;
			return grid != null ? GridShare(grid).ToString() : null;
		}

		static bool WriteShare(object item, string arg, string val)
		{
			MyOwnershipShareModeEnum share = Choice<MyOwnershipShareModeEnum>(val);
			var grid = item as IMyCubeGrid;
			if (grid != null)
			{
				long id = grid.BigOwners.Count > 0 ? grid.BigOwners[0] : Me("the grid has no owner to share it: set owner=<a joined player's name>,All");
				grid.ChangeGridOwnership(id, share);
				return true;
			}
			var slim = item as IMySlimBlock;
			var cb = slim == null ? null : slim.FatBlock as MyCubeBlock;
			if (cb != null)
			{
				cb.ChangeOwner(cb.OwnerId, share);
				return true;
			}
			return false;
		}

		static object ReadAccess(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			var term = slim == null ? null : slim.FatBlock as IMyTerminalBlock;
			return term == null ? null : (object)term.HasPlayerAccessWithNobodyCheck(ResolveIdentity(arg));
		}

		static object ReadPcu(object item, string arg)
		{
			var grid = item as MyCubeGrid;
			if (grid != null) return (double)grid.BlocksPCU;
			var slim = item as IMySlimBlock;
			var def = slim == null ? null : slim.BlockDefinition as MyCubeBlockDefinition;
			return def == null ? null : (object)(double)def.PCU;
		}

		static object ReadAngular(object item, string arg)
		{
			var entity = item as IMyEntity;
			return entity == null ? null : (object)(entity.Physics == null ? 0.0 : (double)entity.Physics.AngularVelocity.Length());
		}

		static bool WriteAngular(object item, string arg, string val)
		{
			var entity = item as IMyEntity;
			if (entity == null || entity.Physics == null) return false;
			entity.Physics.AngularVelocity = val.IndexOf(',') < 0 ? (Vector3)entity.WorldMatrix.Up * (float)Number(val) : (Vector3)Vector(val);
			return true;
		}

		static object ReadArtGravity(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			if (slim != null)
			{
				Vector3D c;
				slim.ComputeWorldCenter(out c);
				return (double)MyAPIGateway.GravityProviderSystem.CalculateArtificialGravityInPoint(c).Length();
			}
			var entity = item as IMyEntity;
			return entity == null ? null : (object)(double)MyAPIGateway.GravityProviderSystem.CalculateArtificialGravityInPoint(entity.WorldMatrix.Translation).Length();
		}

		static object ReadCom(object item, string arg)
		{
			var grid = item as IMyCubeGrid;
			return grid == null || grid.Physics == null ? null : Text(grid.Physics.CenterOfMassWorld);
		}

		static object ReadMaxSpeed(object item, string arg)
		{
			var grid = item as IMyCubeGrid;
			if (grid == null) return null;
			MyEnvironmentDefinition env = MyDefinitionManager.Static.EnvironmentDefinition;
			return (double)(grid.GridSizeEnum == MyCubeSize.Large ? env.LargeShipMaxSpeed : env.SmallShipMaxSpeed);
		}

		static object ReadTier(object item, string arg)
		{
			var grid = item as IMyCubeGrid;
			return grid == null ? null : grid.GridPresenceTier + "/" + grid.PlayerPresenceTier;
		}

		static object ReadSubgrids(object item, string arg)
		{
			var grid = item as IMyCubeGrid;
			if (grid == null) return null;
			var list = new List<IMyCubeGrid>();
			MyAPIGateway.GridGroups.GetGroup(grid, GridLinkTypeEnum.Physical, list);
			return (double)list.Count;
		}

		static object ReadConstruct(object item, string arg)
		{
			var grid = item as IMyCubeGrid;
			if (grid == null) return null;
			var list = new List<IMyCubeGrid>();
			MyAPIGateway.GridGroups.GetGroup(grid, GridLinkTypeEnum.Mechanical, list);
			return (double)list.Count;
		}

		static object ReadGroups(object item, string arg)
		{
			var grid = item as IMyCubeGrid;
			if (grid == null) return null;
			IMyGridTerminalSystem gts = MyAPIGateway.TerminalActionsHelper.GetTerminalSystemForGrid(grid);
			var grps = new List<IMyBlockGroup>();
			if (gts != null) gts.GetBlockGroups(grps);
			return Some(grps.ConvertAll(g => g.Name), 40);
		}

		static object ReadNeighbors(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			if (slim == null) return null;
			var list = new List<IMySlimBlock>();
			slim.GetNeighbours(list);
			return (double)list.Count;
		}

		static object ReadMissing(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			if (slim == null) return null;
			var dict = new Dictionary<string, int>();
			slim.GetMissingComponents(dict);
			int total = 0;
			foreach (int n in dict.Values) total += n;
			return (double)total;
		}

		static object ReadDeformed(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			return slim == null ? null : (object)slim.HasDeformation;
		}

		static object ReadSkin(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			if (slim == null) return null;
			return string.IsNullOrEmpty(slim.SkinSubtypeId.String) ? "none" : slim.SkinSubtypeId.String;
		}

		static bool WriteSkin(object item, string arg, string val)
		{
			string skin = Same(val, "none") ? "" : val;
			var slim = item as IMySlimBlock;
			if (slim != null) { slim.CubeGrid.SkinBlocks(slim.Min, slim.Max, null, skin); return true; }
			var grid = item as IMyCubeGrid;
			if (grid != null) { grid.SkinBlocks(grid.Min, grid.Max, null, skin); return true; }
			return false;
		}

		static object ReadChargeExtra(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			var jd = slim == null ? null : slim.FatBlock as IMyJumpDrive;
			if (jd != null) return jd.MaxStoredPower > 0 ? 100.0 * jd.CurrentStoredPower / jd.MaxStoredPower : 0.0;
			return null;
		}

		static bool WriteChargeExtra(object item, string arg, string val)
		{
			var slim = item as IMySlimBlock;
			if (slim == null) return false;
			double ratio = Number(val) / 100.0;
			var jd = slim.FatBlock as IMyJumpDrive;
			if (jd != null) { jd.CurrentStoredPower = (float)(jd.MaxStoredPower * ratio); return true; }
			var bat = slim.FatBlock as MyBatteryBlock;
			if (bat != null) { bat.CurrentStoredPower = (float)(bat.MaxStoredPower * ratio); return true; }
			return false;
		}

		static object ReadStatusExtra(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			IMyCubeBlock fat = slim == null ? null : slim.FatBlock;
			if (fat == null) return null;
			var lg = fat as IMyLandingGear;
			if (lg != null) return lg.LockMode.ToString();
			var mg = fat as IMyShipMergeBlock;
			if (mg != null) return mg.State.ToString();
			var jd = fat as IMyJumpDrive;
			if (jd != null) return jd.Status.ToString();
			var la = fat as IMyLaserAntenna;
			if (la != null) return la.Status.ToString();
			var sn = fat as IMySensorBlock;
			if (sn != null) return sn.IsActive ? "Active" : "Idle";
			var tm = fat as IMyTimerBlock;
			if (tm != null) return tm.IsCountingDown ? "CountingDown" : "Idle";
			var pr = fat as IMyProjector;
			if (pr != null) return pr.IsProjecting ? "Projecting " + pr.RemainingBlocks + "/" + pr.TotalBlocks : "Idle";
			var fm = fat as IMyFlightMovementBlock;
			if (fm != null) return fm.IsAutoPilotEnabled ? "Autopilot" : "Idle";
			var rc = fat as IMyRemoteControl;
			if (rc != null) return rc.IsAutoPilotEnabled ? "Autopilot" : "Idle";
			var dc = fat as IMyDefensiveCombatBlock;
			if (dc != null)
			{
				if (dc.IsFleeing) return "Fleeing";
				IMyAiBlockComponent dcAi;
				return dc.Components.TryGet(out dcAi) && dcAi.IsActivated ? "Active" : "Idle";
			}
			var rec = fat as IMyPathRecorderBlock;
			IMyPathRecorderComponent prc;
			if (rec != null && rec.Components.TryGet(out prc)) return prc.IsPlaying ? "Playing" : prc.IsRecording ? "Recording" : "Idle";
			if (fat is IMyBasicMissionBlock || fat is IMyOffensiveCombatBlock)
			{
				IMyAiBlockComponent ai;
				if (fat.Components.TryGet(out ai)) return ai.IsActivated ? "Active" : "Idle";
			}
			var cp = fat as IMyCockpit;
			if (cp != null) return cp.IsOccupied ? "Occupied" : "Empty";
			var ra = fat as IMyRadioAntenna;
			if (ra != null) return ra.IsBroadcasting ? "Broadcasting" : "Silent";
			var ch = fat as IMyParachute;
			if (ch != null) return ch.Status.ToString();
			var tl = fat as IMyShipToolBase;
			if (tl != null) return tl.IsActivated ? "Activated" : "Idle";
			var ms = fat as IMyMotorSuspension;
			if (ms != null) return (ms.IsAttached ? "attached " : "detached ") + Num(ms.SteerAngle * 180 / Math.PI) + "deg";
			return null;
		}

		static object ReadAttached(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			IMyCubeBlock fat = slim == null ? null : slim.FatBlock;
			if (fat is IMyMechanicalConnectionBlock) return ((IMyMechanicalConnectionBlock)fat).IsAttached;
			if (fat is IMyLandingGear) return ((IMyLandingGear)fat).IsLocked;
			if (fat is IMyShipConnector) return ((IMyShipConnector)fat).IsConnected;
			if (fat is IMyShipMergeBlock) return ((IMyShipMergeBlock)fat).IsConnected;
			return null;
		}

		static object ReadThrust(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			var t = slim == null ? null : slim.FatBlock as IMyThrust;
			return t == null ? null : (object)(double)t.CurrentThrust;
		}

		static object ReadMaxThrust(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			var t = slim == null ? null : slim.FatBlock as IMyThrust;
			return t == null ? null : (object)(double)t.MaxEffectiveThrust;
		}

		static object ReadOpen(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			if (slim == null) return null;
			var d = slim.FatBlock as IMyDoor;
			if (d != null) return (double)d.OpenRatio;
			var p = slim.FatBlock as IMyParachute;
			if (p != null) return (double)p.OpenRatio;
			return null;
		}

		static object ReadAngle(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			if (slim == null) return null;
			var st = slim.FatBlock as IMyMotorStator;
			if (st != null) return st.Angle * 180.0 / Math.PI;
			var ms = slim.FatBlock as IMyMotorSuspension;
			if (ms != null) return ms.SteerAngle * 180.0 / Math.PI;
			return null;
		}

		static object ReadExtension(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			var p = slim == null ? null : slim.FatBlock as IMyPistonBase;
			return p == null ? null : (object)(double)p.CurrentPosition;
		}


		static object ReadEnableRaycast(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			var cam = slim == null ? null : slim.FatBlock as IMyCameraBlock;
			return cam == null ? null : (object)cam.EnableRaycast;
		}

		static bool WriteEnableRaycast(object item, string arg, string val)
		{
			var slim = item as IMySlimBlock;
			var cam = slim == null ? null : slim.FatBlock as IMyCameraBlock;
			if (cam == null) return false;
			cam.EnableRaycast = Bool(val);
			return true;
		}

		static object ReadScanRange(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			var cam = slim == null ? null : slim.FatBlock as IMyCameraBlock;
			return cam == null ? null : (object)cam.AvailableScanRange;
		}

		object ReadRaycast(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			var cam = slim == null ? null : slim.FatBlock as IMyCameraBlock;
			if (cam == null) return null;
			MyDetectedEntityInfo hit;
			if (!lastRaycast.TryGetValue(cam.EntityId, out hit) || hit.IsEmpty())
				return "none";
			return hit.Type + " " + hit.Name + " #" + hit.EntityId;
		}

		static object ReadRemaining(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			var pr = slim == null ? null : slim.FatBlock as IMyProjector;
			return pr == null ? null : (object)(double)pr.RemainingBlocks;
		}

		static object ReadBuildable(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			var pr = slim == null ? null : slim.FatBlock as IMyProjector;
			return pr == null ? null : (object)(double)pr.BuildableBlocksCount;
		}

		static object ReadControlled(object item, string arg)
		{
			var grid = item as IMyCubeGrid;
			if (grid != null) return grid.ControlSystem != null && grid.ControlSystem.IsControlled;
			var slim = item as IMySlimBlock;
			IMyCubeBlock fat = slim == null ? null : slim.FatBlock;
			if (fat == null) return null;
			var sc = fat as IMyShipController;
			if (sc != null) return sc.IsUnderControl;
			var cam = fat as IMyCameraBlock;
			if (cam != null) return cam.IsActive || cam.IsActiveLocal;
			var ctrl = fat as IMyControllableEntity;
			if (ctrl != null) return ctrl.ControllerInfo != null && ctrl.ControllerInfo.Controller != null;
			return null;
		}

		static object ReadControlling(object item, string arg)
		{
			bool isSession = item is IMySession;
			var ch = item as IMyCharacter;
			if (!isSession && ch == null) return null;
			IMyPlayer player = MyAPIGateway.Session.Player;
			if (ch != null && (player == null || player.Character != ch))
				return ch.UsingEntity != null ? LabelOf(ch.UsingEntity) : "none";
			var cam = MyAPIGateway.Session.CameraController as IMyCameraBlock;
			if (cam != null && cam.IsActiveLocal)
				return LabelOf(cam);
			IMyControllableEntity ctrl = MyAPIGateway.Session.ControlledObject;
			if (ctrl == null || ctrl.Entity == null) return "none";
			if (player != null && ctrl.Entity == player.Character) return "player";
			return LabelOf(ctrl.Entity);
		}

		static object ReadView(object item, string arg)
		{
			if (item is IMySession)
				return MyAPIGateway.Session.Camera == null ? "none" : Text(MyAPIGateway.Session.Camera.WorldMatrix.Forward);
			var ch = item as IMyCharacter;
			if (ch != null)
				return Text(ch.GetHeadMatrix(true).Forward);
			var cam = FatOf<IMyCameraBlock>(item);
			if (cam != null)
				return Text(MatrixD.Invert(cam.GetViewMatrix()).Forward);
			var turret = FatOf<IMyLargeTurretBase>(item);
			if (turret != null)
				return Text(MatrixD.Invert(turret.GetViewMatrix()).Forward);
			return null;
		}

		static object ReadCameraPos(object item, string arg)
		{
			if (!(item is IMySession)) return null;
			return MyAPIGateway.Session.Camera == null ? "none" : Text(MyAPIGateway.Session.Camera.WorldMatrix.Translation);
		}

		static object ReadCameraUp(object item, string arg)
		{
			if (!(item is IMySession)) return null;
			return MyAPIGateway.Session.Camera == null ? "none" : Text(MyAPIGateway.Session.Camera.WorldMatrix.Up);
		}

		static object ReadCameraDistance(object item, string arg)
		{
			if (!(item is IMySession)) return null;
			IMyCharacter ch = MyAPIGateway.Session.Player == null ? null : MyAPIGateway.Session.Player.Character;
			if (MyAPIGateway.Session.Camera == null || ch == null) return "none";
			return Vector3D.Distance(MyAPIGateway.Session.Camera.WorldMatrix.Translation, ch.GetHeadMatrix(true).Translation);
		}

		static bool IsCameraTarget(object item)
		{
			if (item is IMySession) return true;
			var ch = item as IMyCharacter;
			IMyPlayer player = MyAPIGateway.Session.Player;
			return ch != null && player != null && player.Character == ch;
		}

		static object ReadThirdPerson(object item, string arg)
		{
			if (!IsCameraTarget(item)) return null;
			IMyCameraController cc = MyAPIGateway.Session.CameraController;
			return cc != null && !cc.IsInFirstPersonView && MyAPIGateway.Session.IsCameraControlledObject;
		}

		bool WriteThirdPerson(object item, string arg, string val)
		{
			if (!IsCameraTarget(item)) return false;
			bool on = Bool(val);
			if (on && !MyAPIGateway.Session.SessionSettings.Enable3rdPersonView)
				throw new Exception("third-person view is disabled in world settings");
			if (!ChooseView(on))
				throw new Exception("there is no controlled entity to switch camera view");
			viewChanged = true;
			resumeAt = tick + 2;
			return true;
		}

		// Puts the local camera in third or first person on what the player controls; false when there is nothing to look through.
		static bool ChooseView(bool third)
		{
			IMyControllableEntity controlled = MyAPIGateway.Session.ControlledObject;
			IMyEntity entity = controlled != null ? controlled.Entity
				: (MyAPIGateway.Session.Player != null ? (IMyEntity)MyAPIGateway.Session.Player.Character : null);
			if (entity == null)
				return false;
			if (third)
				MyAPIGateway.Session.SetCameraController(MyCameraControllerEnum.ThirdPersonSpectator, entity);
			else
			{
				MyAPIGateway.Session.SetCameraController(MyCameraControllerEnum.Entity, entity);
				if (MyAPIGateway.Session.CameraController != null)
					MyAPIGateway.Session.CameraController.IsInFirstPersonView = true;
			}
			return true;
		}

		static object ReadWaypoints(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			IMyCubeBlock fat = slim == null ? null : slim.FatBlock;
			if (fat == null) return null;
			var rc = fat as IMyRemoteControl;
			if (rc != null)
			{
				var list = new List<MyWaypointInfo>();
				rc.GetWaypointInfo(list);
				return (double)list.Count;
			}
			var fm = fat as IMyFlightMovementBlock;
			if (fm != null)
			{
				var list = new List<IMyAutopilotWaypoint>();
				fm.GetWaypoints(list);
				return (double)list.Count;
			}
			var pr = fat as IMyPathRecorderBlock;
			IMyPathRecorderComponent prc;
			if (pr != null && pr.Components.TryGet(out prc))
			{
				var list = new List<IMyAutopilotWaypoint>();
				prc.GetWaypoints(list);
				return (double)list.Count;
			}
			return null;
		}

		bool WriteMonitor(object item, string arg, string val)
		{
			var slim = item as IMySlimBlock;
			var ev = slim == null ? null : slim.FatBlock as IMyEventControllerBlock;
			if (ev == null) return false;
			var gui = ev.SelectedEvent as IMyEventComponentWithGui;
			if (gui == null)
				throw new Exception("event controller has no active event with a block list");
			Target found = Find(val);
			if (found.Blocks == null || found.Blocks.Count == 0)
				throw new Exception("monitor= requires block target(s): " + val);
			var list = new List<IMyTerminalBlock>();
			foreach (IMySlimBlock b in found.Blocks)
			{
				var t = b.FatBlock as IMyTerminalBlock;
				if (t != null) list.Add(t);
			}
			gui.AddBlocks(list);
			gui.RefreshDetailedInfo();
			return true;
		}

		static object ReadChannel(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			var tr = slim == null ? null : slim.FatBlock as IMyTransponder;
			return tr == null ? null : (object)(double)tr.Channel;
		}

		static bool WriteChannel(object item, string arg, string val)
		{
			var slim = item as IMySlimBlock;
			var tr = slim == null ? null : slim.FatBlock as IMyTransponder;
			if (tr == null) return false;
			tr.Channel = (int)Number(val);
			return true;
		}

		static object ReadSteer(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			var ms = slim == null ? null : slim.FatBlock as IMyMotorSuspension;
			return ms == null ? null : (object)(double)ms.SteeringOverride;
		}

		static bool WriteSteer(object item, string arg, string val)
		{
			var slim = item as IMySlimBlock;
			var ms = slim == null ? null : slim.FatBlock as IMyMotorSuspension;
			if (ms == null) return false;
			ms.SteeringOverride = (float)Number(val);
			return true;
		}

		static object ReadPropulsion(object item, string arg)
		{
			var slim = item as IMySlimBlock;
			var ms = slim == null ? null : slim.FatBlock as IMyMotorSuspension;
			return ms == null ? null : (object)(double)ms.PropulsionOverride;
		}

		static bool WritePropulsion(object item, string arg, string val)
		{
			var slim = item as IMySlimBlock;
			var ms = slim == null ? null : slim.FatBlock as IMyMotorSuspension;
			if (ms == null) return false;
			ms.PropulsionOverride = (float)Number(val);
			return true;
		}

		static object ReadAirtight(object item, string arg)
		{
			var grid = item as IMyCubeGrid;
			if (grid == null) return null;
			return grid.IsRoomAtPositionAirtight(Vector3I.Round(Vector(arg)));
		}
	}
}
