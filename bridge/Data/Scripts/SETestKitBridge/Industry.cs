using System;
using System.Collections.Generic;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Common.ObjectBuilders.Definitions;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Components;
using Sandbox.Game.Entities;
using Sandbox.Game.EntityComponents;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Contracts;
using Sandbox.ModAPI.Ingame;
using SpaceEngineers.Game.ModAPI;
using VRage;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.Game.ObjectBuilders.Components;
using VRage.Game.ObjectBuilders.Definitions;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRageMath;

namespace SETestKitBridge
{
	/// <summary>Power, gas, conveyors, production, survival, farming, economy, factions and research.</summary>
	public partial class Bridge
	{
		long lastContractId;

		partial void AddIndustry()
		{
			AddPowerAndGasValues();
			AddConveyorAndProductionValues();
			AddSurvivalValues();
			AddEconomyAndWorldValues();
			AddIndustryCommands();
		}

		// ---- power, gas and resource values --------------------------------------------------------

		void AddPowerAndGasValues()
		{
			Adds("power.state", "grid power state: Ok, Overloaded or NoPower", (item, arg) =>
			{
				var g = item as IMyCubeGrid;
				return g == null || g.ResourceDistributor == null ? null : g.ResourceDistributor.ResourceState.ToString();
			});
			Adds("power.max", "grid maximum available electrical power in MW", (item, arg) =>
			{
				var g = item as IMyCubeGrid;
				return g == null || g.ResourceDistributor == null ? (object)null
					: (double)g.ResourceDistributor.MaxAvailableResourceByType(MyResourceDistributorComponent.ElectricityId, g);
			});
			Adds("power.req", "grid total required electrical input in MW", (item, arg) =>
			{
				var g = item as IMyCubeGrid;
				return g == null || g.ResourceDistributor == null ? (object)null
					: (double)g.ResourceDistributor.TotalRequiredInputByType(MyResourceDistributorComponent.ElectricityId, g);
			});
			Adds("res.in:", "current sink input for a resource (e, h2, o2, water)", (item, arg) => ResourceSinkValue(item, arg, 0));
			Adds("res.req:", "required sink input for a resource", (item, arg) => ResourceSinkValue(item, arg, 1));
			Adds("res.maxin:", "maximum required sink input for a resource", (item, arg) => ResourceSinkValue(item, arg, 2));
			Adds("res.ratio:", "supplied ratio (0 to 1) for a resource sink", (item, arg) => ResourceSinkValue(item, arg, 3));
			Adds("res.out:", "current source output for a resource", (item, arg) => ResourceSourceValue(item, arg, false));
			Adds("res.maxout:", "maximum source output for a resource", (item, arg) => ResourceSourceValue(item, arg, true));
			Adds("res.fill", "stored resource fill percentage on a resource storage component or gas tank", (item, arg) =>
			{
				IMyEntity e = EntityOf(item);
				if (e == null) return null;
				Sandbox.ModAPI.IMyResourceStorageComponent store;
				if (e.Components.TryGet(out store)) return 100.0 * store.FilledRatio;
				var tank = e as Sandbox.ModAPI.IMyGasTank;
				return tank != null ? (object)(100.0 * tank.FilledRatio) : null;
			});
			Adds("charge.mode", "battery charge mode: Auto, Recharge or Discharge", (item, arg) =>
			{
				var bat = EntityOf(item) as Sandbox.ModAPI.IMyBatteryBlock;
				return bat == null ? null : bat.ChargeMode.ToString();
			}, (item, arg, val) =>
			{
				var bat = EntityOf(item) as Sandbox.ModAPI.IMyBatteryBlock;
				if (bat == null) return false;
				bat.ChargeMode = Choice<ChargeMode>(val);
				return true;
			});
			Adds("charging", "whether a battery is currently charging", (item, arg) =>
			{
				var bat = EntityOf(item) as Sandbox.ModAPI.IMyBatteryBlock;
				return bat == null ? (object)null : bat.IsCharging;
			});
			Adds("power.mult", "output/capacity/harvest multiplier on a reactor, gas generator or drill", (item, arg) =>
			{
				IMyEntity e = EntityOf(item);
				if (e is Sandbox.ModAPI.IMyReactor) return (double)((Sandbox.ModAPI.IMyReactor)e).PowerOutputMultiplier;
				if (e is Sandbox.ModAPI.IMyGasGenerator) return (double)((Sandbox.ModAPI.IMyGasGenerator)e).ProductionCapacityMultiplier;
				if (e is Sandbox.ModAPI.IMyShipDrill) return (double)((Sandbox.ModAPI.IMyShipDrill)e).DrillHarvestMultiplier;
				return null;
			}, (item, arg, val) =>
			{
				IMyEntity e = EntityOf(item);
				float m = (float)Number(val);
				if (e is Sandbox.ModAPI.IMyReactor) { ((Sandbox.ModAPI.IMyReactor)e).PowerOutputMultiplier = m; return true; }
				if (e is Sandbox.ModAPI.IMyGasGenerator) { ((Sandbox.ModAPI.IMyGasGenerator)e).ProductionCapacityMultiplier = m; return true; }
				if (e is Sandbox.ModAPI.IMyShipDrill) { ((Sandbox.ModAPI.IMyShipDrill)e).DrillHarvestMultiplier = m; return true; }
				return false;
			});
			Adds("solar.occluded", "whether a solar block's grid is occluded from the sun", (item, arg) =>
			{
				var occ = EntityOf(item) as Sandbox.ModAPI.IMySolarOccludable;
				return occ == null ? (object)null : occ.IsSolarOccluded;
			});
			Adds("turbine.wind", "wind turbine wind effectivity", (item, arg) =>
			{
				var t = EntityOf(item) as Sandbox.ModAPI.IMyWindTurbine;
				return t == null ? (object)null : (double)t.WindEffectivity;
			});
			Adds("clearance", "wind turbine placement clearance effectivity", (item, arg) =>
			{
				var t = EntityOf(item) as Sandbox.ModAPI.IMyWindTurbine;
				return t == null ? (object)null : (double)t.PlacementEffectivity;
			});
			Adds("effectivity", "wind turbine total effectivity", (item, arg) =>
			{
				var t = EntityOf(item) as Sandbox.ModAPI.IMyWindTurbine;
				return t == null ? (object)null : (double)t.Effectivity;
			}, (item, arg, val) =>
			{
				var t = EntityOf(item) as Sandbox.ModAPI.IMyWindTurbine;
				if (t == null) return false;
				t.Effectivity = (float)Number(val);
				return true;
			});
			Adds("o2farm", "oxygen farm current output ratio (0 to 1)", (item, arg) =>
			{
				var f = EntityOf(item) as SpaceEngineers.Game.ModAPI.IMyOxygenFarm;
				return f == null ? (object)null : (double)f.GetOutput();
			});
			Adds("bottle:", "gas bottle fill percentage (0 to 100) for a bottle item in inventory", (item, arg) =>
			{
				IMyEntity e = EntityOf(item);
				if (e == null || e.InventoryCount == 0) return null;
				MyDefinitionId id = Item(arg);
				for (int i = 0; i < e.InventoryCount; i++)
					foreach (VRage.Game.ModAPI.IMyInventoryItem it in ((VRage.Game.ModAPI.IMyInventory)e.GetInventory(i)).GetItems())
						if (it.Content.GetId() == id && it.Content is MyObjectBuilder_GasContainerObject)
							return 100.0 * ((MyObjectBuilder_GasContainerObject)it.Content).GasLevel;
				return -1.0;
			}, (item, arg, val) =>
			{
				IMyEntity e = EntityOf(item);
				if (e == null || e.InventoryCount == 0) return false;
				MyDefinitionId id = Item(arg);
				var ob = MyObjectBuilderSerializer.CreateNewObject(id) as MyObjectBuilder_GasContainerObject;
				if (ob == null) throw new Exception(arg + " is not a gas bottle");
				ob.GasLevel = (float)(Number(val) / 100.0);
				var inv = (VRage.Game.ModAPI.IMyInventory)e.GetInventory(0);
				inv.RemoveItemsOfType(inv.GetItemAmount(id), id);
				inv.AddItems((MyFixedPoint)1, ob);
				return true;
			});

			// airtightness and pressure
			Adds("airtight", "whether an air vent's room is airtight", (item, arg) =>
			{
				var v = EntityOf(item) as SpaceEngineers.Game.ModAPI.IMyAirVent;
				return v == null ? (object)null : v.CanPressurize;
			});
			Adds("airtight.busy", "whether a grid's gas system is recalculating airtightness", (item, arg) =>
			{
				var g = item as IMyCubeGrid;
				return g == null ? (object)null : (g.GasSystem != null && g.GasSystem.IsProcessingData);
			});
			Adds("rooms", "count of airtight rooms on a grid", (item, arg) =>
			{
				var g = item as IMyCubeGrid;
				if (g == null) return null;
				if (g.GasSystem == null) return 0.0;
				var rooms = new List<IMyOxygenRoom>();
				g.GasSystem.GetRooms(rooms);
				int airtight = 0;
				foreach (IMyOxygenRoom r in rooms)
					if (r.IsAirtight) airtight++;
				return (double)airtight;
			});
			Adds("pressure", "oxygen pressure percentage (0 to 100) on a vent, character, grid or entity position", (item, arg) =>
			{
				IMyEntity e = EntityOf(item);
				var v = e as SpaceEngineers.Game.ModAPI.IMyAirVent;
				if (v != null) return 100.0 * v.GetOxygenLevel();
				var ch = e as IMyCharacter;
				if (ch != null) return 100.0 * ch.OxygenLevel;
				var g = e as IMyCubeGrid;
				if (g != null && g.GasSystem != null)
				{
					var rooms = new List<IMyOxygenRoom>();
					g.GasSystem.GetRooms(rooms);
					double max = 0;
					foreach (IMyOxygenRoom r in rooms)
						if (r.IsAirtight) max = Math.Max(max, 100.0 * r.OxygenLevel(g.GridSize));
					return max;
				}
				return e == null ? (object)null : 100.0 * MyAPIGateway.Session.OxygenProviderSystem.GetOxygenInPoint(e.WorldMatrix.Translation);
			});
			Adds("vent.status", "air vent status: Depressurized, Depressurizing, Pressurized or Pressurizing", (item, arg) =>
			{
				var v = EntityOf(item) as SpaceEngineers.Game.ModAPI.IMyAirVent;
				return v == null ? null : v.Status.ToString();
			});
			Adds("force.pressurize", "whether a grid computes airtight rooms without air vents", (item, arg) =>
			{
				var g = item as IMyCubeGrid;
				return g == null || g.GasSystem == null ? (object)null : g.GasSystem.ForcePressurize;
			}, (item, arg, val) =>
			{
				var g = item as IMyCubeGrid;
				if (g == null || g.GasSystem == null) return false;
				g.GasSystem.ForcePressurize = Bool(val);
				return true;
			});
		}

		// ---- conveyors, inventories, production and tools ------------------------------------------

		void AddConveyorAndProductionValues()
		{
			Adds("inv:", "specific inventory value: inv:0.volume, inv:1.mass, inv:1.items, inv:1.Ingot/Iron", (item, arg) =>
			{
				IMyEntity e = EntityOf(item);
				if (e == null || e.InventoryCount == 0) return null;
				int dot = arg.IndexOf('.');
				if (dot <= 0) throw new Mistake("usage: inv:<index>.<volume|mass|items|Item>");
				int idx = (int)Number(arg.Substring(0, dot));
				if (idx < 0 || idx >= e.InventoryCount) throw new Exception(e.DisplayName + " has " + e.InventoryCount + " inventories");
				var inv = (VRage.Game.ModAPI.IMyInventory)e.GetInventory(idx);
				string what = arg.Substring(dot + 1);
				if (Same(what, "volume")) return 100.0 * (double)inv.CurrentVolume / Math.Max(1e-6, (double)inv.MaxVolume);
				if (Same(what, "mass")) return (double)inv.CurrentMass;
				if (Same(what, "items"))
				{
					var names = new List<string>();
					foreach (VRage.Game.ModAPI.IMyInventoryItem it in inv.GetItems())
						names.Add(Short(it.Content.GetId()) + "=" + Num((double)it.Amount));
					return names.Count == 0 ? "empty" : Some(names, 20);
				}
				return (double)inv.GetItemAmount(Item(what));
			}, (item, arg, val) =>
			{
				IMyEntity e = EntityOf(item);
				if (e == null || e.InventoryCount == 0) return false;
				int dot = arg.IndexOf('.');
				if (dot <= 0) throw new Mistake("usage: inv:<index>.<Item>=<amount>");
				int idx = (int)Number(arg.Substring(0, dot));
				if (idx < 0 || idx >= e.InventoryCount) throw new Exception(e.DisplayName + " has " + e.InventoryCount + " inventories");
				MyDefinitionId id = Item(arg.Substring(dot + 1));
				var inv = (VRage.Game.ModAPI.IMyInventory)e.GetInventory(idx);
				double delta = Number(val) - (double)inv.GetItemAmount(id);
				var content = MyObjectBuilderSerializer.CreateNewObject(id) as MyObjectBuilder_PhysicalObject;
				// AddItems adds all of them or none, and says nothing: a load that does not fit leaves the inventory unchanged.
				// Only volume is compared: CanItemsBeAdded would also refuse what the inventory's constraint filters out, which AddItems accepts.
				MyPhysicalItemDefinition def;
				double each = MyDefinitionManager.Static.TryGetPhysicalItemDefinition(id, out def) ? def.Volume * 1000.0 : 0;
				double free = ((double)inv.MaxVolume - (double)inv.CurrentVolume) * 1000.0;
				if (delta > 0 && each > 0 && delta * each > free + 0.001)
					throw new Exception("inv:" + arg + ": cannot add " + Num(delta) + " " + Short(id) + " (" + Num(each) + " L each, " + Num(delta * each) + " L); only "
						+ Num(Math.Max(0, Math.Floor(free / each))) + " fit in " + Num(free) + " L free");
				if (delta > 0) inv.AddItems((MyFixedPoint)delta, content);
				else if (delta < 0) inv.RemoveItemsOfType((MyFixedPoint)(-delta), content);
				return true;
			});
			Adds("connected:", "whether this block's inventory connects by conveyor to another (<target>[:inv][:item])", (item, arg) =>
			{
				IMyEntity src = EntityOf(item);
				if (src == null || src.InventoryCount == 0) return null;
				string[] parts = arg.Split(':');
				string dstSpec = parts[0], itemSpec = null;
				int dstIdx = 0;
				for (int i = 1; i < parts.Length; i++)
				{
					int n;
					if (int.TryParse(parts[i], out n)) dstIdx = n;
					else itemSpec = parts[i];
				}
				IMyEntity dst = SingleEntity(dstSpec);
				if (dstIdx < 0 || dstIdx >= dst.InventoryCount)
					throw new Exception(dst.DisplayName + " has " + dst.InventoryCount + " inventories");
				var sInv = (VRage.Game.ModAPI.IMyInventory)src.GetInventory(0);
				var dInv = (VRage.Game.ModAPI.IMyInventory)dst.GetInventory(dstIdx);
				return itemSpec == null ? sInv.IsConnectedTo(dInv) : sInv.CanTransferItemTo(dInv, Item(itemSpec));
			});
			Adds("sorter.mode", "conveyor sorter mode: Whitelist or Blacklist", (item, arg) =>
			{
				var s = EntityOf(item) as Sandbox.ModAPI.IMyConveyorSorter;
				return s == null ? null : s.Mode.ToString();
			});
			Adds("sorter.filter", "conveyor sorter filter list (set as whitelist:Item1,Item2 or blacklist:... or clear)", (item, arg) =>
			{
				var s = EntityOf(item) as Sandbox.ModAPI.IMyConveyorSorter;
				if (s == null) return null;
				var list = new List<MyInventoryItemFilter>();
				s.GetFilterList(list);
				var names = list.ConvertAll(f => Short(f.ItemId));
				return names.Count == 0 ? "empty" : string.Join(",", names);
			}, (item, arg, val) =>
			{
				var s = EntityOf(item) as Sandbox.ModAPI.IMyConveyorSorter;
				if (s == null) return false;
				if (Same(val, "clear")) { s.SetFilter(s.Mode, new List<MyInventoryItemFilter>()); return true; }
				int colon = val.IndexOf(':');
				MyConveyorSorterMode mode = colon > 0 ? Choice<MyConveyorSorterMode>(val.Substring(0, colon)) : s.Mode;
				string rest = colon > 0 ? val.Substring(colon + 1) : val;
				var list = new List<MyInventoryItemFilter>();
				if (!string.IsNullOrEmpty(rest))
					foreach (string part in rest.Split(','))
						list.Add(new MyInventoryItemFilter(Item(part.Trim()), false));
				s.SetFilter(mode, list);
				return true;
			});
			Adds("producing", "whether a refinery, assembler, survival kit or food processor is producing", (item, arg) =>
			{
				var p = EntityOf(item) as Sandbox.ModAPI.IMyProductionBlock;
				return p == null ? (object)null : p.IsProducing;
			});
			Adds("queue", "items queued in a production block", (item, arg) =>
			{
				var p = EntityOf(item) as Sandbox.ModAPI.IMyProductionBlock;
				if (p == null) return null;
				var q = new List<MyProductionItem>();
				p.GetQueue(q);
				return q.Count == 0 ? "empty" : string.Join(", ", q.ConvertAll(x => x.BlueprintId.SubtypeName + "=" + Num((double)x.Amount)));
			});
			Adds("queue.count", "number of entries in a production block queue", (item, arg) =>
			{
				var p = EntityOf(item) as Sandbox.ModAPI.IMyProductionBlock;
				if (p == null) return null;
				var q = new List<MyProductionItem>();
				p.GetQueue(q);
				return (double)q.Count;
			});
			Adds("progress", "assembler current item progress percentage (0 to 100)", (item, arg) =>
			{
				var a = EntityOf(item) as Sandbox.ModAPI.IMyAssembler;
				return a == null ? (object)null : 100.0 * a.CurrentProgress;
			});
			Adds("assembler.mode", "assembler mode: Assembly or Disassembly", (item, arg) =>
			{
				var a = EntityOf(item) as Sandbox.ModAPI.IMyAssembler;
				return a == null ? null : a.Mode.ToString();
			}, (item, arg, val) =>
			{
				var a = EntityOf(item) as Sandbox.ModAPI.IMyAssembler;
				if (a == null) return false;
				a.Mode = Choice<MyAssemblerMode>(val);
				return true;
			});
			Adds("coop", "assembler cooperative mode", (item, arg) =>
			{
				var a = EntityOf(item) as Sandbox.ModAPI.IMyAssembler;
				return a == null ? (object)null : a.CooperativeMode;
			}, (item, arg, val) =>
			{
				var a = EntityOf(item) as Sandbox.ModAPI.IMyAssembler;
				if (a == null) return false;
				a.CooperativeMode = Bool(val);
				return true;
			});
			Adds("repeat", "assembler repeat queue mode", (item, arg) =>
			{
				var a = EntityOf(item) as Sandbox.ModAPI.IMyAssembler;
				return a == null ? (object)null : a.Repeating;
			}, (item, arg, val) =>
			{
				var a = EntityOf(item) as Sandbox.ModAPI.IMyAssembler;
				if (a == null) return false;
				a.Repeating = Bool(val);
				return true;
			});
			Adds("upgrades", "upgrade effects applied to a block, or connections on an upgrade module", (item, arg) =>
			{
				IMyEntity e = EntityOf(item);
				var mod = e as Sandbox.ModAPI.IMyUpgradeModule;
				if (mod != null) return "connections=" + mod.Connections + " upgrades=" + mod.UpgradeCount;
				var up = e as Sandbox.ModAPI.IMyUpgradableBlock;
				if (up == null) return null;
				var d = new Dictionary<string, float>();
				up.FillUpgradesDictionary(d);
				var parts = new List<string>();
				foreach (KeyValuePair<string, float> kv in d)
					parts.Add(kv.Key + "=" + Num(kv.Value));
				return parts.Count == 0 ? "none" : string.Join(" ", parts);
			});
			Adds("upgrade:", "numeric value of one upgrade effect on a block (Productivity, Effectiveness, PowerEfficiency)", (item, arg) =>
			{
				var up = EntityOf(item) as Sandbox.ModAPI.IMyUpgradableBlock;
				if (up == null) return null;
				var d = new Dictionary<string, float>();
				up.FillUpgradesDictionary(d);
				foreach (KeyValuePair<string, float> kv in d)
					if (Same(kv.Key, arg)) return (double)kv.Value;
				throw new Mistake("no upgrade '" + arg + "' on " + Label(item) + "; close to it: " + Close(arg, new List<string>(d.Keys)));
			});
		}

		// ---- farming and algae values --------------------------------------------------------------

		void AddSurvivalValues()
		{
			Adds("farm", "farm plot state: empty, growing, grown or dead", (item, arg) =>
			{
				Sandbox.ModAPI.IMyFarmPlotLogic f = FarmOf(item);
				return f == null ? null : !f.IsPlantPlanted ? "empty" : !f.IsAlive ? "dead" : f.IsPlantFullyGrown ? "grown" : "growing";
			});
			Adds("farm.harvestable", "whether a farm plot can currently be harvested", (item, arg) =>
			{
				Sandbox.ModAPI.IMyFarmPlotLogic f = FarmOf(item);
				return f == null ? (object)null : f.IsHarvestable;
			});
			Adds("farm.output", "harvestable item count on a farm plot", (item, arg) =>
			{
				Sandbox.ModAPI.IMyFarmPlotLogic f = FarmOf(item);
				return f == null ? (object)null : (double)f.OutputItemAmount;
			});
			Adds("algae.rate", "algae farm current output in items per minute", (item, arg) =>
			{
				IMyEntity e = EntityOf(item);
				Sandbox.ModAPI.IMySolarFoodGenerator g;
				return e != null && e.Components.TryGet(out g) ? (object)(double)g.ItemsPerMinute : null;
			});
		}

		// ---- ownership, economy, factions, contracts, research, sun --------------------------------

		void AddEconomyAndWorldValues()
		{
			Adds("balance", "player Space Credits balance (setting moves balance to that amount)", (item, arg) =>
			{
				var ch = item as IMyCharacter;
				if (ch == null) return null;
				long bal;
				IMyPlayer p = PlayerOf(ch);
				return p != null && p.TryGetBalanceInfo(out bal) ? (object)(double)bal : -1.0;
			}, (item, arg, val) =>
			{
				var ch = item as IMyCharacter;
				if (ch == null) return false;
				IMyPlayer p = PlayerOf(ch);
				long cur;
				if (p == null || !p.TryGetBalanceInfo(out cur)) throw new Exception("player has no bank account");
				p.RequestChangeBalance((long)Number(val) - cur);
				return true;
			});
			Adds("promote", "a player's promote level: None, Scripter, Moderator, SpaceMaster, Admin or Owner (setting it at the server: setk sim only, Admin at most)", (item, arg) =>
			{
				var ch = item as IMyCharacter;
				IMyPlayer p = ch == null ? null : PlayerOf(ch);
				return p == null ? null : MyAPIGateway.Session.GetUserPromoteLevel(p.SteamUserId).ToString();
			}, (item, arg, val) =>
			{
				var ch = item as IMyCharacter;
				if (ch == null) return false;
				IMyPlayer p = PlayerOf(ch);
				if (p == null) throw new Exception("no player is in that body");
				ChangePromoteLevel(p, Choice<MyPromoteLevel>(val));
				return true;
			});
			Adds("faction", "faction tag of the player, grid or block owner", (item, arg) =>
			{
				IMyEntity ent = EntityOf(item);
				long id = item is IMyCharacter ? PlayerIdOf((IMyCharacter)item)
					: item is IMyCubeGrid ? (((IMyCubeGrid)item).BigOwners.Count > 0 ? ((IMyCubeGrid)item).BigOwners[0] : 0)
					: ent is IMyCubeBlock ? ((IMyCubeBlock)ent).OwnerId : -1;
				if (id < 0) return null;
				IMyFaction f = MyAPIGateway.Session.Factions.TryGetPlayerFaction(id);
				return f == null ? "none" : f.Tag;
			});
			Adds("faction.balance:", "Space Credits balance of a faction by tag", (item, arg) =>
			{
				if (!(item is IMySession)) return null;
				long bal;
				return FactionByTag(arg).TryGetBalanceInfo(out bal) ? (object)(double)bal : -1.0;
			}, (item, arg, val) =>
			{
				if (!(item is IMySession)) return false;
				IMyFaction f = FactionByTag(arg);
				long cur;
				if (!f.TryGetBalanceInfo(out cur)) throw new Exception("faction " + arg + " has no bank account");
				f.RequestChangeBalance((long)Number(val) - cur);
				return true;
			});
			Adds("rep:", "reputation with a faction (player rep:<TAG>, or world rep:<TAG1>:<TAG2>)", (item, arg) =>
			{
				IMyFactionCollection fc = MyAPIGateway.Session.Factions;
				if (item is IMyCharacter) return (double)fc.GetReputationBetweenPlayerAndFaction(PlayerIdOf((IMyCharacter)item), FactionByTag(arg).FactionId);
				if (item is IMySession)
				{
					string[] tags = arg.Split(':');
					if (tags.Length != 2) throw new Mistake("usage: world rep:<TAG1>:<TAG2>");
					return (double)fc.GetReputationBetweenFactions(FactionByTag(tags[0]).FactionId, FactionByTag(tags[1]).FactionId);
				}
				return null;
			}, (item, arg, val) =>
			{
				IMyFactionCollection fc = MyAPIGateway.Session.Factions;
				if (item is IMyCharacter) { fc.SetReputationBetweenPlayerAndFaction(PlayerIdOf((IMyCharacter)item), FactionByTag(arg).FactionId, (int)Number(val)); return true; }
				if (item is IMySession)
				{
					string[] tags = arg.Split(':');
					if (tags.Length != 2) throw new Mistake("usage: world rep:<TAG1>:<TAG2>=<value>");
					fc.SetReputation(FactionByTag(tags[0]).FactionId, FactionByTag(tags[1]).FactionId, (int)Number(val));
					return true;
				}
				return false;
			});
			Adds("relation:", "diplomatic relation (player relation:<TAG>, or world relation:<TAG1>:<TAG2>)", (item, arg) =>
			{
				IMyFactionCollection fc = MyAPIGateway.Session.Factions;
				if (item is IMyCharacter)
				{
					IMyFaction f = FactionByTag(arg);
					long pid = PlayerIdOf((IMyCharacter)item);
					return f.IsFriendly(pid) ? "Friendly" : f.IsEnemy(pid) ? "Enemies" : "Neutral";
				}
				if (item is IMySession)
				{
					string[] tags = arg.Split(':');
					if (tags.Length != 2) throw new Mistake("usage: world relation:<TAG1>:<TAG2>");
					return fc.GetRelationBetweenFactions(FactionByTag(tags[0]).FactionId, FactionByTag(tags[1]).FactionId).ToString();
				}
				return null;
			});
			Adds("stations", "total NPC economy stations across all factions", (item, arg) =>
			{
				if (!(item is IMySession)) return null;
				int count = 0;
				foreach (IMyFaction f in MyAPIGateway.Session.Factions.Factions.Values)
					count += f.Stations.Count;
				return (double)count;
			});
			Adds("store.items", "number of listings in a store or vending machine", (item, arg) =>
			{
				var s = EntityOf(item) as Sandbox.ModAPI.IMyStoreBlock;
				if (s == null) return null;
				var list = new List<IMyStoreItem>();
				s.GetStoreItems(list);
				return (double)list.Count;
			});
			Adds("store.list", "summary of listings in a store or vending machine", (item, arg) =>
			{
				var s = EntityOf(item) as Sandbox.ModAPI.IMyStoreBlock;
				if (s == null) return null;
				var list = new List<IMyStoreItem>();
				s.GetStoreItems(list);
				var parts = new List<string>();
				foreach (IMyStoreItem it in list)
					parts.Add(it.StoreItemType + ":" + (it.Item.HasValue ? Short(it.Item.Value) : it.PrefabName ?? it.ItemType.ToString()) + "x" + it.Amount + "@" + it.PricePerUnit);
				return parts.Count == 0 ? "empty" : Some(parts, 12);
			});
			Adds("contracts", "available contracts on a contract block, or inactive contracts in world", (item, arg) =>
			{
				if (item is IMySession) return (double)CountOf(MyAPIGateway.ContractSystem.InactiveContracts);
				IMyEntity e = EntityOf(item);
				if (e == null) return null;
				var avail = MyAPIGateway.ContractSystem.GetAvailableContractsForBlock(e.EntityId);
				return avail.Count >= 0 ? (object)(double)avail.Count : 0.0;
			});
			Adds("contracts.active", "number of active contracts in the world", (item, arg) =>
			{
				return item is IMySession ? (object)(double)CountOf(MyAPIGateway.ContractSystem.ActiveContracts) : null;
			});
			Adds("contract:", "state of a contract by id or 'last'", (item, arg) =>
			{
				return item is IMySession ? MyAPIGateway.ContractSystem.GetContractState(ContractId(arg)).ToString() : null;
			});
			Adds("research", "block subtypes unlocked by progression for the player", (item, arg) =>
			{
				if (!(item is IMyCharacter)) return null;
				List<MyDefinitionId> unlocked = UnlockedResearch(PlayerIdOf((IMyCharacter)item));
				return unlocked.Count == 0 ? "none" : Some(unlocked.ConvertAll(id => string.IsNullOrEmpty(id.SubtypeName) ? Short(id) : id.SubtypeName), 20);
			});
			Adds("research:", "whether a block is in the player's unlocked research list", (item, arg) =>
			{
				if (!(item is IMyCharacter)) return null;
				MyCubeBlockDefinition def = BlockDefinition(arg, null);
				return UnlockedResearch(PlayerIdOf((IMyCharacter)item)).Exists(id => id == def.Id);
			});
		}

		// ---- commands ------------------------------------------------------------------------------

		void AddIndustryCommands()
		{
			On("transfer", "transfer <from>[:inv] <to>[:inv] <item> [amount] [direct] [pull]", "moves items between inventories through conveyors (direct skips conveyors; pull uses conveyor pull)", args =>
			{
				bool direct = args.Flag("direct"), pull = args.Flag("pull");
				args.Need(3);
				int sIdx, dIdx;
				IMyEntity src = InventoryEntity(args[0], out sIdx), dst = InventoryEntity(args[1], out dIdx);
				MyDefinitionId id = Item(args[2]);
				double amt = args.Count > 3 ? Number(args[3]) : 0;
				var sInv = (VRage.Game.ModAPI.IMyInventory)src.GetInventory(sIdx);
				var dInv = (VRage.Game.ModAPI.IMyInventory)dst.GetInventory(dIdx);
				if (pull)
				{
					var dstBlock = dst as IMyCubeBlock;
					if (dstBlock == null) throw new Exception(args[1] + " is not a block");
					MyFixedPoint want = amt > 0 ? (MyFixedPoint)amt : sInv.GetItemAmount(id);
					if (dstBlock.CubeGrid.ConveyorSystem.PullItem(id, want, dstBlock, dInv, false) > 0)
						return;
					// PullItem computes the route cache in parallel on the first call; retry after a few ticks.
					int next = tick + 10;
					WaitFor(() =>
					{
						if (tick < next) return false;
						next = tick + 10;
						return dstBlock.CubeGrid.ConveyorSystem.PullItem(id, want, dstBlock, dInv, false) > 0;
					}, 3, "conveyor pull of " + Short(id));
					return;
				}
				List<VRage.Game.ModAPI.IMyInventoryItem> list = sInv.GetItems();
				for (int i = 0; i < list.Count; i++)
					if (list[i].Content.GetId() == id)
					{
						if (!sInv.TransferItemTo(dInv, i, null, true, amt > 0 ? (MyFixedPoint?)((MyFixedPoint)amt) : null, !direct))
							throw new Exception("transfer of " + Short(id) + " from " + args[0] + " to " + args[1] + " failed (not connected, filtered or full)");
						return;
					}
				throw new Exception(args[0] + " has no " + Short(id));
			});

			On("queue", "queue <blocks> <blueprint> <amount> | queue <blocks> clear", "adds a blueprint to a production block queue, or clears the queue", args =>
			{
				args.Need(2);
				bool clear = Same(args[1], "clear");
				MyBlueprintDefinitionBase bp = clear ? null : Blueprint(args[1]);
				MyFixedPoint amt = clear ? (MyFixedPoint)0 : (MyFixedPoint)Number(args.Count > 2 ? args[2] : "1");
				foreach (object item in Items(Find(args[0])))
				{
					var prod = EntityOf(item) as Sandbox.ModAPI.IMyProductionBlock;
					if (prod == null) throw new Exception(Label(item) + " is not a production block");
					if (clear) { prod.ClearQueue(); continue; }
					if (!prod.CanUseBlueprint(bp)) throw new Exception(Label(item) + " cannot produce " + Short(bp.Id));
					prod.AddQueueItem(bp, amt);
				}
			});

			On("farm", "farm <plot> plant <seed> | farm <plot> harvest <dest> | farm <plot> clear", "plants, harvests or clears a farm plot", args =>
			{
				args.Need(2);
				string op = args[1];
				foreach (object item in Items(Find(args[0])))
				{
					Sandbox.ModAPI.IMyFarmPlotLogic f = FarmOf(item);
					if (f == null) throw new Exception(Label(item) + " has no farm plot logic");
					if (Same(op, "plant"))
					{
						if (!f.PlantSeed(Item(args[2]))) throw new Exception("could not plant " + args[2] + " in " + Label(item));
					}
					else if (Same(op, "harvest"))
					{
						int idx;
						IMyEntity dst = InventoryEntity(args[2], out idx);
						if (!f.Harvest((VRage.Game.ModAPI.IMyInventory)dst.GetInventory(idx), true))
							throw new Exception(Label(item) + " is not harvestable");
					}
					else if (Same(op, "clear"))
					{
						if (!f.RemovePlant(false)) throw new Exception("nothing planted in " + Label(item));
					}
					else throw new Mistake("unknown farm action '" + op + "' (use plant, harvest or clear)");
				}
			});

			On("faction", "faction create <tag> <name> [npc] | join <tag> [npc] | kick <tag> | war <t1> <t2> | peace <t1> <t2> | remove <tag>", "manages factions, membership and diplomacy", args =>
			{
				args.Need(2);
				IMyFactionCollection fc = MyAPIGateway.Session.Factions;
				long pid = PlayerId();
				string op = args[0];
				if (Same(op, "create"))
				{
					args.Need(3);
					bool npc = args.Count > 3 && Same(args[3], "npc");
					if (npc) fc.CreateNPCFaction(args[1], args[2], "", "");
					else fc.CreateFactionNew(pid, args[1], args[2], "", "", MyFactionTypes.PlayerMade.ToString());
				}
				else if (Same(op, "join"))
				{
					bool npc = args.Count > 2 && Same(args[2], "npc");
					IMyFaction f = FactionByTag(args[1]);
					if (npc) fc.AddNewNPCToFaction(f.FactionId);
					else { fc.SendJoinRequest(f.FactionId, pid); fc.AcceptJoin(f.FactionId, pid); }
				}
				else if (Same(op, "kick")) fc.KickMember(FactionByTag(args[1]).FactionId, pid);
				else if (Same(op, "remove")) fc.RemoveFaction(FactionByTag(args[1]).FactionId);
				else if (Same(op, "war")) { args.Need(3); fc.DeclareWar(FactionByTag(args[1]).FactionId, FactionByTag(args[2]).FactionId); }
				else if (Same(op, "peace"))
				{
					args.Need(3);
					long a = FactionByTag(args[1]).FactionId, b = FactionByTag(args[2]).FactionId;
					fc.SendPeaceRequest(a, b); fc.AcceptPeace(a, b);
				}
				else throw new Mistake("unknown faction action '" + op + "'");
			});

			On("store", "store <block> offer <item|oxygen|hydrogen|grid:prefab> <amt> <price> [pcu=N] | order <item|oxygen|hydrogen> <amt> <price> | clear | next | prev | buy", "manages store listings or buys from a vending machine", args =>
			{
				int pcu = (int)Number(args.Option("pcu", "100"));
				args.Need(2);
				string op = args[1];
				foreach (object item in Items(Find(args[0])))
				{
					var store = EntityOf(item) as Sandbox.ModAPI.IMyStoreBlock;
					if (store == null) throw new Exception(Label(item) + " is not a store block");
					if (Same(op, "clear"))
					{
						var list = new List<IMyStoreItem>();
						store.GetStoreItems(list);
						foreach (IMyStoreItem it in list) store.RemoveStoreItem(it);
					}
					else if (Same(op, "offer") || Same(op, "order"))
					{
						args.Need(5);
						StoreItemTypes kind = Same(op, "offer") ? StoreItemTypes.Offer : StoreItemTypes.Order;
						int amt = (int)Number(args[3]), price = (int)Number(args[4]);
						string what = args[2];
						IMyStoreItem listing;
						if (Same(what, "oxygen")) listing = store.CreateStoreItem(amt, price, kind, ItemTypes.Oxygen);
						else if (Same(what, "hydrogen")) listing = store.CreateStoreItem(amt, price, kind, ItemTypes.Hydrogen);
						else if (what.StartsWith("grid:", StringComparison.OrdinalIgnoreCase))
						{
							if (kind == StoreItemTypes.Order) throw new Exception("store grid listings can only be offers, not orders");
							listing = store.CreateStoreItem(what.Substring(5), amt, price, pcu);
						}
						else listing = store.CreateStoreItem(Item(what), amt, price, kind);
						listing.IsCustomStoreItem = Same(what, "oxygen") || Same(what, "hydrogen") || what.StartsWith("grid:", StringComparison.OrdinalIgnoreCase);
						store.InsertStoreItem(listing);
						if (store is Sandbox.ModAPI.IMyVendingMachine) resumeAt = tick + 105; // vending refreshes its shop list every 100 ticks
					}
					else
					{
						var vm = store as Sandbox.ModAPI.IMyVendingMachine;
						if (vm == null) throw new Exception(Label(item) + " is not a vending machine");
						if (Same(op, "next")) vm.SelectNextItem();
						else if (Same(op, "prev")) vm.SelectPreviewsItem();
						else if (Same(op, "buy")) { vm.Buy(); resumeAt = tick + 5; }
						else throw new Mistake("unknown store action '" + op + "'");
					}
				}
			});

			On("contract", "contract <block> add <hauling|acquisition|repair|search|bounty|custom> [reward=] [collateral=] [minutes=] [end=] [item=] [amount=] [grid=] [radius=] [def=] | contract accept|finish|fail|abandon|remove <id|last>", "creates and drives contracts", args =>
			{
				args.Need(2);
				string op = args[0];
				if (Same(op, "accept"))
				{
					MyActivationResults r = MyAPIGateway.ContractSystem.AcceptContract(PlayerId(), ContractId(args[1]));
					if (r != MyActivationResults.Success) throw new Exception("AcceptContract returned " + r);
					return;
				}
				if (Same(op, "finish")) { if (!MyAPIGateway.ContractSystem.TryFinishCustomContract(ContractId(args[1]))) throw new Exception("TryFinishCustomContract failed"); return; }
				if (Same(op, "fail")) { if (!MyAPIGateway.ContractSystem.TryFailCustomContract(ContractId(args[1]))) throw new Exception("TryFailCustomContract failed"); return; }
				if (Same(op, "abandon")) { if (!MyAPIGateway.ContractSystem.TryAbandonCustomContract(ContractId(args[1]), PlayerId())) throw new Exception("TryAbandonCustomContract failed"); return; }
				if (Same(op, "remove")) { if (!MyAPIGateway.ContractSystem.RemoveContract(ContractId(args[1]))) throw new Exception("RemoveContract failed"); return; }

				int reward = (int)Number(args.Option("reward", "1000"));
				int collateral = (int)Number(args.Option("collateral", "0"));
				int minutes = (int)Number(args.Option("minutes", "30"));
				string endSpec = args.Option("end", ""), itemSpec = args.Option("item", "Ingot/Iron"), gridSpec = args.Option("grid", ""), defSpec = args.Option("def", "ContractTypeDefinition/Deliver_LowRisk");
				int amount = (int)Number(args.Option("amount", "10"));
				double radius = Number(args.Option("radius", "1000"));
				args.Need(3);
				if (!Same(args[1], "add")) throw new Mistake("usage: contract <block> add <kind> ...");
				IMyEntity start = SingleEntity(args[0]);
				long endId = string.IsNullOrEmpty(endSpec) ? start.EntityId : SingleEntity(endSpec).EntityId;
				string kind = args[2];
				long id = 0;
				bool ok;
				if (Same(kind, "hauling")) ok = MyVisualScriptLogicProvider.AddHaulingContract(start.EntityId, reward, collateral, minutes, endId, out id);
				else if (Same(kind, "acquisition")) ok = MyVisualScriptLogicProvider.AddAcquisitionContract(start.EntityId, reward, collateral, minutes, endId, Item(itemSpec), amount, out id);
				else if (Same(kind, "repair")) ok = MyVisualScriptLogicProvider.AddRepairContract(start.EntityId, reward, collateral, minutes, Find(gridSpec).Entity.EntityId, out id);
				else if (Same(kind, "search")) ok = MyVisualScriptLogicProvider.AddSearchContract(start.EntityId, reward, collateral, minutes, Find(gridSpec).Entity.EntityId, radius, out id);
				else if (Same(kind, "bounty")) ok = MyVisualScriptLogicProvider.AddBountyContract(start.EntityId, reward, collateral, minutes, PlayerId(), out id);
				else if (Same(kind, "custom"))
				{
					MyDefinitionId cid;
					if (!MyDefinitionId.TryParse("MyObjectBuilder_" + defSpec.Replace("MyObjectBuilder_", ""), out cid))
						throw new Exception("invalid contract definition '" + defSpec + "'");
					long? customEnd = string.IsNullOrEmpty(endSpec) ? (long?)null : endId;
					MyAddContractResultWrapper w = MyAPIGateway.ContractSystem.AddContract(new MyContractCustom(cid, start.EntityId, reward, collateral, minutes, "", "", 10, 10, customEnd));
					ok = w.Success; id = w.ContractId;
				}
				else throw new Mistake("unknown contract kind '" + kind + "'");
				if (!ok) throw new Exception("failed to add " + kind + " contract");
				lastContractId = id;
			});

			On("service", "service <terminal> repair|salvage <grid>", "runs a station services terminal repair or salvage on a grid", args =>
			{
				args.Need(3);
				IMyEntity term = SingleEntity(args[0]);
				long gridId = Find(args[2]).Entity.EntityId;
				bool done = false;
				string error = null;
				if (Same(args[1], "repair"))
				{
					IMyRepairServiceComponent svc;
					if (!term.Components.TryGet(out svc)) throw new Exception(args[0] + " has no repair service");
					svc.RequestRepairQuote(gridId, quote =>
					{
						if (quote == null) { error = "no repair quote returned"; done = true; return; }
						svc.RequestRepair(quote, res => { if (res != RepairResult.Success) error = "repair returned " + res; done = true; });
					});
				}
				else if (Same(args[1], "salvage"))
				{
					IMySalvageServiceComponent svc;
					if (!term.Components.TryGet(out svc)) throw new Exception(args[0] + " has no salvage service");
					svc.RequestQuote(quote =>
					{
						if (quote == null) { error = "no salvage quote returned"; done = true; return; }
						svc.RequestAcceptOffer(ok => { if (!ok) error = "salvage offer rejected"; done = true; }, quote);
					}, gridId);
				}
				else throw new Mistake("unknown service '" + args[1] + "' (use repair or salvage)");
				WaitFor(() => { if (!done) return false; if (error != null) throw new Exception(error); return true; }, 10, "station " + args[1] + " service");
			});

			On("research", "research unlock|lock|require <block> | research clear | research whitelist <bool>", "changes progression unlock state for the player", args =>
			{
				args.Need(1);
				long pid = PlayerId();
				string op = args[0];
				if (Same(op, "clear")) { MyVisualScriptLogicProvider.PlayerResearchClear(pid); return; }
				if (Same(op, "whitelist")) { args.Need(2); MyVisualScriptLogicProvider.ResearchListWhitelist(Bool(args[1])); return; }
				args.Need(2);
				MyDefinitionId id = BlockDefinition(args[1], null).Id;
				if (Same(op, "unlock")) MyVisualScriptLogicProvider.PlayerResearchUnlock(pid, id);
				else if (Same(op, "lock")) MyVisualScriptLogicProvider.PlayerResearchLock(pid, id);
				else if (Same(op, "require")) MyVisualScriptLogicProvider.ResearchListAddItem(id);
				else throw new Mistake("unknown research action '" + op + "'");
			});

			On("turn", "turn <blocks> <forward> <up> [at=x,y,z]", "rotates (and optionally moves) blocks in place on their grid", args =>
			{
				string at = args.Option("at", "");
				args.Need(3);
				var fwd = Choice<Base6Directions.Direction>(args[1]);
				var up = Choice<Base6Directions.Direction>(args[2]);
				if (Base6Directions.GetAxis(fwd) == Base6Directions.GetAxis(up))
					throw new Exception("forward and up cannot share an axis");
				Target target = Find(args[0]);
				if (target.Blocks == null) throw new Exception("name the blocks: " + args[0] + "/<block>");
				foreach (IMySlimBlock block in target.Blocks)
				{
					IMyCubeGrid grid = block.CubeGrid;
					MyObjectBuilder_CubeBlock ob = block.GetObjectBuilder(true);
					ob.EntityId = 0;
					ob.BlockOrientation = new SerializableBlockOrientation(fwd, up);
					if (at.Length > 0) ob.Min = Vector3I.Round(Vector(at));
					grid.RemoveBlock(block, true);
					if (grid.AddBlock(ob, false) == null)
						throw new Exception("the game refused the turned block " + NameOf(block));
				}
			});
		}

		// ---- helpers -------------------------------------------------------------------------------

		static long PlayerId()
		{
			IMyPlayer p = MyAPIGateway.Session.Player;
			if (p == null) throw new Exception("no local player");
			return p.IdentityId;
		}

		static MyDefinitionId GasId(string name)
		{
			switch (name.ToLowerInvariant())
			{
				case "e": case "power": case "electricity": return MyResourceDistributorComponent.ElectricityId;
				case "h2": case "hydrogen": return MyResourceDistributorComponent.HydrogenId;
				case "o2": case "oxygen": return MyResourceDistributorComponent.OxygenId;
				case "h2o": case "water": return MyResourceDistributorComponent.WaterId;
				default: return new MyDefinitionId(typeof(MyObjectBuilder_GasProperties), name);
			}
		}

		static object ResourceSinkValue(object item, string arg, int which)
		{
			IMyEntity e = EntityOf(item);
			MyResourceSinkComponent sink = e == null ? null : e.Components.Get<MyResourceSinkComponent>();
			if (sink == null) return null;
			MyDefinitionId id = GasId(arg);
			if (which == 0) return (double)sink.CurrentInputByType(id);
			if (which == 1) return (double)sink.RequiredInputByType(id);
			if (which == 2) return (double)sink.MaxRequiredInputByType(id);
			return (double)sink.SuppliedRatioByType(id);
		}

		static object ResourceSourceValue(object item, string arg, bool max)
		{
			IMyEntity e = EntityOf(item);
			MyResourceSourceComponent src = e == null ? null : e.Components.Get<MyResourceSourceComponent>();
			if (src == null) return null;
			MyDefinitionId id = GasId(arg);
			return max ? (double)src.MaxOutputByType(id) : (double)src.CurrentOutputByType(id);
		}

		static Sandbox.ModAPI.IMyFarmPlotLogic FarmOf(object item)
		{
			IMyEntity e = EntityOf(item);
			Sandbox.ModAPI.IMyFarmPlotLogic f;
			return e != null && e.Components.TryGet(out f) ? f : null;
		}

		IMyEntity SingleEntity(string spec)
		{
			Target t = Find(spec);
			if (t.Blocks != null)
			{
				if (t.Blocks.Count != 1 || t.Blocks[0].FatBlock == null) throw new Exception(spec + " must name one functional block");
				return t.Blocks[0].FatBlock;
			}
			if (t.Entity == null) throw new Exception(spec + " is not an entity");
			return t.Entity;
		}

		IMyEntity InventoryEntity(string spec, out int idx)
		{
			idx = 0;
			int colon = spec.LastIndexOf(':');
			if (colon > 0 && int.TryParse(spec.Substring(colon + 1), out idx))
				spec = spec.Substring(0, colon);
			IMyEntity e = SingleEntity(spec);
			if (idx < 0 || idx >= e.InventoryCount)
				throw new Exception(e.DisplayName + " has " + e.InventoryCount + " inventories");
			return e;
		}

		static MyBlueprintDefinitionBase Blueprint(string name)
		{
			MyDefinitionId id;
			if (name.IndexOf('/') > 0 && MyDefinitionId.TryParse("MyObjectBuilder_" + name.Replace("MyObjectBuilder_", ""), out id))
			{
				MyBlueprintDefinitionBase exact = MyDefinitionManager.Static.GetBlueprintDefinition(id);
				if (exact != null) return exact;
			}
			var all = new List<string>();
			MyBlueprintDefinitionBase suffix = null;
			foreach (MyBlueprintDefinitionBase bp in MyDefinitionManager.Static.GetBlueprintDefinitions())
			{
				if (Same(bp.Id.SubtypeName, name)) return bp;
				if (suffix == null && bp.Id.SubtypeName.EndsWith("_" + name, StringComparison.OrdinalIgnoreCase)) suffix = bp;
				all.Add(bp.Id.SubtypeName);
			}
			if (suffix != null) return suffix;
			throw new Mistake("no blueprint '" + name + "'; close to it: " + Close(name, all));
		}

		static IMyFaction FactionByTag(string tag)
		{
			IMyFaction f = MyAPIGateway.Session.Factions.TryGetFactionByTag(tag);
			if (f != null) return f;
			var tags = new List<string>();
			foreach (IMyFaction x in MyAPIGateway.Session.Factions.Factions.Values)
				tags.Add(x.Tag);
			throw new Mistake("no faction '" + tag + "'; close to it: " + Close(tag, tags));
		}

		long ContractId(string text)
		{
			if (Same(text, "last"))
			{
				if (lastContractId == 0) throw new Exception("no contract created yet");
				return lastContractId;
			}
			return Long(text);
		}

		static int CountOf<T>(IEnumerable<T> items)
		{
			int n = 0;
			if (items != null) foreach (T _ in items) n++;
			return n;
		}

		static List<MyDefinitionId> UnlockedResearch(long identityId)
		{
			var found = new List<MyDefinitionId>();
			MyObjectBuilder_Checkpoint cp = MyAPIGateway.Session.GetCheckpoint("probe");
			if (cp == null || cp.SessionComponents == null) return found;
			foreach (MyObjectBuilder_SessionComponent sc in cp.SessionComponents)
			{
				var res = sc as MyObjectBuilder_SessionComponentResearch;
				if (res == null || res.Researches == null) continue;
				foreach (MyObjectBuilder_SessionComponentResearch.ResearchData d in res.Researches)
					if (d.IdentityId == identityId && d.Definitions != null)
						foreach (SerializableDefinitionId defId in d.Definitions)
							found.Add(defId);
			}
			return found;
		}
	}
}
