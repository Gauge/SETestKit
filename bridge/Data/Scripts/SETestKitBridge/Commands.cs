using System;
using System.Collections.Generic;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Interfaces;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Game.ModAPI.Interfaces;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;

namespace SETestKitBridge
{
	/// <summary>The basic commands: looking, making, changing, checking and time.</summary>
	public partial class Bridge
	{
		partial void AddBasics()
		{
			// look
			On("status", "status", "simulation speed, number of grids, seconds since the world loaded, creative or survival", args =>
				Say("sim=" + Num(MyAPIGateway.Physics.SimulationRatio) + " grids=" + Grids().Count + " time=" + Num(tick / (double)Hz) + "s"
					+ (MyAPIGateway.Session.CreativeMode ? " creative" : " survival")));
			On("grids", "grids", "the names of all grids", args => Say(Some(Grids().ConvertAll(g => g.DisplayName), 40)));
			On("blocks", "blocks <grid>[/blocks]", "what it is made of, counted", args =>
			{
				Target target = Find(args[0]);
				if (target.Blocks == null && target.Grid == null)
					throw new Exception(args[0] + " is not a grid");
				Say(target.Blocks != null ? Some(Counted(target.Blocks.ConvertAll(b => NameOf(b))), 40) : Some(Census(target.Grid), 40));
			});
			On("get", "get <target> [value ...]", "values; without any, a summary. props lists them", args => Get(args[0], args.From(1)));
			On("props", "props <target> [word]", "every value, terminal property, action and button it has, or those containing a word", args =>
				Props(Find(args[0]), args.Count > 1 ? args[1] : ""));
			On("echo", "echo <text>", "prints it back", args => Say(string.Join(" ", args.Words)));

			// make
			On("build", "build <name> <block>[*n][@x,y,z][:F,U] ... [at=<place>] [ship] [pin] [built=50] [charge=50] [fill=50] [owner=player] [share=Faction] [group=<name>:x,y,z;x,y,z] [noplate]",
				"a station (or ship) of blocks in a row on an armour plate, complete and charged. @x,y,z places a block in that cell instead, :Forward,Up turns it", Build);
			On("spawn", "spawn <name> <blueprint|prefab|file.sbc> [at=<place>] [station|ship] [pin]", "a blueprint of the player's, a prefab or a blueprint file", args =>
			{
				var options = Placing(args);
				Spawn(args[0], args[1], options);
			});
			On("remove", "remove <target> ...", "deletes grids, blocks or characters", args =>
			{
				args.Need(1);
				foreach (string name in args.Words)
					Remove(Find(name));
			});
			On("clear", "clear", "deletes every grid, item and creature that was not there when the world loaded, and puts the ground, world settings, promote levels and the player back", args =>
			{
				StopPilot();
				ClearCost();
				CloseDialogs();
				StopWatching();
				watched.Clear();
				eventRecording.Clear();
				eventLogs.Clear();
				RemoveTriggers();
				foreach (string name in new List<string>(named.Keys))
					Discard(name);
				RemoveNew();
				pinned.Clear();
				marks.Clear();
				RestoreGround();
				RestoreSettings();
				RestorePromoteLevels();
				RestorePlayer();
			});

			Adds("owner", "who owns a grid or block: player, client, nobody, pirate, a faction tag, a player's name or an id; add ,All ,Faction or ,None to share it", null, WriteOwner);

			// change
			On("set", "set <target> <value>=<new> ...", "changes values: terminal properties, names, items, world settings", args =>
			{
				args.Need(2);
				Set(Find(args[0]), args.From(1));
			});
			On("rebuild", "rebuild <blocks> <saved field>=<new> ...", "changes saved state that has no setter, by building the block again in place from its saved form", args =>
			{
				var fields = new Dictionary<string, string>();
				foreach (string change in args.From(1))
					fields[change.Substring(0, Math.Max(0, change.IndexOf('=')))] = change.Substring(change.IndexOf('=') + 1);
				if (fields.Count == 0 || fields.ContainsKey(""))
					throw new Mistake("usage: rebuild <blocks> <saved field>=<new> ...");
				Target target = Find(args[0]);
				if (target.Blocks == null)
					throw new Exception("name the blocks: " + args[0] + "/<block>");
				foreach (IMySlimBlock block in target.Blocks)
					Rebuild(block, fields);
			});
			On("press", "press <blocks> <action or button>", "a toolbar action or a terminal button, the mod's own included. A hidden or greyed-out button fails", args => Press(Find(args[0]), args[1]));
			On("move", "move <target> <place>", "teleports a grid, which keeps facing as it did, or the player", args => Move(Find(args[0]), args[1]));
			On("mark", "mark <name> <place>", "remembers a place and the way it faces. It is then a place like any other, so start+0,0,-1000 is 1000 m ahead of it", args =>
				marks[args[0]] = Site(args[1], 0, false));
			Adds("distance:", "metres from a place: distance:start, distance:rover, distance:start+0,0,-1000", (item, place) =>
			{
				IMyEntity entity = EntityOf(item);
				return entity == null ? null : (object)Vector3D.Distance(entity.WorldMatrix.Translation, Site(place, 0, false).Translation);
			});
			On("pin", "pin <target>", "holds it in place: forces act on it but do not move it", args =>
			{
				Target target = Find(args[0]);
				if (target.Blocks != null || target.Entity == null)
					throw new Exception("only grids and characters can be pinned");
				pinned[target.Entity] = target.Entity.WorldMatrix;
			});
			On("unpin", "unpin <target>", "lets it move again", args =>
			{
				Target target = Find(args[0]);
				if (target.Blocks != null || target.Entity == null)
					throw new Exception("only grids and characters can be unpinned");
				pinned.Remove(target.Entity);
			});
			On("damage", "damage <target> <amount> [type=Bullet]", "damages blocks or a character", args =>
			{
				string type = args.Option("type", "Bullet");
				Damage(Find(args[0]), (float)Number(args[1]), type);
				resumeAt = tick + 2; // the game applies damage on a later tick
			});
			On("explode", "explode <place> [radius=5]", "an explosion that damages what is there", args =>
			{
				float radius = (float)Number(args.Option("radius", "5"));
				MyVisualScriptLogicProvider.CreateExplosion(Site(args[0], 1, false).Translation, radius);
				resumeAt = tick + 2;
			});

			// check
			On("expect", "expect <target> <value>=<wanted> ... [within=0]", "passes or fails, and carries on. Also != < <= > >= ~ (contains) !~, and a name alone for true; exists and count= work on any target", args => Expect(false, args));
			On("until", "until <target> <value>=<wanted> ... [within=60]", "waits for it; what follows is not run if it never happens", args => Expect(true, args));
			On("fails", "fails <command>", "passes when the game or the mod refuses that command, such as press on a greyed-out button. A name that does not exist is not refused: it is an error", args =>
			{
				if (current.Text.Length <= 6)
					throw new Mistake("usage: fails <command>");
				Fails(current.Text.Substring(6));
			});

			// time
			On("wait", "wait <seconds>", "game seconds", args => { resumeAt = tick + (int)(Seconds(args[0]) * Hz); });
			On("save", "save", "saves the world", args =>
			{
				if (!MyAPIGateway.Session.Save())
					throw new Exception("the game refused to save");
			});
			On("reload", "reload", "loads the world again from its last save, with scripts compiled anew", args => Reload());

			// view
			On("view", "view <target>|player [from=Forward] [dist=]", "points the camera at it, for shot and looks: from one of its sides (an LCD shows on its Backward side), else from above behind", args =>
			{
				double dist = Number(args.Option("dist", "0"));
				View(args[0], args.Option("from", ""), dist);
			});
		}

		static Dictionary<string, string> Placing(Args args)
		{
			var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			options["at"] = args.Option("at", "here");
			foreach (string flag in new[] { "ship", "station", "pin" })
				if (args.Flag(flag))
					options[flag] = "";
			return options;
		}

		static double Seconds(string text)
		{
			double seconds = Number(text.TrimEnd('s', 'S'));
			if (seconds < 0)
				throw new Exception(text + " is before now");
			return seconds;
		}

		// ---- reading, changing and checking --------------------------------------------------------

		void Get(string text, List<string> names)
		{
			Target target = Find(text);
			// Blocks that read the same share a line.
			var order = new List<string>();
			var owners = new Dictionary<string, List<string>>();
			foreach (object item in Items(target))
			{
				string values = names.Count > 0 ? "" : Summary(item);
				foreach (string name in names)
					values += " " + name + "=" + Text_(ReadValue(item, name));
				List<string> same;
				if (!owners.TryGetValue(values, out same))
				{
					owners[values] = same = new List<string>();
					order.Add(values);
				}
				same.Add(Label(item));
			}
			for (int i = 0; i < order.Count && i < 12; i++)
				Say((target.Count == 1 ? "" : Some(Counted(owners[order[i]]), 3) + ":") + (target.Count == 1 ? order[i].Trim() : order[i]));
			if (order.Count > 12)
				Say("+" + (order.Count - 12) + " more; narrow the target");
		}

		/// <summary>What is worth knowing first: what it is, then only what is not as it should be.</summary>
		static string Summary(object item)
		{
			if (item is IMySession)
				return " creative=" + Text_(((IMySession)item).CreativeMode) + " mods=" + ReadWorld((IMySession)item, "mods", "mods");
			if (item is MyDefinitionBase)
				return " " + Short(((MyDefinitionBase)item).Id) + " mod=" + DefinitionValue((MyDefinitionBase)item, "mod");
			var block = item as IMySlimBlock;
			string[] names = block != null ? new[] { "type", "subtype" }
				: item is IMyCharacter ? new[] { "pos", "health", "oxygen", "energy", "items" }
				: item is IMyCubeGrid ? new[] { "name", "blocks", "mass", "speed", "static", "pos" }
				: new[] { "name", "id", "pos" };
			string text = "";
			foreach (string name in names)
				text += " " + name + "=" + Text_(ReadValue(item, name));
			if (block == null)
				return text;
			var functional = block.FatBlock as IMyFunctionalBlock;
			if (functional != null) text += functional.Enabled ? "" : " enabled=false";
			if (block.FatBlock != null) text += block.FatBlock.IsWorking ? " working" : block.FatBlock.IsFunctional ? " not working" : " not functional";
			double integrity = (double)ReadValue(block, "integrity");
			if (integrity < 99.9) text += " integrity=" + Num(integrity);
			if (block.FatBlock is IMyBatteryBlock) text += " charge=" + Text_(ReadValue(block, "charge"));
			if (block.FatBlock is IMyGasTank) text += " fill=" + Text_(ReadValue(block, "fill"));
			if (block.FatBlock != null && block.FatBlock.InventoryCount > 0) text += " items: " + Contents(block.FatBlock);
			return text;
		}

		void Set(Target target, List<string> changes)
		{
			foreach (string change in changes)
			{
				int eq = change.IndexOf('=');
				if (eq <= 0)
					throw new Exception("'" + change + "' is not name=value");
				foreach (object item in Items(target))
					SetValue(item, change.Substring(0, eq), change.Substring(eq + 1));
			}
		}

		void Fails(string command)
		{
			Func<bool> wait;
			try
			{
				Run(command);
				wait = waiting ?? (() => true);
			}
			catch (Exception e) when (!(e is Terminal.NeverOpened || e is Mistake))
			{
				Result("pass", "");
				return;
			}
			waiting = () =>
			{
				try
				{
					if (!wait())
						return false;
				}
				catch (Exception e) when (!(e is Mistake))
				{
					Result("pass", "");
					return true;
				}
				Result("fail", "was not refused: " + command);
				return true;
			};
		}

		/// <summary>
		/// expect checks now, or within a time, and carries on; until waits (60 s unless within=) and, if it never
		/// comes true, drops the commands after it.
		/// </summary>
		void Expect(bool required, Args args)
		{
			args.Need(2);
			string target = args[0];
			double within = required ? 60 : 0;
			var conditions = new List<Condition>();
			within = Seconds(args.Option("within", Num(within)));
			foreach (string arg in args.From(1))
				conditions.Add(Condition.Parse(arg));
			if (conditions.Count == 0)
				throw new Exception("nothing to check: name=value");
			string wanted = target + " " + string.Join(" ", conditions.ConvertAll(c => c.Text));
			int started = tick, limit = tick + (int)(within * Hz);

			Func<bool> settled = () =>
			{
				string unmet = Unmet(target, conditions);
				if (unmet == null)
				{
					Result("pass", wanted + (tick > started ? " after " + Num((tick - started) / (double)Hz) + "s" : ""));
					return true;
				}
				if (tick < limit)
					return false;
				string problem = wanted + (within > 0 ? " within " + Num(within) + "s" : "") + ": " + unmet;
				if (required)
					throw new Exception(problem);
				Result("fail", problem);
				return true;
			};
			if (!settled())
				waiting = settled;
		}

		// ---- terminals -----------------------------------------------------------------------------

		void Props(Target target, string word)
		{
			foreach (object item in Items(target))
			{
				var slim = item as IMySlimBlock;
				var block = slim == null ? null : slim.FatBlock as IMyTerminalBlock;
				if (block != null && PlayerAlive() && !Terminal.Known(block))
					throw new Terminal.NeverOpened(block, "");
				Listed("more values", ApplicableValues(item), word);
				Listed("values", new List<string>((slim != null ? BlockValues : item is IMyEntity ? EntityValues : "").Split(' ')), word);
				if (block != null)
				{
					var actions = new List<ITerminalAction>();
					block.GetActions(actions);
					Listed("properties", PropertyNames(block), word);
					Listed("actions", actions.ConvertAll(a => a.Id), word);
					Listed("buttons", Terminal.Of(block).FindAll(c => c.Button != null).ConvertAll(c => c.Id), word);
				}
				Listed("saved", FieldNames(Xml(item is IMySession ? (object)((IMySession)item).SessionSettings
					: item is MyDefinitionBase ? ((MyDefinitionBase)item).GetObjectBuilder() : SavedForm(item))), word);
				return; // blocks of one kind share these
			}
		}

		static List<string> ApplicableValues(object item)
		{
			var names = new List<string>();
			foreach (KeyValuePair<string, List<Value>> entry in values)
			{
				bool colon = entry.Key.EndsWith(":");
				foreach (Value v in entry.Value)
				{
					if (v.Read == null)
					{
						if (Same(entry.Key, "owner") && (item is IMySlimBlock || item is IMyCubeGrid)
							|| Same(entry.Key, "monitor") && FatOf<IMyEventControllerBlock>(item) != null
							|| Same(entry.Key, "speeddebuff") && item is IMyCharacter)
						{
							names.Add(entry.Key);
							break;
						}
						continue;
					}
					try
					{
						if (v.Read(item, "") != null)
						{
							names.Add(entry.Key);
							break;
						}
					}
					catch (Exception)
					{
						// Parameterized values check the target type before parsing the argument.
						if (colon)
						{
							names.Add(entry.Key);
							break;
						}
					}
				}
			}
			return names;
		}

		void Listed(string what, List<string> names, string word)
		{
			names = names.FindAll(n => n.Length > 0 && Has(n, word));
			if (names.Count > 0)
				Say(what + ": " + Some(names, 60));
		}

		/// <summary>Runs a toolbar action, or clicks a terminal button, by id. The mod's own are included.</summary>
		void Press(Target target, string id)
		{
			foreach (object item in Items(target))
			{
				var slim = item as IMySlimBlock;
				var block = slim == null ? null : slim.FatBlock as IMyTerminalBlock;
				if (block == null)
					throw new Exception(Label(item) + " has no terminal");
				WithinReach(block);
				Terminal.Control button = Terminal.Of(block).Find(c => c.Button != null && Same(c.Id, id));
				if (button != null)
				{
					// A player could not press a hidden or greyed-out button either.
					if (button.Visible != null && !button.Visible(block))
						throw new Exception("button " + id + " is hidden on " + NameOf(slim));
					if (button.Enabled != null && !button.Enabled(block))
						throw new Exception("button " + id + " is disabled on " + NameOf(slim));
					button.Button(block);
					continue;
				}
				var actions = new List<ITerminalAction>();
				block.GetActions(actions);
				ITerminalAction action = actions.Find(a => Same(a.Id, id));
				if (action == null)
					action = Terminal.ActionsOf(block).Find(a => Same(a.Id, id));
				if (action == null)
					throw Terminal.Unknown(block, "no action or button '" + id + "' on " + NameOf(slim) + "; it has " + Some(actions.ConvertAll(a => a.Id), 30));
				action.Apply(block);
			}
		}

		// ---- the world -----------------------------------------------------------------------------

		void Remove(Target target)
		{
			IMyPlayer player = MyAPIGateway.Session.Player;
			if (target.Entity == null && target.Blocks == null)
				throw new Exception("only grids, blocks and characters can be removed");
			if (player != null && target.Entity != null && target.Entity == player.Character)
				throw new Exception("the player cannot be removed: char player kill");
			if (target.Blocks != null)
				foreach (IMySlimBlock block in target.Blocks)
					block.CubeGrid.RemoveBlock(block, true);
			else
				target.Entity.Close();
		}

		void Move(Target target, string place)
		{
			if (target.Blocks != null || target.Entity == null)
				throw new Exception("only whole grids and characters move");
			MatrixD to = Site(place, target.Entity.WorldVolume.Radius, true);
			target.Entity.Teleport(to);
			if (pinned.ContainsKey(target.Entity))
				pinned[target.Entity] = to;
			if (target.Entity.Physics != null)
				target.Entity.Physics.LinearVelocity = Vector3.Zero;
		}

		static void Damage(Target target, float amount, string type)
		{
			foreach (object item in Items(target))
			{
				var victim = item as IMyDestroyableObject;
				if (victim == null)
					throw new Exception(Label(item) + " takes no damage itself: name its blocks (" + target.Text + "/*)");
				victim.DoDamage(amount, MyStringHash.GetOrCompute(type), true);
			}
		}

		void StopPlayedEffects()
		{
			if (playedEffects.Count == 0)
				return;
			foreach (MyParticleEffect fx in MyParticlesManager.Effects)
				if (playedEffects.Contains(fx.Id) && !fx.IsStopped)
					fx.Stop(true);
			playedEffects.Clear();
		}

		/// <summary>
		/// Stops the effects started since the world loaded, but not those on something still in it: what holds one
		/// stops it itself, and reads it again meanwhile (an exhaust its name), while a stopped one goes back to the
		/// game's pool emptied.
		/// </summary>
		HashSet<uint> StopNewEffects()
		{
			var stopping = new HashSet<uint>();
			HashSet<uint> kept = null;
			foreach (MyParticleEffect fx in MyParticlesManager.Effects)
			{
				if (originalEffects.Contains(fx.Id) || !fx.Autodelete)
					continue;
				if (!fx.IsStopped && fx.ParentID != uint.MaxValue)
				{
					if (kept == null)
						kept = RenderParents();
					if (kept.Contains(fx.ParentID))
						continue;
				}
				if (!fx.IsStopped)
					fx.Stop(true);
				stopping.Add(fx.Id);
			}
			playedEffects.Clear();
			return stopping;
		}

		/// <summary>What an effect can be attached to: the render objects of everything in the world, its blocks and their subparts.</summary>
		static HashSet<uint> RenderParents()
		{
			var ids = new HashSet<uint>();
			var all = new HashSet<IMyEntity>();
			MyAPIGateway.Entities.GetEntities(all);
			var blocks = new List<IMySlimBlock>();
			foreach (IMyEntity entity in all)
			{
				AddRenderParents(entity, ids);
				var grid = entity as IMyCubeGrid;
				if (grid == null)
					continue;
				blocks.Clear();
				grid.GetBlocks(blocks, b => b.FatBlock != null);
				foreach (IMySlimBlock block in blocks)
					AddRenderParents(block.FatBlock, ids);
			}
			return ids;
		}

		static void AddRenderParents(IMyEntity entity, HashSet<uint> ids)
		{
			if (entity.Render != null)
			{
				foreach (uint id in entity.Render.RenderObjectIDs)
					ids.Add(id);
				foreach (uint id in entity.Render.ParentIDs)
					ids.Add(id);
			}
			var me = entity as MyEntity;
			if (me != null && me.Subparts != null)
				foreach (MyEntitySubpart part in me.Subparts.Values)
					AddRenderParents(part, ids);
		}

		static bool AnyEffectActive(HashSet<uint> ids)
		{
			if (ids == null || ids.Count == 0)
				return false;
			foreach (MyParticleEffect fx in MyParticlesManager.Effects)
				if (ids.Contains(fx.Id))
					return true;
			return false;
		}

		/// <summary>Points the spectator camera at something, for a screenshot.</summary>
		void View(string name, string from, double dist)
		{
			if (Same(name, "player"))
			{
				IMyPlayer player = MyAPIGateway.Session.Player;
				if (player == null || player.Character == null)
					throw new Exception("the player has no character");
				MyAPIGateway.Session.SetCameraController(VRage.Game.MyCameraControllerEnum.Entity, player.Character);
				return;
			}
			Vector3D center, up;
			MatrixD frame;
			double defaultDist;
			MatrixD marked;
			if (marks.TryGetValue(name, out marked))
			{
				frame = marked;
				center = marked.Translation;
				MyPlanet planet = MyGamePruningStructure.GetClosestPlanet(center);
				up = planet != null ? Vector3D.Normalize(center - planet.PositionComp.GetPosition()) : marked.Up;
				defaultDist = 8;
			}
			else
			{
				Target target = Find(name);
				IMyEntity entity = target.Blocks != null && target.Blocks[0].FatBlock != null ? target.Blocks[0].FatBlock : target.Entity;
				if (entity == null)
					throw new Exception("'" + name + "' cannot be viewed");
				frame = entity.WorldMatrix;
				center = entity.WorldAABB.Center;
				MyPlanet planet = MyGamePruningStructure.GetClosestPlanet(center);
				up = planet != null ? Vector3D.Normalize(center - planet.PositionComp.GetPosition()) : frame.Up;
				defaultDist = entity.WorldAABB.HalfExtents.Length() * 2.5 + 3;
			}
			if (dist <= 0)
				dist = defaultDist;
			Vector3D side = frame.Backward + frame.Right * 0.6 + up * 0.5;
			if (from != "")
			{
				if (from.Contains(","))
				{
					Vector3D v = Vector(from);
					side = frame.Right * v.X + frame.Up * v.Y + frame.Backward * v.Z;
				}
				else
				{
					Base6Directions.Direction face = ParseDirection(from);
					side = frame.GetDirectionVector(face);
					up = frame.GetDirectionVector(Base6Directions.GetAxis(face) == Base6Directions.Axis.UpDown ? Base6Directions.Direction.Forward : Base6Directions.Direction.Up);
				}
			}
			Vector3D eye = center + Vector3D.Normalize(side) * dist;
			MyAPIGateway.Session.SetCameraController(VRage.Game.MyCameraControllerEnum.Spectator, null, eye);
			MySpectator.Static.Position = eye;
			MySpectator.Static.SetTarget(center, up);
		}
	}
}
