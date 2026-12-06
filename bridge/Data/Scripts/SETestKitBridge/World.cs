using System;
using System.Collections.Generic;
using System.Globalization;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Components;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character.Components;
using Sandbox.Game.EntityComponents;
using Sandbox.ModAPI;
using SpaceEngineers.Game.ModAPI;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.Entity.UseObject;
using VRage.Game.ModAPI;
using VRage.Game.ModAPI.Interfaces;
using VRage.Game.ObjectBuilders.Components;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRage.Utils;
using VRage.Voxels;
using VRageMath;

namespace SETestKitBridge
{
	/// <summary>Characters, combat, NPCs, weather, voxels, safe zones, GPS and event recording.</summary>
	public partial class Bridge
	{
		static readonly string[] EventKinds = { "damage", "projectile", "missile", "explosion", "trigger", "consume" };
		static Bridge worldActive;
		static bool worldStaticHooked;

		readonly Dictionary<string, List<string>> eventLogs = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
		readonly HashSet<string> eventRecording = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		readonly HashSet<string> eventHooked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		readonly HashSet<string> triggers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		partial void AddWorld()
		{
			worldActive = this;

			// ---- character stats and state -------------------------------------------------------------
			Adds("health", "character health (0-100)",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					return ch == null ? null : (object)(double)ch.Integrity;
				},
				(item, arg, text) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return false;
					float v = (float)Number(text);
					MyCharacterStatComponent cs = ch.Components.Get<MyCharacterStatComponent>();
					if (cs != null && cs.Health != null) cs.Health.Value = v;
					else MyVisualScriptLogicProvider.SetPlayersHealth(PlayerIdOf(ch), v);
					return true;
				});

			Adds("oxygen", "suit oxygen fill (0-1)",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					return ch == null ? null : (object)(double)ch.GetSuitGasFillLevel(MyResourceDistributorComponent.OxygenId);
				},
				(item, arg, text) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return false;
					float v = (float)Number(text);
					MyCharacterOxygenComponent ox = ch.Components.Get<MyCharacterOxygenComponent>();
					if (ox != null) ox.SuitOxygenLevel = v;
					else MyVisualScriptLogicProvider.SetPlayersOxygenLevel(PlayerIdOf(ch), v);
					return true;
				});

			Adds("hydrogen", "suit hydrogen fill (0-1)",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					return ch == null ? null : (object)(double)ch.GetSuitGasFillLevel(MyResourceDistributorComponent.HydrogenId);
				},
				(item, arg, text) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return false;
					float v = (float)Number(text);
					MyCharacterOxygenComponent ox = ch.Components.Get<MyCharacterOxygenComponent>();
					if (ox != null)
					{
						MyDefinitionId h2 = MyResourceDistributorComponent.HydrogenId;
						ox.UpdateStoredGasLevel(ref h2, v);
					}
					else MyVisualScriptLogicProvider.SetPlayersHydrogenLevel(PlayerIdOf(ch), v);
					return true;
				});

			Adds("energy", "suit energy level (0-1)",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					return ch == null ? null : (object)(double)ch.SuitEnergyLevel;
				},
				(item, arg, text) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return false;
					MyVisualScriptLogicProvider.SetPlayersEnergyLevel(PlayerIdOf(ch), (float)Number(text));
					return true;
				});

			Adds("food", "character food stat (0-100, survival only)",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return null;
					MyCharacterStatComponent cs = ch.Components.Get<MyCharacterStatComponent>();
					return (double)(cs != null && cs.Food != null ? cs.Food.Value : -1f);
				},
				(item, arg, text) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return false;
					MyCharacterStatComponent cs = ch.Components.Get<MyCharacterStatComponent>();
					if (cs == null || cs.Food == null)
						throw new Exception("food stat is not active (requires Survival mode)");
					cs.Food.Value = (float)Number(text);
					return true;
				});

			Adds("radiation", "character radiation level (0-100)",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return null;
					MyCharacterStatComponent cs = ch.Components.Get<MyCharacterStatComponent>();
					return (double)(cs != null && cs.Radiation != null ? cs.Radiation.Value : -1f);
				},
				(item, arg, text) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return false;
					MyCharacterStatComponent cs = ch.Components.Get<MyCharacterStatComponent>();
					if (cs == null || cs.Radiation == null)
						throw new Exception("radiation stat is not active on this character");
					cs.Radiation.Value = (float)Number(text);
					return true;
				});

			Adds("radimmunity", "character radiation immunity (0-100)",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return null;
					MyCharacterStatComponent cs = ch.Components.Get<MyCharacterStatComponent>();
					return (double)(cs != null && cs.RadiationImmunity != null ? cs.RadiationImmunity.Value : -1f);
				},
				(item, arg, text) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return false;
					MyCharacterStatComponent cs = ch.Components.Get<MyCharacterStatComponent>();
					if (cs == null || cs.RadiationImmunity == null)
						throw new Exception("radiation immunity stat is not active on this character");
					cs.RadiationImmunity.Value = (float)Number(text);
					return true;
				});

			Adds("helmet", "character suit helmet closed",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					return ch == null ? null : (object)ch.EnabledHelmet;
				},
				(item, arg, text) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return false;
					if (ch.EnabledHelmet != Bool(text)) ch.SwitchHelmet();
					return true;
				});

			Adds("jetpack", "character jetpack turned on",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return null;
					MyCharacterJetpackComponent jp = ch.Components.Get<MyCharacterJetpackComponent>();
					return jp != null && jp.TurnedOn;
				},
				(item, arg, text) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return false;
					MyCharacterJetpackComponent jp = ch.Components.Get<MyCharacterJetpackComponent>();
					if (jp == null) throw new Exception("character has no jetpack");
					if (jp.TurnedOn != Bool(text)) ch.SwitchThrusts();
					return true;
				});

			Adds("dampeners", "character suit inertial dampeners",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					return ch == null ? null : (object)ch.EnabledDamping;
				},
				(item, arg, text) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return false;
					if (ch.EnabledDamping != Bool(text)) ch.SwitchDamping();
					return true;
				});

			Adds("lights", "character suit lights",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					return ch == null ? null : (object)ch.EnabledLights;
				},
				(item, arg, text) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return false;
					if (ch.EnabledLights != Bool(text)) ch.SwitchLights();
					return true;
				});

			Adds("sprint", "whether the character can sprint",
				(item, arg) => { var ch = item as IMyCharacter; return ch == null ? null : (object)ch.CanSprint; });

			Adds("speeddebuff", "sets character movement speed debuff multiplier (write-only)", null,
				(item, arg, text) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return false;
					ch.SetCharacterSpeedDebuff((float)Number(text));
					return true;
				});

			Adds("dead", "whether the character is dead",
				(item, arg) => { var ch = item as IMyCharacter; return ch == null ? null : (object)ch.IsDead; });

			Adds("bot", "whether the character is a bot",
				(item, arg) => { var ch = item as IMyCharacter; return ch == null ? null : (object)IsBotCharacter(ch); });

			Adds("movement", "character current movement state",
				(item, arg) => { var ch = item as IMyCharacter; return ch == null ? null : ch.CurrentMovementState.ToString(); });

			Adds("grounded", "whether a character is standing or crouching on the ground",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return null;
					if (ch.IsDead) return false;
					int mode = (ushort)ch.CurrentMovementState & 0xF;
					return mode == 0 || mode == 2;
				});

			Adds("tool", "character equipped hand tool or weapon",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return null;
					if (ch.EquippedTool == null) return "none";
					var hand = ch.EquippedTool as IMyHandheldGunObject<MyDeviceBase>;
					if (hand != null && hand.PhysicalItemDefinition != null)
						return hand.PhysicalItemDefinition.Id.SubtypeName;
					return ch.EquippedTool.GetType().Name;
				});

			Adds("seat", "cockpit or cryo chamber the character occupies",
				(item, arg) => { var ch = item as IMyCharacter; return ch == null ? null : LabelOf(ch.UsingEntity); });

			Adds("sheltered", "whether the character is sheltered from environmental hazards",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return null;
					IMyHazardReceiver hr = HazardOf(ch);
					return hr != null && !hr.CanBeAffected();
				});

			Adds("lockdist", "distance to the character's locked target, or -1 if none",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return null;
					MyTargetLockingComponent tlc = ch.Components.Get<MyTargetLockingComponent>();
					if (tlc != null && tlc.IsTargetLocked && !float.IsNaN(tlc.DistanceToLockedTarget))
						return (double)tlc.DistanceToLockedTarget;
					IMyDistanceToLockedTarget dl;
					if (ch.Components.TryGet(out dl) && !float.IsNaN(dl.DistanceToLockedTarget))
						return (double)dl.DistanceToLockedTarget;
					return -1.0;
				});

			Adds("envoxygen", "ambient oxygen level outside the character",
				(item, arg) => { var ch = item as IMyCharacter; return ch == null ? null : (object)(double)ch.EnvironmentOxygenLevel; });

			Adds("roomoxygen", "oxygen level at the character (pressurized room or atmosphere)",
				(item, arg) => { var ch = item as IMyCharacter; return ch == null ? null : (object)(double)ch.OxygenLevel; });

			Adds("buffs", "active survival buffs and levels on the character",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return null;
					IMySurvivalBuffsProgression bp;
					if (!ch.Components.TryGet(out bp)) return "none";
					var list = new List<string>();
					foreach (IMySurvivalBuff b in bp.GetActiveBuffs())
						list.Add(b.NameId.String + "=" + b.Level);
					return list.Count == 0 ? "none" : string.Join(",", list);
				});

			Adds("buff:", "survival buff level on the character by name",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return null;
					IMySurvivalBuff buff = FindBuff(ch, arg, false);
					return buff == null ? -1.0 : (double)buff.Level;
				},
				(item, arg, text) =>
				{
					var ch = item as IMyCharacter;
					if (ch == null) return false;
					IMySurvivalBuff buff = FindBuff(ch, arg, true);
					buff.Level = (int)Number(text);
					return true;
				});

			// ---- ownership, damage modifiers, seating, environment probes ------------------------------
			Adds("dmgmod", "general damage multiplier on a character (writable on character, grid or block)",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					return ch == null ? null : (object)(double)ch.CharacterGeneralDamageModifier;
				},
				(item, arg, text) =>
				{
					float v = (float)Number(text);
					var ch = item as IMyCharacter;
					if (ch != null) { ch.CharacterGeneralDamageModifier = v; return true; }
					var grid = item as IMyCubeGrid;
					if (grid != null) { MyVisualScriptLogicProvider.SetGridGeneralDamageModifier(EnsureName(grid), v); return true; }
					var slim = item as IMySlimBlock;
					if (slim != null && slim.FatBlock != null) { MyVisualScriptLogicProvider.SetBlockGeneralDamageModifier(EnsureName(slim.FatBlock), v); return true; }
					return false;
				});

			Adds("destructible", "whether a grid's blocks can be damaged",
				(item, arg) =>
				{
					var grid = item as MyCubeGrid;
					return grid == null ? null : (object)grid.DestructibleBlocks;
				},
				(item, arg, text) =>
				{
					var grid = item as IMyCubeGrid;
					if (grid == null) return false;
					MyVisualScriptLogicProvider.SetGridDestructible(EnsureName(grid), Bool(text));
					return true;
				});

			Adds("immune", "whether a grid is immune to damage",
				(item, arg) =>
				{
					var grid = item as MyCubeGrid;
					return grid == null ? null : (object)grid.Immune;
				},
				(item, arg, text) =>
				{
					var grid = item as IMyCubeGrid;
					if (grid == null) return false;
					MyVisualScriptLogicProvider.SetGridImmune(EnsureName(grid), Bool(text));
					return true;
				});

			Adds("seated", "character seated in a cockpit or cryo chamber (set player/bot or none)",
				(item, arg) =>
				{
					var cockpit = FatOf<IMyCockpit>(item);
					if (cockpit == null) return null;
					return LabelOf(cockpit.Pilot);
				},
				(item, arg, text) =>
				{
					var cockpit = FatOf<IMyCockpit>(item);
					if (cockpit == null) return false;
					if (Same(text, "none") || Same(text, "false"))
						cockpit.RemovePilot();
					else
					{
						var ch = Find(text).Entity as IMyCharacter;
						if (ch == null) throw new Exception("'" + text + "' is not a character");
						Seat(cockpit, ch);
					}
					return true;
				});

			Adds("temp", "outside temperature on a character or at a target/world position",
				(item, arg) =>
				{
					var ch = item as IMyCharacter;
					if (ch != null) return (double)ch.GetOutsideTemperature();
					Vector3D pos;
					return TryPositionOf(item, out pos) ? (object)(double)MyVisualScriptLogicProvider.GetTemperatureInPoint(pos) : null;
				});

			Adds("o2", "oxygen level at a position (room pressurization or planet atmosphere)",
				(item, arg) =>
				{
					Vector3D pos;
					return TryPositionOf(item, out pos) ? (object)(double)MyAPIGateway.Session.OxygenProviderSystem.GetOxygenInPoint(pos) : null;
				});

			Adds("air", "planet air density at a position",
				(item, arg) =>
				{
					Vector3D pos;
					if (!TryPositionOf(item, out pos)) return null;
					MyPlanet p = MyGamePruningStructure.GetClosestPlanet(pos);
					return (double)(p != null ? p.GetAirDensity(pos) : 0f);
				});

			Adds("wind", "planet wind speed at a position",
				(item, arg) =>
				{
					Vector3D pos;
					if (!TryPositionOf(item, out pos)) return null;
					MyPlanet p = MyGamePruningStructure.GetClosestPlanet(pos);
					return (double)(p != null ? p.GetWindSpeed(pos) : 0f);
				});

			Adds("dark", "whether a position is on the dark side of the closest planet",
				(item, arg) =>
				{
					Vector3D pos;
					if (!TryPositionOf(item, out pos)) return null;
					MyPlanet p = MyGamePruningStructure.GetClosestPlanet(pos);
					return p != null && MyVisualScriptLogicProvider.IsOnDarkSide(p, pos);
				});

			Adds("underground", "whether a position is underground on the closest planet",
				(item, arg) =>
				{
					Vector3D pos;
					if (!TryPositionOf(item, out pos)) return null;
					MyPlanet p = MyGamePruningStructure.GetClosestPlanet(pos);
					return p != null && p.IsUnderGround(pos);
				});

			Adds("safezone.allowed:", "whether a safe zone action (Damage, Shooting, Building, etc.) is allowed at a position",
				(item, arg) =>
				{
					Vector3D pos;
					if (!TryPositionOf(item, out pos)) return null;
					MySafeZoneAction action = Choice<MySafeZoneAction>(arg);
					return MySessionComponentSafeZones.IsActionAllowed(pos, action);
				});

			// ---- weapons, turrets, CTC, warheads, EMP, safe zones, claims, drones, farms ---------------
			Adds("shooting", "whether a weapon block is firing",
				(item, arg) =>
				{
					var gun = FatOf<IMyUserControllableGun>(item);
					return gun == null ? null : (object)gun.IsShooting;
				},
				(item, arg, text) =>
				{
					var gun = FatOf<IMyUserControllableGun>(item);
					if (gun == null) return false;
					gun.Shoot = Bool(text);
					return true;
				});

			Adds("ammo", "total ammunition count in a weapon or equipped hand gun (set selects ammo magazine on ship weapons)",
				(item, arg) =>
				{
					var gunObj = FatOf<IMyGunObject<MyDeviceBase>>(item);
					if (gunObj != null) return (double)gunObj.GetTotalAmmunitionAmount();
					var ch = item as IMyCharacter;
					var hand = ch != null ? ch.EquippedTool as IMyGunObject<MyDeviceBase> : null;
					if (hand == null) return null;
					int total = hand.GetAmmunitionAmount();
					var held = ch.EquippedTool as IMyHandheldGunObject<MyDeviceBase>;
					var wid = held == null ? null : held.PhysicalItemDefinition as MyWeaponItemDefinition;
					MyWeaponDefinition wdef = wid == null ? null : MyDefinitionManager.Static.GetWeaponDefinition(wid.WeaponDefinitionId);
					if (wdef != null && wdef.AmmoMagazinesId != null)
						foreach (MyDefinitionId magId in wdef.AmmoMagazinesId)
						{
							MyAmmoMagazineDefinition mag = MyDefinitionManager.Static.GetAmmoMagazineDefinition(magId);
							if (mag != null) total += (int)Amount(ch, magId) * mag.Capacity;
						}
					else
						total = hand.GetTotalAmmunitionAmount();
					return (double)total;
				},
				(item, arg, text) =>
				{
					var gun = FatOf<IMyUserControllableGun>(item);
					if (gun == null) return false;
					gun.SelectedAmmoType = Item(text.IndexOf('/') < 0 ? "AmmoMagazine/" + text : text);
					return true;
				});

			Adds("target", "current target of a turret, turret controller or ship controller lock",
				(item, arg) =>
				{
					var turret = FatOf<IMyLargeTurretBase>(item);
					if (turret != null) return turret.HasTarget ? LabelOf(turret.Target) : "none";
					var ctc = FatOf<IMyTurretControlBlock>(item);
					if (ctc != null) return ctc.HasTarget ? LabelOf(ctc.Target) : "none";
					var sc = FatOf<IMyShipController>(item);
					if (sc != null)
					{
						MyTargetLockingComponent tlc = sc.Pilot != null ? sc.Pilot.Components.Get<MyTargetLockingComponent>() : null;
						return tlc != null && tlc.IsTargetLocked ? LabelOf(tlc.TargetEntity) : "none";
					}
					return null;
				},
				(item, arg, text) =>
				{
					var turret = FatOf<IMyLargeTurretBase>(item);
					if (turret != null)
					{
						if (Same(text, "none")) turret.ResetTargetingToDefault();
						else
						{
							Target vt = Find(text);
							IMyEntity ve = vt.Blocks != null && vt.Blocks[0].FatBlock != null ? (IMyEntity)vt.Blocks[0].FatBlock : vt.Entity;
							turret.TrackTarget(ve);
						}
						return true;
					}
					var ctc = FatOf<IMyTurretControlBlock>(item);
					if (ctc != null)
					{
						if (Same(text, "none")) ctc.SetTarget(null);
						else
						{
							Target vt = Find(text);
							IMyEntity ve = vt.Blocks != null && vt.Blocks[0].FatBlock != null ? (IMyEntity)vt.Blocks[0].FatBlock : vt.Entity;
							ctc.TrackTarget(ve);
						}
						return true;
					}
					var sc = FatOf<IMyShipController>(item);
					if (sc != null)
					{
						MyTargetLockingComponent tlc = sc.Pilot != null ? sc.Pilot.Components.Get<MyTargetLockingComponent>() : null;
						if (Same(text, "none"))
						{
							if (tlc != null) tlc.ReleaseTargetLock();
							sc.SetLockedTarget((IMyCubeGrid)null);
							return true;
						}
						IMyEntity victim = Find(text).Entity;
						if (victim is IMyCubeGrid) sc.SetLockedTarget((IMyCubeGrid)victim);
						else if (victim is IMyCharacter) sc.SetLockedTarget((IMyCharacter)victim);
						else throw new Exception("target lock requires a grid or character");
						if (tlc != null)
							tlc.OnControlledEntityChanged(null, sc as Sandbox.Game.Entities.IMyControllableEntity);
						return true;
					}
					return false;
				});

			Adds("hastarget", "whether a turret, turret controller or ship controller has a target",
				(item, arg) =>
				{
					var turret = FatOf<IMyLargeTurretBase>(item);
					if (turret != null) return turret.HasTarget;
					var ctc = FatOf<IMyTurretControlBlock>(item);
					if (ctc != null) return ctc.HasTarget;
					var sc = FatOf<IMyShipController>(item);
					if (sc != null)
					{
						MyTargetLockingComponent tlc = sc.Pilot != null ? sc.Pilot.Components.Get<MyTargetLockingComponent>() : null;
						return tlc != null && tlc.IsTargetLocked;
					}
					return null;
				});

			Adds("aimed", "whether a turret or turret controller is aimed at its target",
				(item, arg) =>
				{
					var turret = FatOf<IMyLargeTurretBase>(item);
					if (turret != null) return turret.IsAimed;
					var ctc = FatOf<IMyTurretControlBlock>(item);
					if (ctc != null) return ctc.IsAimed;
					return null;
				});

			Adds("targeting", "subsystem targeting group on a turret or turret controller",
				(item, arg) =>
				{
					var turret = FatOf<IMyLargeTurretBase>(item);
					if (turret != null) return string.IsNullOrEmpty(turret.GetTargetingGroup()) ? "default" : turret.GetTargetingGroup();
					var ctc = FatOf<IMyTurretControlBlock>(item);
					if (ctc != null) return string.IsNullOrEmpty(ctc.GetTargetingGroup()) ? "default" : ctc.GetTargetingGroup();
					return null;
				},
				(item, arg, text) =>
				{
					string group = Same(text, "default") || Same(text, "none") ? "" : text;
					var turret = FatOf<IMyLargeTurretBase>(item);
					if (turret != null) { turret.SetTargetingGroup(group); return true; }
					var ctc = FatOf<IMyTurretControlBlock>(item);
					if (ctc != null) { ctc.SetTargetingGroup(group); return true; }
					return false;
				});

			Adds("azimuth", "turret or custom turret controller azimuth angle in radians",
				(item, arg) =>
				{
					var t = FatOf<IMyLargeTurretBase>(item);
					if (t != null) return (double)t.Azimuth;
					var c = FatOf<IMyTurretControlBlock>(item);
					return c == null ? null : (object)(c.AzimuthRotor != null ? (double)c.AzimuthRotor.Angle : 0.0);
				},
				(item, arg, text) =>
				{
					var t = FatOf<IMyLargeTurretBase>(item);
					if (t == null) return false;
					t.EnableIdleRotation = false;
					t.SyncEnableIdleRotation();
					t.Azimuth = (float)Number(text);
					t.SyncAzimuth();
					return true;
				});

			Adds("elevation", "turret or custom turret controller elevation angle in radians",
				(item, arg) =>
				{
					var t = FatOf<IMyLargeTurretBase>(item);
					if (t != null) return (double)t.Elevation;
					var c = FatOf<IMyTurretControlBlock>(item);
					return c == null ? null : (object)(c.ElevationRotor != null ? (double)c.ElevationRotor.Angle : 0.0);
				},
				(item, arg, text) =>
				{
					var t = FatOf<IMyLargeTurretBase>(item);
					if (t == null) return false;
					t.EnableIdleRotation = false;
					t.SyncEnableIdleRotation();
					t.Elevation = (float)Number(text);
					t.SyncElevation();
					return true;
				});

			Adds("ctc.azimuth", "azimuth rotor assigned to a custom turret controller",
				(item, arg) => { var c = FatOf<IMyTurretControlBlock>(item); return c == null ? null : (c.AzimuthRotor != null ? c.AzimuthRotor.CustomName : "none"); },
				(item, arg, text) =>
				{
					var c = FatOf<IMyTurretControlBlock>(item);
					if (c == null) return false;
					c.AzimuthRotor = Same(text, "none") ? null : FindBlock<IMyMotorStator>(text);
					return true;
				});

			Adds("ctc.elevation", "elevation rotor assigned to a custom turret controller",
				(item, arg) => { var c = FatOf<IMyTurretControlBlock>(item); return c == null ? null : (c.ElevationRotor != null ? c.ElevationRotor.CustomName : "none"); },
				(item, arg, text) =>
				{
					var c = FatOf<IMyTurretControlBlock>(item);
					if (c == null) return false;
					c.ElevationRotor = Same(text, "none") ? null : FindBlock<IMyMotorStator>(text);
					return true;
				});

			Adds("ctc.camera", "camera assigned to a custom turret controller",
				(item, arg) => { var c = FatOf<IMyTurretControlBlock>(item); return c == null ? null : (c.Camera != null ? c.Camera.CustomName : "none"); },
				(item, arg, text) =>
				{
					var c = FatOf<IMyTurretControlBlock>(item);
					if (c == null) return false;
					c.Camera = Same(text, "none") ? null : FindBlock<IMyCameraBlock>(text);
					return true;
				});

			Adds("ctc.tools", "weapons or tools assigned to a custom turret controller (set adds a block or clears)",
				(item, arg) =>
				{
					var c = FatOf<IMyTurretControlBlock>(item);
					if (c == null) return null;
					var tools = new List<Sandbox.ModAPI.Ingame.IMyFunctionalBlock>();
					c.GetTools(tools);
					return tools.Count == 0 ? "none" : string.Join(",", tools.ConvertAll(t => t.CustomName));
				},
				(item, arg, text) =>
				{
					var c = FatOf<IMyTurretControlBlock>(item);
					if (c == null) return false;
					if (Same(text, "none") || Same(text, "clear")) c.ClearTools();
					else c.AddTool(FindBlock<IMyFunctionalBlock>(text));
					return true;
				});

			Adds("armed", "whether a warhead is armed",
				(item, arg) => { var w = FatOf<IMyWarhead>(item); return w == null ? null : (object)w.IsArmed; },
				(item, arg, text) => { var w = FatOf<IMyWarhead>(item); if (w == null) return false; w.IsArmed = Bool(text); return true; });

			Adds("countdown", "warhead or EMP countdown seconds (set >0 to start, 0 to stop)",
				(item, arg) =>
				{
					var w = FatOf<IMyWarhead>(item);
					if (w != null) return w.IsCountingDown ? (double)w.DetonationTime : 0.0;
					IMyEmpEntityComponent emp;
					var slim = item as IMySlimBlock;
					if (slim != null && slim.FatBlock != null && slim.FatBlock.Components.TryGet(out emp))
						return emp.IsCountingDown ? (double)emp.Countdown : 0.0;
					return null;
				},
				(item, arg, text) =>
				{
					var w = FatOf<IMyWarhead>(item);
					if (w != null)
					{
						if (Same(text, "false") || Same(text, "off") || Number(text) <= 0) w.StopCountdown();
						else { w.DetonationTime = (float)Number(text); w.IsArmed = true; w.StartCountdown(); }
						return true;
					}
					IMyEmpEntityComponent emp;
					var slim = item as IMySlimBlock;
					if (slim != null && slim.FatBlock != null && slim.FatBlock.Components.TryGet(out emp))
					{
						if (Same(text, "false") || Same(text, "off") || Number(text) <= 0) emp.StopCountdown();
						else { emp.Countdown = (float)Number(text); emp.StartCountdown(); }
						return true;
					}
					return false;
				});

			Adds("safezone", "whether a safe zone or safe zone block is enabled",
				(item, arg) =>
				{
					var szb = FatOf<IMySafeZoneBlock>(item);
					if (szb != null) return szb.IsSafeZoneEnabled();
					var sz = item as MySafeZone;
					return sz == null ? null : (object)sz.Enabled;
				},
				(item, arg, text) =>
				{
					var szb = FatOf<IMySafeZoneBlock>(item);
					if (szb != null) { szb.EnableSafeZone(Bool(text)); return true; }
					var sz = item as MySafeZone;
					if (sz == null) return false;
					var ob = (MyObjectBuilder_SafeZone)sz.GetObjectBuilder(false);
					ob.Enabled = Bool(text);
					MySessionComponentSafeZones.RequestUpdateSafeZone(ob);
					return true;
				});

			Adds("sz.radius", "safe zone sphere radius in metres",
				(item, arg) => { var sz = item as MySafeZone; return sz == null ? null : (object)(double)sz.Radius; },
				(item, arg, text) =>
				{
					var sz = item as MySafeZone;
					if (sz == null) return false;
					var ob = (MyObjectBuilder_SafeZone)sz.GetObjectBuilder(false);
					ob.Radius = (float)Number(text);
					MySessionComponentSafeZones.RequestUpdateSafeZone(ob);
					return true;
				});

			Adds("sz.actions", "actions allowed inside a safe zone (None, Damage, Shooting, Building, All, or comma-separated)",
				(item, arg) => { var sz = item as MySafeZone; return sz == null ? null : sz.AllowedActions.ToString(); },
				(item, arg, text) =>
				{
					var sz = item as MySafeZone;
					if (sz == null) return false;
					MySafeZoneAction flags = 0;
					if (!Same(text, "none") && text != "0")
						foreach (string part in text.Split(','))
							flags |= Choice<MySafeZoneAction>(part.Trim());
					var ob = (MyObjectBuilder_SafeZone)sz.GetObjectBuilder(false);
					ob.AllowedActions = flags;
					MySessionComponentSafeZones.RequestUpdateSafeZone(ob);
					return true;
				});

			Adds("claim", "NPC grid claim timer seconds remaining (-1 if unregistered; set on, off, or elapsed frames)",
				(item, arg) =>
				{
					var grid = item as IMyCubeGrid;
					if (grid == null) return null;
					IMyNPCGridClaimSessionComponent cl;
					if (!MyAPIGateway.Session.TryGetComponentByInterfaceType(out cl)) return -1.0;
					TimeSpan? rem = cl.GetTimeRemaining(grid.EntityId);
					return rem.HasValue ? rem.Value.TotalSeconds : -1.0;
				},
				(item, arg, text) =>
				{
					var grid = item as IMyCubeGrid;
					if (grid == null) return false;
					IMyNPCGridClaimSessionComponent cl;
					if (!MyAPIGateway.Session.TryGetComponentByInterfaceType(out cl))
						throw new Exception("NPC grid claim component is not available");
					if (Same(text, "on") || Same(text, "true") || Same(text, "register"))
					{
						var cg = grid as MyCubeGrid;
						if (cg != null) cg.IsNpcSpawnedGrid = true;
						cl.RequestRegisterGrid(grid.EntityId);
						cl.RequestSetFramesElapsed(grid.EntityId, 0);
					}
					else if (Same(text, "off") || Same(text, "false") || Same(text, "unregister")) cl.RequestUnregisterGrid(grid.EntityId);
					else cl.RequestSetFramesElapsed(grid.EntityId, (int)Number(text));
					return true;
				});

			Adds("drone", "drone AI behavior preset on a grid (set preset name to enable)",
				(item, arg) =>
				{
					var grid = item as IMyCubeGrid;
					if (grid == null) return null;
					string n = grid.Name;
					if (string.IsNullOrEmpty(n) || !MyVisualScriptLogicProvider.DroneHasAI(n)) return "none";
					return MyVisualScriptLogicProvider.DroneGetCurrentAIBehavior(n);
				},
				(item, arg, text) =>
				{
					var grid = item as IMyCubeGrid;
					if (grid == null) return false;
					MyVisualScriptLogicProvider.SetDroneBehaviourFull(EnsureName(grid), text, true, true);
					return true;
				});

			// ---- world environment, time, GPS, counts, voxels, events ----------------------------------
			Adds("weather", "weather at the player (set subtype name or clear)",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					string w = MyAPIGateway.Session.WeatherEffects.GetWeather(HerePos());
					return string.IsNullOrEmpty(w) ? "Clear" : w;
				},
				(item, arg, text) =>
				{
					if (!(item is IMySession)) return false;
					Vector3D pos = HerePos();
					if (Same(text, "clear") || Same(text, "none"))
						MyAPIGateway.Session.WeatherEffects.RemoveWeather(pos);
					else
					{
						if (!MyAPIGateway.Session.WeatherEffects.SetWeather(text, 5000f, pos, false, Vector3D.Zero, 600, 1f))
						{
							var known = new List<string>();
							foreach (MyDefinitionBase def in MyDefinitionManager.Static.GetAllDefinitions())
								if (def is MyWeatherEffectDefinition) known.Add(def.Id.SubtypeName);
							throw new Mistake("no weather '" + text + "'; close to it: " + Close(text, known));
						}
					}
					return true;
				});

			Adds("weather.intensity", "weather intensity at the player",
				(item, arg) => item is IMySession ? (object)(double)MyAPIGateway.Session.WeatherEffects.GetWeatherIntensity(HerePos()) : null);
			Adds("weather.wind", "weather wind multiplier at the player",
				(item, arg) => item is IMySession ? (object)(double)MyAPIGateway.Session.WeatherEffects.GetWindMultiplier(HerePos()) : null);
			Adds("weather.solar", "weather solar multiplier at the player",
				(item, arg) => item is IMySession ? (object)(double)MyAPIGateway.Session.WeatherEffects.GetSolarMultiplier(HerePos()) : null);
			Adds("weather.temp", "weather temperature multiplier at the player",
				(item, arg) => item is IMySession ? (object)(double)MyAPIGateway.Session.WeatherEffects.GetTemperatureMultiplier(HerePos()) : null);
			Adds("weather.o2", "weather oxygen multiplier at the player",
				(item, arg) => item is IMySession ? (object)(double)MyAPIGateway.Session.WeatherEffects.GetOxygenMultiplier(HerePos()) : null);

			Adds("time", "sun rotation time of day in hours (0-24; set hours, or day or night: the sun at its highest or lowest here)",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					float cycle = SunCycleMinutes();
					double hours = (MyVisualScriptLogicProvider.SunRotationGetCurrentTime() / cycle) * 24.0;
					hours = ((hours % 24.0) + 24.0) % 24.0;
					return hours;
				},
				(item, arg, text) =>
				{
					if (!(item is IMySession)) return false;
					float cycle = SunCycleMinutes();
					if (Same(text, "day") || Same(text, "night"))
					{
						bool wantDark = Same(text, "night");
						MyVisualScriptLogicProvider.SunRotationEnabled(true);
						MyPlanet planet = MyGamePruningStructure.GetClosestPlanet(HerePos());
						if (planet == null)
						{
							MyVisualScriptLogicProvider.SunRotationSetTime(wantDark ? 0f : cycle * 0.5f);
							resumeAt = tick + 2;
							return true;
						}
						// The twelve hours in turn, then the one with the sun highest or lowest.
						int step = -1, best = 0, nextTick = tick;
						double highest = double.MinValue;
						Vector3D up = Vector3D.Normalize(HerePos() - planet.PositionComp.GetPosition());
						WaitFor(() =>
						{
							if (tick < nextTick) return false;
							if (step == 12) return true;
							double height = Vector3D.Dot(MyVisualScriptLogicProvider.GetSunDirection(), up) * (wantDark ? -1 : 1);
							if (step >= 0 && height > highest)
							{
								highest = height;
								best = step;
							}
							step++;
							MyVisualScriptLogicProvider.SunRotationSetTime(cycle * (step < 12 ? step : best) / 12f);
							nextTick = tick + 2;
							return false;
						}, 5, "time=" + text);
						return true;
					}
					MyVisualScriptLogicProvider.SunRotationSetTime((float)(Number(text) / 24.0 * cycle));
					resumeAt = tick + 2;
					return true;
				});

			Adds("daylength", "sun rotation day length in seconds",
				(item, arg) => item is IMySession ? (object)(double)MyVisualScriptLogicProvider.SunRotationGetDayLength() : null,
				(item, arg, text) =>
				{
					if (!(item is IMySession)) return false;
					MyVisualScriptLogicProvider.SunRotationSetDayLength((float)Number(text));
					return true;
				});

			Adds("sun", "current sun direction vector",
				(item, arg) => item is IMySession ? Text(MyVisualScriptLogicProvider.GetSunDirection()) : null);

			Adds("gps", "names of the player's GPS markers",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					List<IMyGps> list = MyAPIGateway.Session.GPS.GetGpsList(PlayerId());
					return list.Count == 0 ? "none" : string.Join(",", list.ConvertAll(g => g.Name));
				});

			Adds("gps:", "coordinates of a named player GPS marker (set place to add/move, remove to delete)",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					IMyGps found = FindGps(PlayerId(), arg);
					return found == null ? "none" : Text(found.Coords);
				},
				(item, arg, text) =>
				{
					if (!(item is IMySession)) return false;
					long pid = PlayerId();
					IMyGps existing = FindGps(pid, arg);
					if (Same(text, "remove") || Same(text, "none"))
					{
						if (existing != null) MyAPIGateway.Session.GPS.RemoveGps(pid, existing);
						return true;
					}
					Vector3D pos = Site(text, 1, false).Translation;
					if (existing != null)
					{
						existing.Coords = pos;
						MyAPIGateway.Session.GPS.ModifyGps(pid, existing);
					}
					else
					{
						IMyGps g = MyAPIGateway.Session.GPS.Create(arg, "", pos, true, false);
						MyAPIGateway.Session.GPS.AddGps(pid, g);
					}
					return true;
				});

			Adds("bots", "number of living bot characters in the world",
				(item, arg) => item is IMySession ? (object)(double)CountEntities(e => e is IMyCharacter && IsBotCharacter((IMyCharacter)e) && !((IMyCharacter)e).IsDead) : null);
			Adds("meteors", "number of meteors currently in the world",
				(item, arg) => item is IMySession ? (object)(double)CountEntities(e => e is IMyMeteor) : null);
			Adds("floatings", "number of floating objects in the world",
				(item, arg) => item is IMySession ? (object)(double)CountEntities(e => e is IMyFloatingObject) : null);
			Adds("bags", "number of inventory bags in the world",
				(item, arg) => item is IMySession ? (object)(double)CountEntities(e => e is IMyInventoryBag) : null);
			Adds("safezones", "number of safe zones in the world",
				(item, arg) => item is IMySession ? (object)(double)MySessionComponentSafeZones.SafeZones.Count : null);
			Adds("match", "current match state",
				(item, arg) => item is IMySession ? (MyVisualScriptLogicProvider.GetMatchState() ?? "none") : null);

			Adds("voxel:", "voxel content (0-255) and material name at a place",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					byte content;
					string mat;
					ReadVoxelAt(VoxelPos(arg), out content, out mat);
					return content + " " + mat;
				});

			Adds("voxel.content:", "voxel solid content (0=air, 255=solid) at a place",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					byte content;
					string mat;
					ReadVoxelAt(VoxelPos(arg), out content, out mat);
					return (double)content;
				});

			Adds("voxel.mat:", "voxel material name at a place",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					byte content;
					string mat;
					ReadVoxelAt(VoxelPos(arg), out content, out mat);
					return mat;
				});

			Adds("events:", "recorded events for damage, projectile, missile, explosion, trigger or consume (set on, off or clear)",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					string kind = EventKind(arg);
					List<string> list;
					return eventLogs.TryGetValue(kind, out list) && list.Count > 0 ? string.Join("; ", list) : "none";
				},
				(item, arg, text) =>
				{
					if (!(item is IMySession)) return false;
					string kind = EventKind(arg);
					if (Same(text, "on") || Same(text, "start") || Same(text, "true"))
					{
						EnsureEventHook(kind);
						eventLogs[kind] = new List<string>();
						eventRecording.Add(kind);
					}
					else if (Same(text, "off") || Same(text, "stop") || Same(text, "false"))
						eventRecording.Remove(kind);
					else if (Same(text, "clear"))
						eventLogs[kind] = new List<string>();
					else throw new Exception("set events:" + kind + " to on, off, or clear");
					return true;
				});

			Adds("events.count:", "number of recorded events for damage, projectile, missile, explosion, trigger or consume",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					string kind = EventKind(arg);
					List<string> list;
					return (double)(eventLogs.TryGetValue(kind, out list) ? list.Count : 0);
				});

			// ---- commands ------------------------------------------------------------------------------
			On("char", "char <target> <consume|equip|shoot|stop|use|kill|respawn|buffstep|hazard|jump|crouch|jetpack|dampeners> [arg] [ticks=1]",
				"performs a character action: consume, equip/shoot tool, use block, kill, respawn, buffstep, hazard, or input (jump, crouch, jetpack, dampeners)",
				args =>
				{
					args.Need(2);
					int ticks = (int)Number(args.Option("ticks", "1"));
					string op = args[1].ToLowerInvariant();
					string arg = args.Count > 2 ? args[2] : "";
					if (op == "respawn")
					{
						IMyPlayer player = null;
						if (Same(args[0], "player"))
							player = MyAPIGateway.Session.Player;
						else
						{
							int joined;
							if (args[0].StartsWith("client") && int.TryParse(args[0] == "client" ? "1" : args[0].Substring(6), out joined) && joined > 0)
							{
								var players = new List<IMyPlayer>();
								MyAPIGateway.Players.GetPlayers(players, p => p.SteamUserId == MyAPIGateway.Multiplayer.ServerId + (ulong)joined);
								if (players.Count > 0) player = players[0];
							}
							else
							{
								var targetCh = Find(args[0]).Entity as IMyCharacter;
								if (targetCh == null) throw new Exception("'" + args[0] + "' is not a player character");
								player = PlayerOf(targetCh);
							}
						}
						if (player == null) throw new Absent("no player '" + args[0] + "'");
						MatrixD spot = Site(string.IsNullOrEmpty(arg) ? "here" : arg, 2, true);
						WaitFor(() => // a dead one comes back by themselves: see Paused
						{
							if (player.Character == null || player.Character.IsDead)
								return false;
							player.Character.SetWorldMatrix(spot);
							return true;
						}, 10, "player respawn");
						return;
					}
					var ch = Find(args[0]).Entity as IMyCharacter;
					if (ch == null) throw new Exception("'" + args[0] + "' is not a character");
					CharAction(ch, op, arg, ticks);
				});

			On("fire", "fire <target> <once|reload|detonate|emp|projectile> [arg]",
				"fires a weapon once, reloads it, detonates a warhead, discharges an EMP or launches a projectile",
				args =>
				{
					args.Need(2);
					string op = args[1].ToLowerInvariant();
					string arg = args.Count > 2 ? args[2] : "";
					Target target = Find(args[0]);
					if (target.Blocks == null) throw new Exception("name the weapon or block: " + args[0] + "/<block>");
					foreach (IMySlimBlock slim in target.Blocks)
						FireBlock(slim, op, arg);
					resumeAt = tick + 2;
				});

			On("summon", "summon <bot|item|meteor|shower|spawngroup|safezone|asteroid|planet> <name> [type] [at=<place>] [size=...] [faction=...] [grid=...]",
				"spawns a bot, floating item, meteor, meteor shower, spawn group, safe zone, asteroid or planet",
				args =>
				{
					string at = args.Option("at", "here");
					string sizeText = args.Option("size", "");
					string faction = args.Option("faction", "");
					string gridName = args.Option("grid", "");
					args.Need(2);
					string kind = args[0].ToLowerInvariant();
					string name = args[1];
					string type = args.Count > 2 ? args[2] : "";
					Summon(kind, name, type, at, sizeText, faction, gridName);
				});

			On("voxel", "voxel <cut|fill|paint|revert|crater> <place> [radius=5] [mat=<name>]",
				"modifies voxels in a sphere at a place",
				args =>
				{
					args.Need(2);
					string op = args[0].ToLowerInvariant();
					float radius = (float)Number(args.Option("radius", "5"));
					string matName = args.Option("mat", "");
					VoxelModify(op, VoxelPos(args[1]), radius, matName);
					resumeAt = tick + 60;
				});

			On("lightning", "lightning <place> [damage=0]",
				"strikes lightning at a place, with optional damage",
				args =>
				{
					args.Need(1);
					int dmg = (int)Number(args.Option("damage", "0"));
					Vector3D pos = Site(args[0], 1, false).Translation;
					MyAPIGateway.Session.WeatherEffects.CreateLightning(pos, new MyObjectBuilder_WeatherLightning
					{
						Damage = dmg,
						ExplosionRadius = 6f,
						MaxLife = 10,
						BoltLength = 2000f,
						BoltParts = 30,
						BoltRadius = 15f,
						BoltVariation = 25
					}, dmg > 0);
					resumeAt = tick + 2;
				});

			On("trigger", "trigger <add|remove> <name> [at=<place>] [radius=10]",
				"creates or removes an area trigger for events:trigger",
				args =>
				{
					string at = args.Option("at", "here");
					float radius = (float)Number(args.Option("radius", "10"));
					args.Need(2);
					string op = args[0].ToLowerInvariant();
					string name = args[1];
					if (op == "add")
					{
						Vector3D pos = Site(at, 1, false).Translation;
						MyVisualScriptLogicProvider.CreateAreaTriggerOnPosition(pos, radius, name);
						triggers.Add(name);
					}
					else if (op == "remove")
					{
						MyVisualScriptLogicProvider.RemoveTrigger(name);
						triggers.Remove(name);
					}
					else
						throw new Mistake("trigger action must be add or remove");
				});
		}

		// ---- character helpers ---------------------------------------------------------------------

		void CharAction(IMyCharacter ch, string op, string arg, int ticks)
		{
			switch (op)
			{
				case "consume":
					if (string.IsNullOrEmpty(arg)) throw new Mistake("usage: char <target> consume <ConsumableItem>");
					MyDefinitionId cid = Item(arg.IndexOf('/') < 0 ? "ConsumableItem/" + arg : arg);
					var inv = ch.GetInventory(0) as MyInventoryBase;
					if (inv == null) throw new Exception("character has no inventory");
					if (Amount(ch, cid) < 1) Give(ch, cid, 1);
					inv.ConsumeItem(cid, 1, ch.EntityId);
					resumeAt = tick + 2;
					return;
				case "equip":
					if (string.IsNullOrEmpty(arg)) throw new Mistake("usage: char <target> equip <PhysicalGunObject>");
					MyDefinitionId gid = Item(arg.IndexOf('/') < 0 ? "PhysicalGunObject/" + arg : arg);
					if (Amount(ch, gid) < 1) Give(ch, gid, 1);
					long pid = PlayerIdOf(ch);
					MyVisualScriptLogicProvider.SetToolbarSlotToItem(0, gid, pid);
					MyVisualScriptLogicProvider.SwitchToolbarToSlot(0, pid);
					WaitFor(() =>
					{
						var hand = ch.EquippedTool as IMyHandheldGunObject<MyDeviceBase>;
						return hand != null && hand.PhysicalItemDefinition != null && hand.PhysicalItemDefinition.Id == gid;
					}, 5, "equip " + arg);
					return;
				case "shoot":
					var gun = ch.EquippedTool as IMyGunObject<MyDeviceBase>;
					if (gun == null) throw new Exception("character has no equipped tool or weapon");
					MyShootActionEnum mode = Same(arg, "secondary") ? MyShootActionEnum.SecondaryAction : MyShootActionEnum.PrimaryAction;
					long shooter = PlayerIdOf(ch);
					MyGunStatusEnum status = MyGunStatusEnum.OK;
					bool shot = false;
					gun.BeginShoot(mode);
					if (gun.CanShoot(mode, shooter, out status))
					{
						gun.Shoot(mode, (Vector3)ch.GetHeadMatrix(true).Forward, null);
						shot = true;
					}
					int leftShoot = Math.Max(1, ticks) - 1;
					if (leftShoot > 0)
					{
						WaitFor(() =>
						{
							if (leftShoot <= 0 || ch.IsDead)
							{
								gun.EndShoot(mode);
								if (!shot)
									throw new Exception("cannot shoot: " + status);
								return true;
							}
							if (gun.CanShoot(mode, shooter, out status))
							{
								gun.Shoot(mode, (Vector3)ch.GetHeadMatrix(true).Forward, null);
								shot = true;
							}
							else if (status == MyGunStatusEnum.BurstLimit)
							{
								gun.EndShoot(mode);
								gun.BeginShoot(mode);
							}
							leftShoot--;
							return false;
						}, Math.Max(5, ticks / (double)Hz + 2), "hand tool shoot");
					}
					else
					{
						gun.EndShoot(mode);
						if (!shot)
							throw new Exception("cannot shoot: " + status);
						resumeAt = tick + 2;
					}
					return;
				case "stop":
					var gstop = ch.EquippedTool as IMyGunObject<MyDeviceBase>;
					if (gstop != null)
					{
						gstop.EndShoot(MyShootActionEnum.PrimaryAction);
						gstop.EndShoot(MyShootActionEnum.SecondaryAction);
					}
					return;
				case "use":
					if (string.IsNullOrEmpty(arg)) throw new Mistake("usage: char <target> use <block> [ticks=1]");
					Target target = Find(arg);
					IMyEntity useEnt = target.Blocks != null && target.Blocks[0].FatBlock != null ? target.Blocks[0].FatBlock : target.Entity;
					if (useEnt == null) throw new Exception("'" + arg + "' has no interactive object");
					MyUseObjectsComponentBase uoComp = useEnt.Components.Get<MyUseObjectsComponentBase>();
					var objs = new List<IMyUseObject>();
					if (uoComp != null) uoComp.GetInteractiveObjects(objs);
					IMyUseObject picked = null;
					if (ticks > 1)
					{
						foreach (IMyUseObject uo in objs)
							if (uo.ContinuousUsage && (uo.SupportedActions & UseActionEnum.Manipulate) != 0) { picked = uo; break; }
					}
					if (picked == null)
					{
						foreach (IMyUseObject uo in objs)
							if ((uo.SupportedActions & UseActionEnum.Manipulate) != 0) { picked = uo; break; }
					}
					if (picked == null && objs.Count > 0) picked = objs[0];
					if (picked == null) throw new Exception("'" + arg + "' has no usable interaction");
					UseActionEnum uact = (picked.SupportedActions & UseActionEnum.Manipulate) != 0 ? UseActionEnum.Manipulate : UseActionEnum.PickUp;
					int leftUse = Math.Max(1, ticks);
					WaitFor(() =>
					{
						picked.Use(uact, ch);
						leftUse--;
						return leftUse <= 0;
					}, Math.Max(5, ticks / (double)Hz + 2), "use " + arg);
					return;
				case "kill":
					ch.Kill();
					WaitFor(() => ch.IsDead, 5, "character death");
					return;
				case "buffstep":
					IMySurvivalBuffsProgression bp;
					if (!ch.Components.TryGet(out bp)) throw new Exception("character has no survival buffs component");
					foreach (IMySurvivalBuff b in bp.GetActiveBuffs())
					{
						b.ProgressionTime = 0;
						b.DoProgressStep();
					}
					resumeAt = tick + 2;
					return;
				case "hazard":
					float amount = string.IsNullOrEmpty(arg) ? 20f : (float)Number(arg);
					IMyHazardReceiver hr = HazardOf(ch);
					if (hr == null) throw new Exception("character has no hazard receiver");
					hr.Apply(amount, MyStringHash.GetOrCompute("Radiation"), MyDamageType.Radioactivity);
					resumeAt = tick + 2;
					return;
				case "jump":
					ch.Jump(string.IsNullOrEmpty(arg) ? Vector3.Zero : ParseMove(arg));
					resumeAt = tick + 2;
					return;
				case "crouch":
					bool isCrouching = ((ushort)ch.CurrentMovementState & 0xF) == 2;
					if (string.IsNullOrEmpty(arg) || Bool(arg) != isCrouching)
						ch.Crouch();
					resumeAt = tick + 2;
					return;
				case "jetpack":
					MyCharacterJetpackComponent jp = ch.Components.Get<MyCharacterJetpackComponent>();
					if (jp == null) throw new Exception("character has no jetpack");
					if (string.IsNullOrEmpty(arg) || Bool(arg) != jp.TurnedOn)
						ch.SwitchThrusts();
					resumeAt = tick + 2;
					return;
				case "dampeners":
					if (string.IsNullOrEmpty(arg) || Bool(arg) != ch.EnabledDamping)
						ch.SwitchDamping();
					resumeAt = tick + 2;
					return;
				default:
					throw new Mistake("no char action '" + op + "'; close to it: "
						+ Close(op, new List<string> { "consume", "equip", "shoot", "stop", "use", "kill", "respawn", "buffstep", "hazard", "jump", "crouch", "jetpack", "dampeners" }));
			}
		}

		static IMySurvivalBuff FindBuff(IMyCharacter ch, string name, bool required)
		{
			IMySurvivalBuffsProgression bp;
			if (!ch.Components.TryGet(out bp))
			{
				if (required) throw new Exception("character has no survival buffs component");
				return null;
			}
			var names = new List<string>();
			IMySurvivalBuff partial = null;
			foreach (IMySurvivalBuff b in bp.GetActiveBuffs())
			{
				string bn = b.NameId.String;
				names.Add(bn);
				if (Same(bn, name)) return b;
				if (partial == null && Has(bn, name)) partial = b;
			}
			if (partial != null) return partial;
			if (required) throw new Exception("no survival buff '" + name + "'; active buffs: " + (names.Count == 0 ? "none (requires Survival with EnableSurvivalBuffs)" : Close(name, names)));
			return null;
		}

		// ---- combat helpers ------------------------------------------------------------------------

		void FireBlock(IMySlimBlock slim, string op, string arg)
		{
			IMyCubeBlock fat = slim.FatBlock;
			if (fat == null) throw new Exception(NameOf(slim) + " is a plain block");
			switch (op)
			{
				case "once":
					var g1 = fat as IMyUserControllableGun;
					if (g1 == null) throw new Exception(NameOf(slim) + " is not a weapon");
					var gunObj = fat as IMyGunObject<MyDeviceBase>;
					MyGunStatusEnum gunStatus;
					if (gunObj != null && !gunObj.CanShoot(MyShootActionEnum.PrimaryAction, fat.OwnerId, out gunStatus))
						throw new Exception("cannot fire " + NameOf(slim) + ": " + gunStatus);
					g1.ShootOnce();
					return;
				case "reload":
					var g2 = fat as IMyUserControllableGun;
					if (g2 == null) throw new Exception(NameOf(slim) + " is not a weapon");
					g2.ForceReload();
					return;
				case "detonate":
					var wh = fat as IMyWarhead;
					if (wh == null) throw new Exception(NameOf(slim) + " is not a warhead");
					wh.IsArmed = true;
					wh.Detonate();
					return;
				case "emp":
					IMyEmpEntityComponent emp;
					if (!fat.Components.TryGet(out emp)) throw new Exception(NameOf(slim) + " has no EMP component");
					emp.Discharge();
					return;
				case "projectile":
					string ammoName = string.IsNullOrEmpty(arg) ? "LargeCaliber" : arg;
					MyAmmoDefinition aDef = MyDefinitionManager.Static.GetAmmoDefinition(new MyDefinitionId(typeof(MyObjectBuilder_AmmoDefinition), ammoName));
					if (aDef == null) throw new Mistake("no ammo definition '" + ammoName + "'");
					string weaponSub = Same(ammoName, "SmallCaliber") ? "AutomaticRifleGun" : "GatlingGun";
					MyWeaponDefinition wDef = MyDefinitionManager.Static.GetWeaponDefinition(new MyDefinitionId(typeof(MyObjectBuilder_WeaponDefinition), weaponSub));
					if (wDef == null) throw new Mistake("no weapon definition '" + weaponSub + "'");
					Vector3D origin = fat.WorldMatrix.Translation + fat.WorldMatrix.Forward * 2.5;
					MyAPIGateway.Projectiles.Add(wDef, aDef, origin, Vector3.Zero, (Vector3)fat.WorldMatrix.Forward,
						(MyEntity)fat, (MyEntity)fat, (MyEntity)fat, null);
					return;
				default:
					throw new Mistake("no fire action '" + op + "'; close to it: "
						+ Close(op, new List<string> { "once", "reload", "detonate", "emp", "projectile" }));
			}
		}

		// ---- summon helpers ------------------------------------------------------------------------

		void Summon(string kind, string name, string type, string at, string sizeText, string faction, string gridName)
		{
			double size = string.IsNullOrEmpty(sizeText) ? 0 : Number(sizeText);
			MatrixD spot;
			IMyEntity made = null;

			switch (kind)
			{
				case "bot":
					IMyNPCSpawnerSessionComponent sp;
					if (!MyAPIGateway.Session.TryGetComponentByInterfaceType(out sp))
						throw new Exception("NPC spawner component is not available");
					string botType = string.IsNullOrEmpty(type) ? "CombatAstronaut" : type;
					if (botType.IndexOf('/') < 0)
						botType = (Same(botType, "Wolf") || Has(botType, "Spider") ? "MyObjectBuilder_AnimalBot/" : "MyObjectBuilder_HumanoidBot/") + botType;
					else if (!botType.StartsWith("MyObjectBuilder_", StringComparison.OrdinalIgnoreCase))
						botType = "MyObjectBuilder_" + botType;
					MyDefinitionId botId;
					if (!MyDefinitionId.TryParse(botType, out botId))
						throw new Exception("invalid bot definition '" + type + "'");
					spot = Site(at, 2, true);
					long squadId = string.IsNullOrEmpty(gridName) ? 0L : Find(gridName).Entity.EntityId;
					string tag = string.IsNullOrEmpty(faction) ? null : faction;
					long botEntId = sp.SpawnBot(botId, spot.Translation, spot.Forward, spot.Up, name, tag, null, null, null, squadId);
					if (botEntId == 0 || !MyAPIGateway.Entities.TryGetEntityById(botEntId, out made) || made == null)
						throw new Exception("game refused to spawn bot '" + botType + "' (check TotalBotLimit or faction tag)");
					Discard(name);
					named[name] = made;
					resumeAt = tick + 2;
					return;

				case "item":
					if (string.IsNullOrEmpty(type)) throw new Mistake("usage: summon item <name> <Type/Subtype> [at=<place>] [size=1]");
					MyDefinitionId itemId = Item(type);
					var ob = MyObjectBuilderSerializer.CreateNewObject(itemId) as MyObjectBuilder_PhysicalObject;
					if (ob == null) throw new Exception("'" + type + "' cannot be spawned as a floating object");
					spot = Site(at, 1, false);
					float qty = size > 0 ? (float)size : 1f;
					IMyEntity spawned = null;
					MyFloatingObjects.Spawn(new MyPhysicalInventoryItem((MyFixedPoint)qty, ob), spot, null, e => { spawned = e; });
					WaitFor(() =>
					{
						if (spawned == null) return false;
						Discard(name);
						named[name] = spawned;
						return true;
					}, 5, "floating object " + name);
					return;

				case "meteor":
					spot = Site(at, 5, false);
					made = MyMeteor.SpawnRandom(spot.Translation, (Vector3)spot.Forward);
					if (made == null) throw new Exception("game refused to spawn meteor");
					Discard(name);
					named[name] = made;
					WaitFor(() => made.InScene || made.Closed, 5, "meteor spawn");
					return;

				case "shower":
					spot = Site(at, 10, false);
					int count = size > 0 ? (int)size : 3;
					MyMeteorShower.StartDebugWave(spot.Translation, count, 100f);
					resumeAt = tick + 2;
					return;

				case "spawngroup":
					if (string.IsNullOrEmpty(type)) throw new Mistake("usage: summon spawngroup <name> <SpawnGroupSubtype> [at=<place>]");
					spot = Site(at, 40, true);
					var before = new HashSet<long>();
					foreach (IMyCubeGrid g in Grids()) before.Add(g.EntityId);
					MyVisualScriptLogicProvider.SpawnGroup(type, spot.Translation, spot.Forward, spot.Up, 0L, name);
					WaitFor(() =>
					{
						foreach (IMyCubeGrid g in Grids())
						{
							if (!before.Contains(g.EntityId))
							{
								Discard(name);
								named[name] = g;
								return true;
							}
						}
						return false;
					}, 5, "spawn group " + type);
					return;

				case "safezone":
					spot = Site(at, 2, false);
					float radius = size > 0 ? (float)size : 25f;
					made = MySessionComponentSafeZones.CrateSafeZone(spot, MySafeZoneShape.Sphere, MySafeZoneAccess.Blacklist,
						null, null, radius, true, true, Vector3.One, "", 0L, name);
					if (made == null) throw new Exception("game refused to create safe zone");
					Discard(name);
					named[name] = made;
					resumeAt = tick + 2;
					return;

				case "asteroid":
					float astRad = size > 0 ? (float)size : 32f;
					spot = Site(at, astRad + 10, true);
					made = MyAPIGateway.Session.VoxelMaps.CreateProceduralVoxelMap(1, astRad, MatrixD.CreateTranslation(spot.Translation));
					if (made == null) throw new Exception("game refused to create asteroid");
					Discard(name);
					named[name] = made;
					resumeAt = tick + 2;
					return;

				case "planet":
					string planetType = string.IsNullOrEmpty(type) ? "EarthLike" : type;
					float diameter = size > 0 ? (float)size : 19000f;
					spot = Site(at, 100, false);
					made = MyAPIGateway.Session.VoxelMaps.SpawnPlanet(planetType, diameter, 1, spot.Translation);
					if (made == null) throw new Exception("game refused to spawn planet '" + planetType + "'");
					Discard(name);
					named[name] = made;
					resumeAt = tick + 5;
					return;

				default:
					throw new Mistake("no summon kind '" + kind + "'; close to it: "
						+ Close(kind, new List<string> { "bot", "item", "meteor", "shower", "spawngroup", "safezone", "asteroid", "planet" }));
			}
		}

		// ---- voxel helpers -------------------------------------------------------------------------

		static IMyVoxelBase VoxelAt(Vector3D pos, double radius)
		{
			var sphere = new BoundingSphereD(pos, radius);
			var found = new List<IMyVoxelBase>();
			MyAPIGateway.Session.VoxelMaps.GetInstances(found, v => v != null && !string.IsNullOrEmpty(v.StorageName) && v.WorldAABB.Intersects(sphere));
			IMyVoxelBase best = null;
			foreach (IMyVoxelBase v in found)
			{
				if (v is IMyVoxelMap) return v;
				if (best == null) best = v;
			}
			return best ?? MyAPIGateway.Session.VoxelMaps.GetOverlappingWithSphere(ref sphere);
		}

		static void ReadVoxelAt(Vector3D pos, out byte content, out string material)
		{
			IMyVoxelBase vox = VoxelAt(pos, 4.0);
			if (vox == null || vox.Storage == null)
			{
				content = 0;
				material = "air";
				return;
			}
			Vector3D half = (Vector3D)vox.Storage.Size * 0.5;
			Vector3D local = Vector3D.Transform(pos, vox.WorldMatrixInvScaled) + half;
			Vector3I cell = Vector3I.Floor(local);
			Vector3I max = vox.Storage.Size - Vector3I.One;
			if (cell.X < 0 || cell.Y < 0 || cell.Z < 0 || cell.X > max.X || cell.Y > max.Y || cell.Z > max.Z)
			{
				content = 0;
				material = "air";
				return;
			}
			var data = new MyStorageData();
			data.Resize(Vector3I.Zero, Vector3I.Zero);
			vox.Storage.ReadRange(data, MyStorageDataTypeFlags.ContentAndMaterial, 0, cell, cell);
			content = data.Content(0);
			if (content == 0)
			{
				material = "air";
				return;
			}
			byte matIdx = data.Material(0);
			MyVoxelMaterialDefinition mdef = MyDefinitionManager.Static.GetVoxelMaterialDefinition(matIdx);
			material = mdef != null ? mdef.Id.SubtypeName : matIdx.ToString(CultureInfo.InvariantCulture);
		}

		static void VoxelModify(string op, Vector3D pos, float radius, string matName)
		{
			IMyVoxelBase vox = VoxelAt(pos, Math.Max(radius, 4f));
			if (vox == null) throw new Exception("no planet or asteroid voxel at that place");
			byte mat = 0;
			if (!string.IsNullOrEmpty(matName))
			{
				MyVoxelMaterialDefinition def = MyDefinitionManager.Static.GetVoxelMaterialDefinition(matName);
				if (def == null)
				{
					var known = new List<string>();
					foreach (MyVoxelMaterialDefinition d in MyDefinitionManager.Static.GetVoxelMaterialDefinitions())
						known.Add(d.Id.SubtypeName);
					throw new Mistake("no voxel material '" + matName + "'; close to it: " + Close(matName, known));
				}
				mat = def.Index;
			}
			IMyVoxelShapeSphere shape = MyAPIGateway.Session.VoxelMaps.GetSphereVoxelHand();
			shape.Center = pos;
			shape.Radius = radius;
			switch (op)
			{
				case "cut": MyAPIGateway.Session.VoxelMaps.CutOutShape(vox, shape); return;
				case "fill": MyAPIGateway.Session.VoxelMaps.FillInShape(vox, shape, mat); return;
				case "paint": MyAPIGateway.Session.VoxelMaps.PaintInShape(vox, shape, mat); return;
				case "revert": MyAPIGateway.Session.VoxelMaps.RevertShape(vox, shape); return;
				case "crater": MyAPIGateway.Session.VoxelMaps.MakeCrater(vox, new BoundingSphereD(pos, radius), Vector3.Down, mat); return;
				default:
					throw new Mistake("no voxel action '" + op + "'; close to it: "
						+ Close(op, new List<string> { "cut", "fill", "paint", "revert", "crater" }));
			}
		}

		// ---- event recording helpers ---------------------------------------------------------------

		static string EventKind(string name)
		{
			foreach (string k in EventKinds)
				if (Same(k, name)) return k;
			throw new Mistake("no event kind '" + name + "'; close to it: " + Close(name, new List<string>(EventKinds)));
		}

		void RecordEvent(string kind, string entry)
		{
			if (!eventRecording.Contains(kind)) return;
			List<string> list;
			if (!eventLogs.TryGetValue(kind, out list))
				eventLogs[kind] = list = new List<string>();
			list.Add(entry);
		}

		void EnsureEventHook(string kind)
		{
			if (!worldStaticHooked)
			{
				worldStaticHooked = true;
				MyExplosions.OnExplosion += OnWorldExplosion;
				MyVisualScriptLogicProvider.AreaTrigger_Entered += OnWorldTriggerEntered;
				MyVisualScriptLogicProvider.AreaTrigger_EntityEntered += OnWorldTriggerEntityEntered;
			}
			if (!eventHooked.Add(kind)) return;
			if (kind == "damage")
				MyAPIGateway.Session.DamageSystem.RegisterAfterDamageHandler(100, (t, info) =>
					RecordEvent("damage", info.Type.String + ":" + Num(info.Amount) + ":" + info.AttackerId));
			else if (kind == "projectile")
				MyAPIGateway.Projectiles.AddOnHitInterceptor(100, (ref MyProjectileInfo p, ref MyProjectileHitInfo hit) =>
					RecordEvent("projectile", (p.ProjectileAmmoDefinition != null ? p.ProjectileAmmoDefinition.Id.SubtypeName : "proj")
						+ "->" + (hit.HitEntity != null ? hit.HitEntity.DisplayName : "none")));
			else if (kind == "missile")
			{
				MyAPIGateway.Missiles.OnMissileAdded += m =>
					RecordEvent("missile", "add:" + (m.AmmoDefinition != null ? m.AmmoDefinition.Id.SubtypeName : "missile"));
				MyAPIGateway.Missiles.OnMissileCollided += m =>
					RecordEvent("missile", "hit:" + (m.AmmoDefinition != null ? m.AmmoDefinition.Id.SubtypeName : "missile")
						+ "->" + (m.CollidedEntity != null ? m.CollidedEntity.DisplayName : "none"));
			}
			else if (kind == "consume")
				MyAPIGateway.Players.ItemConsumed += (ch, id) =>
					RecordEvent("consume", (ch != null ? ch.DisplayName : "none") + ":" + id.SubtypeName);
		}

		static void OnWorldExplosion(ref MyExplosionInfo info)
		{
			if (worldActive != null)
				worldActive.RecordEvent("explosion", info.ExplosionType + ":r=" + Num(info.ExplosionSphere.Radius) + ":d=" + Num(info.Damage));
		}

		static void OnWorldTriggerEntered(string areaName, long playerId)
		{
			if (worldActive != null)
				worldActive.RecordEvent("trigger", "enter:" + areaName + ":player=" + playerId);
		}

		static void OnWorldTriggerEntityEntered(string areaName, long entityId, string entityName)
		{
			if (worldActive != null)
				worldActive.RecordEvent("trigger", "enter:" + areaName + ":" + (string.IsNullOrEmpty(entityName) ? "#" + entityId : entityName));
		}

		// ---- shared utility helpers ----------------------------------------------------------------

		static T FatOf<T>(object item) where T : class
		{
			var slim = item as IMySlimBlock;
			return slim != null ? slim.FatBlock as T : null;
		}

		T FindBlock<T>(string text) where T : class
		{
			Target target = Find(text);
			if (target.Blocks == null || target.Blocks.Count == 0)
				throw new Exception("'" + text + "' is not a block");
			var block = target.Blocks[0].FatBlock as T;
			if (block == null) throw new Exception(NameOf(target.Blocks[0]) + " is not a " + typeof(T).Name);
			return block;
		}

		void RemoveTriggers()
		{
			foreach (string name in triggers)
				MyVisualScriptLogicProvider.RemoveTrigger(name);
			triggers.Clear();
		}

		static IMyPlayer PlayerOf(IMyCharacter ch)
		{
			IMyPlayer p = MyAPIGateway.Players.GetPlayerControllingEntity(ch);
			if (p != null) return p;
			IMyPlayer local = MyAPIGateway.Session.Player;
			if (local != null && local.Character == ch) return local;
			var players = new List<IMyPlayer>();
			MyAPIGateway.Players.GetPlayers(players, x => x.Character == ch);
			return players.Count > 0 ? players[0] : null;
		}

		static long PlayerIdOf(IMyCharacter ch)
		{
			IMyPlayer p = PlayerOf(ch);
			return p != null ? p.IdentityId : 0L;
		}

		static Vector3D HerePos()
		{
			IMyPlayer p = MyAPIGateway.Session.Player;
			if (p != null && p.Character != null) return p.Character.WorldMatrix.Translation;
			return MyAPIGateway.Session.Camera != null ? MyAPIGateway.Session.Camera.WorldMatrix.Translation : Vector3D.Zero;
		}

		static bool TryPositionOf(object item, out Vector3D pos)
		{
			if (item is IMySession) { pos = HerePos(); return true; }
			var slim = item as IMySlimBlock;
			if (slim != null)
			{
				Vector3D world;
				slim.ComputeWorldCenter(out world);
				pos = world;
				return true;
			}
			var ent = item as IMyEntity;
			if (ent != null) { pos = ent.WorldMatrix.Translation; return true; }
			pos = Vector3D.Zero;
			return false;
		}

		static string EnsureName(IMyEntity entity)
		{
			if (string.IsNullOrEmpty(entity.Name))
			{
				string generated = "setk_" + entity.EntityId;
				MyVisualScriptLogicProvider.SetName(entity.EntityId, generated);
				return generated;
			}
			return entity.Name;
		}

		static IMyGps FindGps(long playerId, string name)
		{
			foreach (IMyGps g in MyAPIGateway.Session.GPS.GetGpsList(playerId))
				if (Same(g.Name, name)) return g;
			return null;
		}

		static int CountEntities(Func<IMyEntity, bool> match)
		{
			var set = new HashSet<IMyEntity>();
			MyAPIGateway.Entities.GetEntities(set, e => !e.Closed && !e.MarkedForClose && match(e));
			return set.Count;
		}

		static bool IsBotCharacter(IMyCharacter ch)
		{
			if (ch == null) return false;
			if (ch.IsBot) return true;
			IMyPlayer ctrl = MyAPIGateway.Players.GetPlayerControllingEntity(ch);
			if (ctrl != null) return ctrl.IsBot;
			IMyPlayer local = MyAPIGateway.Session.Player;
			return local == null || local.Character != ch;
		}

		static IMyHazardReceiver HazardOf(IMyCharacter ch)
		{
			if (ch == null) return null;
			var hr = ch.Components.Get<MyCharacterStatComponent>() as IMyHazardReceiver;
			if (hr != null) return hr;
			ch.Components.TryGet(out hr);
			return hr;
		}

		static string LabelOf(IMyEntity e)
		{
			if (e == null) return "none";
			var term = e as IMyTerminalBlock;
			if (term != null && !string.IsNullOrEmpty(term.CustomName)) return term.CustomName;
			if (!string.IsNullOrEmpty(e.DisplayName)) return e.DisplayName;
			var cb = e as IMyCubeBlock;
			if (cb != null && !string.IsNullOrEmpty(cb.BlockDefinition.SubtypeName)) return cb.BlockDefinition.SubtypeName;
			if (!string.IsNullOrEmpty(e.Name)) return e.Name;
			return e.GetType().Name;
		}

		static float SunCycleMinutes()
		{
			float sec = MyVisualScriptLogicProvider.SunRotationGetDayLength();
			return sec > 0f ? sec / 60f : 120f;
		}

		Vector3D VoxelPos(string place)
		{
			int plus = place.IndexOf('+');
			string baseName = plus < 0 ? place : place.Substring(0, plus);
			Target target = Look(baseName);
			var vox = target.Entity as IMyVoxelBase;
			if (vox != null)
			{
				Vector3D center = vox.WorldAABB.Center;
				return plus < 0 ? center : center + Vector(place.Substring(plus + 1));
			}
			return Site(place, 1, false).Translation;
		}
	}
}
