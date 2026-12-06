using System;
using System.Collections.Generic;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRageMath;

namespace SETestKitBridge
{
	/// <summary>Making grids (from blocks, blueprints and prefabs) and choosing where they go.</summary>
	public partial class Bridge
	{
		readonly Dictionary<IMyEntity, MatrixD> pinned = new Dictionary<IMyEntity, MatrixD>();

		/// <summary>How new blocks are made: built, charged and filled (percent), owned and shared.</summary>
		class Making
		{
			public float Built, Charge, Fill;
			public long Owner;
			public MyOwnershipShareModeEnum Share;

			public Making(Args args)
			{
				Built = (float)Number(args.Option("built", "100")) / 100;
				Charge = (float)Number(args.Option("charge", "100")) / 100;
				Fill = (float)Number(args.Option("fill", "100")) / 100;
				Owner = ResolveIdentity(args.Option("owner", MyAPIGateway.Utilities.IsDedicated ? "nobody" : "player"));
				Share = Choice<MyOwnershipShareModeEnum>(args.Option("share", "Faction"));
			}
		}

		/// <summary>One block as written: subtype[*n][@x,y,z][:Forward,Up].</summary>
		struct Spec
		{
			public string Block;
			public int Count;
			public Vector3I? Cell;
			public MyBlockOrientation? Turn;

			public Spec(string text)
			{
				Count = 1; Cell = null; Turn = null;
				int colon = text.IndexOf(':');
				if (colon > 0) { Turn = ParseOrientation(text.Substring(colon + 1)); text = text.Substring(0, colon); }
				int at = text.IndexOf('@');
				if (at > 0) { Cell = Vector3I.Round(Vector(text.Substring(at + 1))); text = text.Substring(0, at); }
				int star = text.LastIndexOf('*');
				if (star > 0) { Count = (int)Number(text.Substring(star + 1)); text = text.Substring(0, star); }
				if (Count < 1)
					throw new Exception(text + "*" + Count + ": how many must be 1 or more");
				Block = text;
			}
		}

		/// <summary>
		/// A row of blocks on an armour plate that holds them together. Each is a subtype (Type/Subtype when the
		/// subtype is empty or shared), with *4 for several, @x,y,z to choose the cell instead of the row, and
		/// :Forward,Up to turn it.
		/// </summary>
		void Build(Args args)
		{
			Dictionary<string, string> options = Placing(args);
			var finish = new Making(args);
			string group = args.Option("group", "");
			bool plate = !args.Flag("noplate");
			string name = args[0];
			args.Need(2);
			var builders = new List<MyObjectBuilder_CubeBlock>();
			MyCubeSize? size = null;
			int x = 0, depth = 1;

			foreach (string text in args.From(1))
			{
				var spec = new Spec(text);
				MyCubeBlockDefinition def = BlockDefinition(spec.Block, size);
				if (size.HasValue && size.Value != def.CubeSize)
					throw new Exception(spec.Block + " is a " + def.CubeSize + " grid block and the others are " + size.Value);
				size = def.CubeSize;
				MyBlockOrientation seated = spec.Turn ?? Seated(def);
				Matrix turn;
				seated.GetMatrix(out turn);
				Vector3I extent = Vector3I.Abs(Vector3I.Round(Vector3.TransformNormal((Vector3)def.Size, turn)));
				for (int i = 0; i < spec.Count; i++)
				{
					if (spec.Cell.HasValue)
					{
						builders.Add(Place(def, spec.Cell.Value + new Vector3I(i * extent.X, 0, 0), seated, finish));
						continue;
					}
					builders.Add(Place(def, new Vector3I(x, 0, 0), seated, finish));
					x += extent.X;
					depth = Math.Max(depth, extent.Z);
				}
			}
			if (plate)
			{
				MyCubeBlockDefinition armour = BlockDefinition(size == MyCubeSize.Large ? "LargeBlockArmorBlock" : "SmallBlockArmorBlock", size);
				float built = finish.Built;
				finish.Built = 1;
				for (int i = 0; i < x; i++)
					for (int k = 0; k < depth; k++)
						builders.Add(Place(armour, new Vector3I(i, -1, k), new MyBlockOrientation(Base6Directions.Direction.Forward, Base6Directions.Direction.Up), finish));
				finish.Built = built;
			}

			var grid = new MyObjectBuilder_CubeGrid
			{
				GridSizeEnum = size.Value,
				IsStatic = !options.ContainsKey("ship"),
				DisplayName = name,
				CubeBlocks = builders,
			};
			if (group != "")
			{
				int colon = group.IndexOf(':');
				if (colon <= 0)
					throw new Exception("group= must be name:x,y,z;x,y,z");
				var made = new MyObjectBuilder_BlockGroup { Name = group.Substring(0, colon), Blocks = new List<Vector3I>() };
				foreach (string cell in group.Substring(colon + 1).Split(';'))
					made.Blocks.Add(Vector3I.Round(Vector(cell)));
				grid.BlockGroups.Add(made);
			}
			int wanted = builders.Count;
			Add(name, new List<MyObjectBuilder_CubeGrid> { grid }, options);
			var placed = new List<IMySlimBlock>();
			((IMyCubeGrid)named[name]).GetBlocks(placed);
			if (placed.Count < wanted)
			{
				named[name].Close();
				named.Remove(name);
				throw new Exception("only " + placed.Count + " of " + wanted + " blocks fit: some are in the same cell");
			}
			// Only a block the game builds gets its top part (rotor head, piston top, wheel).
			foreach (Sandbox.ModAPI.IMyMechanicalConnectionBlock block in ((IMyCubeGrid)named[name]).GetFatBlocks<Sandbox.ModAPI.IMyMechanicalConnectionBlock>())
				if (block.Top == null)
					block.OnBuildSuccess(finish.Owner, finish.Built >= 1);
		}

		/// <summary>A blueprint setk copied into the storage folder, else one of the game's or a mod's prefabs.</summary>
		void Spawn(string name, string source, Dictionary<string, string> options)
		{
			MyObjectBuilder_CubeGrid[] grids = null;
			string file = "bp-" + source + ".sbc";
			if (Exists(file))
			{
				var defs = MyAPIGateway.Utilities.SerializeFromXML<MyObjectBuilder_Definitions>(Read(file));
				if (defs != null && defs.ShipBlueprints != null && defs.ShipBlueprints.Length > 0)
					grids = defs.ShipBlueprints[0].CubeGrids;
			}
			else
			{
				MyPrefabDefinition prefab = MyDefinitionManager.Static.GetPrefabDefinition(source);
				if (prefab != null && prefab.CubeGrids != null)
				{
					grids = new MyObjectBuilder_CubeGrid[prefab.CubeGrids.Length];
					for (int i = 0; i < grids.Length; i++)
						grids[i] = (MyObjectBuilder_CubeGrid)prefab.CubeGrids[i].Clone();
				}
			}
			if (grids == null || grids.Length == 0)
			{
				var similar = new List<string>();
				similar.AddRange(MyDefinitionManager.Static.GetPrefabDefinitions().Keys);
				throw new Mistake("no blueprint or prefab '" + source + "'; prefabs close to it: " + Close(source, similar));
			}
			Add(name, new List<MyObjectBuilder_CubeGrid>(grids), options);
		}

		/// <summary>Adds grids to the world, moved as one so subgrids keep their places. The biggest takes the name.</summary>
		void Add(string name, List<MyObjectBuilder_CubeGrid> grids, Dictionary<string, string> options)
		{
			MyObjectBuilder_CubeGrid main = grids[0];
			foreach (MyObjectBuilder_CubeGrid g in grids)
				if (g.CubeBlocks.Count > main.CubeBlocks.Count)
					main = g;

			double radius = 5;
			foreach (MyObjectBuilder_CubeBlock b in main.CubeBlocks)
				radius = Math.Max(radius, ((Vector3I)b.Min).Length() * (main.GridSizeEnum == MyCubeSize.Large ? 2.5 : 0.5) + 5);
			MatrixD from = main.PositionAndOrientation.HasValue ? main.PositionAndOrientation.Value.GetMatrix() : MatrixD.Identity;
			MatrixD move = MatrixD.Invert(from) * Site(options.ContainsKey("at") ? options["at"] : "here", radius, true);
			var builders = new List<MyObjectBuilder_EntityBase>();
			foreach (MyObjectBuilder_CubeGrid g in grids)
			{
				MatrixD m = g.PositionAndOrientation.HasValue ? g.PositionAndOrientation.Value.GetMatrix() : MatrixD.Identity;
				g.PositionAndOrientation = new MyPositionAndOrientation(m * move);
				g.PersistentFlags |= MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows; // without it the game half adds a grid
				g.LinearVelocity = Vector3.Zero;
				g.AngularVelocity = Vector3.Zero;
				if (options.ContainsKey("station")) g.IsStatic = true;
				if (options.ContainsKey("ship")) g.IsStatic = false;
				builders.Add(g);
			}
			MyAPIGateway.Entities.RemapObjectBuilderCollection(builders);

			IMyEntity made = null;
			Discard(name);
			foreach (MyObjectBuilder_EntityBase builder in builders)
			{
				IMyEntity entity = MyAPIGateway.Entities.CreateFromObjectBuilderAndAdd(builder);
				if (entity != null && builder == (MyObjectBuilder_EntityBase)main)
					made = entity;
			}
			if (made == null)
				throw new Exception("the game refused the grid");
			named[name] = made;
			if (options.ContainsKey("pin"))
				pinned[made] = made.WorldMatrix;
		}

		static MyCubeBlockDefinition BlockDefinition(string name, MyCubeSize? size)
		{
			var similar = new List<string>();
			MyCubeBlockDefinition found = null;
			int slash = name.IndexOf('/');
			foreach (MyDefinitionBase def in MyDefinitionManager.Static.GetAllDefinitions())
			{
				var block = def as MyCubeBlockDefinition;
				if (block == null)
					continue;
				if (slash < 0 ? Same(block.Id.SubtypeName, name) : Same(Short(block.Id).Replace("(null)", ""), name))
				{
					if (found == null || (size.HasValue && block.CubeSize == size.Value))
						found = block;
				}
				else if (!size.HasValue || block.CubeSize == size.Value)
					similar.Add(string.IsNullOrEmpty(block.Id.SubtypeName) ? Short(block.Id).Replace("(null)", "") : block.Id.SubtypeName);
			}
			if (found == null)
				throw new Mistake("no block '" + name + "'; close to it: " + Close(name.Substring(slash + 1), similar));
			return found;
		}

		/// <summary>Turns a block so a mount face points down: its bottom one if it has one, else its back.</summary>
		static MyBlockOrientation Seated(MyCubeBlockDefinition def)
		{
			var upright = new MyBlockOrientation(Base6Directions.Direction.Forward, Base6Directions.Direction.Up);
			Base6Directions.Direction? face = null;
			if (def.MountPoints != null)
				foreach (MyCubeBlockDefinition.MountPoint point in def.MountPoints)
				{
					if (!point.Enabled)
						continue;
					Base6Directions.Direction d = Base6Directions.GetDirection(point.Normal);
					if (d == Base6Directions.Direction.Down)
						return upright;
					if (face == null || d == Base6Directions.Direction.Backward)
						face = d;
				}
			if (face == null)
				return upright;
			foreach (Base6Directions.Direction f in Base6Directions.EnumDirections)
				foreach (Base6Directions.Direction u in Base6Directions.EnumDirections)
				{
					if (Base6Directions.GetAxis(f) == Base6Directions.GetAxis(u))
						continue;
					var turned = new MyBlockOrientation(f, u);
					if (turned.TransformDirection(face.Value) == Base6Directions.Direction.Down)
						return turned;
				}
			return upright;
		}

		/// <summary>One block, so finished that it works as soon as it exists.</summary>
		static MyObjectBuilder_CubeBlock Place(MyCubeBlockDefinition def, Vector3I min, MyBlockOrientation orientation, Making finish)
		{
			// Read from text, as a saved world is: the game throws on adding some blocks that have no toolbar, and scripts
			// may not name all of their types. Blocks without toolbars ignore it.
			MyObjectBuilder_CubeBlock block = MyAPIGateway.Utilities.SerializeFromXML<MyObjectBuilder_CubeGrid>(
				"<MyObjectBuilder_CubeGrid xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"><CubeBlocks><MyObjectBuilder_CubeBlock xsi:type=\""
				+ def.Id.TypeId + "\"><Toolbar /></MyObjectBuilder_CubeBlock></CubeBlocks></MyObjectBuilder_CubeGrid>").CubeBlocks[0];
			block.SubtypeName = def.Id.SubtypeName;
			block.Min = min;
			block.BlockOrientation = new SerializableBlockOrientation(orientation.Forward, orientation.Up);
			block.Owner = finish.Owner;
			block.BuiltBy = finish.Owner;
			block.ShareMode = finish.Share;
			block.IntegrityPercent = finish.Built;
			block.BuildPercent = finish.Built;
			var battery = block as MyObjectBuilder_BatteryBlock;
			if (battery != null)
				battery.CurrentStoredPower = ((MyBatteryBlockDefinition)def).MaxStoredPower * finish.Charge;
			var jump = block as MyObjectBuilder_JumpDrive;
			if (jump != null)
				jump.StoredPower = ((MyJumpDriveDefinition)def).PowerNeededForJump * finish.Charge;
			var tank = block as MyObjectBuilder_GasTank;
			if (tank != null)
				tank.FilledRatio = finish.Fill;
			return block;
		}

		static MyBlockOrientation ParseOrientation(string text)
		{
			string[] parts = text.Split(',');
			if (parts.Length != 2)
				throw new Exception("orientation '" + text + "' must be Forward,Up, like Right,Up or R,U");
			Base6Directions.Direction forward = ParseDirection(parts[0]), up = ParseDirection(parts[1]);
			if (Base6Directions.GetAxis(forward) == Base6Directions.GetAxis(up))
				throw new Exception("forward (" + forward + ") and up (" + up + ") cannot share an axis");
			return new MyBlockOrientation(forward, up);
		}

		static Base6Directions.Direction ParseDirection(string text)
		{
			foreach (Base6Directions.Direction direction in Base6Directions.EnumDirections)
				if (text != "" && direction.ToString().StartsWith(text.Trim(), StringComparison.OrdinalIgnoreCase))
					return direction;
			throw new Exception("'" + text + "' is not a direction: Forward Backward Left Right Up Down, or their first letters");
		}

		// ---- owners --------------------------------------------------------------------------------

		/// <summary>player, client (client2, ...: a joined player), nobody, pirate, a faction's tag (its founder), a player's name or an identity id.</summary>
		static long ResolveIdentity(string text)
		{
			long id;
			if (Same(text, "player"))
				return Me("owner=nobody, a joined player's name or an identity id");
			int joined;
			if (text.StartsWith("client", StringComparison.OrdinalIgnoreCase) && int.TryParse(text.Length == 6 ? "1" : text.Substring(6), out joined) && joined > 0)
			{
				var players = new List<IMyPlayer>();
				MyAPIGateway.Players.GetPlayers(players, p => p.SteamUserId == MyAPIGateway.Multiplayer.ServerId + (ulong)joined);
				if (players.Count == 0)
					throw new Mistake(text + " has not joined: " + text + " <command>");
				return players[0].IdentityId;
			}
			if (Same(text, "nobody") || Same(text, "none"))
				return 0;
			if (Same(text, "pirate"))
				return Sandbox.Game.MyVisualScriptLogicProvider.GetPirateId();
			if (long.TryParse(text, out id))
				return id;
			IMyFaction faction = MyAPIGateway.Session.Factions.TryGetFactionByTag(text);
			if (faction != null)
				return faction.FounderId;
			var identities = new List<IMyIdentity>();
			MyAPIGateway.Players.GetAllIdentites(identities, i => Same(i.DisplayName, text));
			if (identities.Count > 0)
				return identities[0].IdentityId;
			throw new Mistake("no owner '" + text + "': player, client, nobody, pirate, a faction tag, a player's name or an identity id");
		}

		/// <summary>The local player's identity. A dedicated server has none: there it fails, rather than act as nobody (refused, so fails can test it).</summary>
		static long Me(string instead)
		{
			if (MyAPIGateway.Session.Player != null)
				return MyAPIGateway.Session.Player.IdentityId;
			if (MyAPIGateway.Utilities.IsDedicated)
				throw new Exception("a dedicated server has no player of its own: " + instead);
			return 0;
		}

		/// <summary>owner[,share]: who it belongs to and who may use it (All, Faction, None). Without a share, as it was.</summary>
		static bool WriteOwner(object item, string argument, string text)
		{
			string[] parts = text.Split(',', ':');
			long id = ResolveIdentity(parts[0].Trim());
			var grid = item as IMyCubeGrid;
			var block = item as IMySlimBlock;
			if (grid == null && block == null)
				return false;
			var cubes = new List<IMySlimBlock>();
			if (grid != null) grid.GetBlocks(cubes, b => b.FatBlock is MyCubeBlock); else cubes.Add(block);
			foreach (IMySlimBlock slim in cubes)
			{
				var cube = slim.FatBlock as MyCubeBlock;
				if (cube == null || cube.IDModule == null)
				{
					if (grid != null)
						continue;
					throw new Exception(NameOf(slim) + " cannot be owned");
				}
				cube.ChangeOwner(id, parts.Length > 1 ? Choice<MyOwnershipShareModeEnum>(parts[1].Trim()) : cube.IDModule.ShareMode);
			}
			return true;
		}

		// ---- places --------------------------------------------------------------------------------

		/// <summary>
		/// here      in front of the player      ground    on the surface in front of the player
		/// space     far from the planet, out of its air and gravity
		/// x,y,z     world position              rover     where rover is
		/// rover+r,u,b   metres right, up and back of it
		/// With clear, a free spot is searched for, so grids made one after another do not overlap.
		/// </summary>
		MatrixD Site(string at, double radius, bool clear)
		{
			IMyPlayer player = MyAPIGateway.Session.Player;
			MatrixD view = player != null && player.Character != null ? player.Character.WorldMatrix
				: MyAPIGateway.Session.Camera != null ? MyAPIGateway.Session.Camera.WorldMatrix : MatrixD.Identity;
			MyPlanet planet = MyGamePruningStructure.GetClosestPlanet(view.Translation);
			Vector3D up = planet != null ? Vector3D.Normalize(view.Translation - planet.PositionComp.GetPosition()) : view.Up;
			Vector3D ahead = Vector3D.Reject(view.Forward, up);
			ahead = ahead.LengthSquared() > 1e-4 ? Vector3D.Normalize(ahead) : Vector3D.CalculatePerpendicularVector(up);
			Vector3D spot, offset = Vector3D.Zero;
			int plus = at.IndexOf('+');
			if (plus > 0 && (Same(at.Substring(0, plus), "here") || Same(at.Substring(0, plus), "ground") || Same(at.Substring(0, plus), "space")))
			{
				offset = Vector3D.TransformNormal(Vector(at.Substring(plus + 1)), MatrixD.CreateWorld(Vector3D.Zero, ahead, up));
				at = at.Substring(0, plus);
			}

			if (Same(at, "here"))
				spot = view.Translation + ahead * (radius + 10) + up * (radius + 2);
			else if (Same(at, "ground"))
			{
				if (planet == null)
					throw new Exception("there is no planet here");
				spot = Above(planet, view.Translation + ahead * (radius + 10), up, radius);
			}
			else if (Same(at, "space"))
				spot = view.Translation + up * 200000;
			else
			{
				if (plus < 0 && at.IndexOf('/') < 0 && at.Split(',').Length == 3)
					return MatrixD.CreateWorld(Vector(at), ahead, up);
				string name = plus < 0 ? at : at.Substring(0, plus);
				MatrixD m;
				if (!marks.TryGetValue(name, out m))
				{
					Target target = Find(name);
					IMyEntity entity = target.Blocks != null && target.Blocks[0].FatBlock != null ? target.Blocks[0].FatBlock : target.Entity;
					if (entity == null)
						throw new Exception("'" + name + "' has no position");
					m = entity.WorldMatrix;
				}
				if (plus >= 0)
					offset = Vector(at.Substring(plus + 1));
				m.Translation = Vector3D.Transform(offset, m);
				return m;
			}
			spot += offset;
			if (clear)
				spot = Free(spot, radius, ahead, up, near => Same(at, "ground") ? Above(planet, near - offset, up, radius) + offset : near);
			return MatrixD.CreateWorld(spot, ahead, up);
		}

		static Vector3D Above(MyPlanet planet, Vector3D near, Vector3D up, double radius)
		{
			return planet.GetClosestSurfacePointGlobal(ref near) + up * Math.Max(3, radius);
		}

		/// <summary>The nearest place with nothing in the way, always the same one: the game's own search is random.</summary>
		static Vector3D Free(Vector3D spot, double radius, Vector3D ahead, Vector3D up, Func<Vector3D, Vector3D> settle)
		{
			Vector3D right = Vector3D.Cross(ahead, up);
			for (int i = 0; i <= 80; i++)
			{
				// Rings around it, eight places in each.
				double angle = i * Math.PI / 4, away = (i + 7) / 8 * (radius * 2 + 1);
				Vector3D place = settle(spot + (ahead * Math.Cos(angle) + right * Math.Sin(angle)) * away);
				var sphere = new BoundingSphereD(place, radius);
				if (MyAPIGateway.Entities.GetTopMostEntitiesInSphere(ref sphere).TrueForAll(e => e is MyPlanet || e.Physics == null))
					return place;
			}
			return spot;
		}

		static Vector3 Gravity(Vector3D position)
		{
			float interference;
			return MyAPIGateway.Physics.CalculateNaturalGravityAt(position, out interference);
		}

		static double Altitude(Vector3D position)
		{
			MyPlanet planet = MyGamePruningStructure.GetClosestPlanet(position);
			return planet == null ? 0 : Vector3D.Distance(position, planet.GetClosestSurfacePointGlobal(ref position));
		}

		/// <summary>Pinned things are put back every tick: thrust and collisions act on them, but do not move them.</summary>
		void HoldPinned()
		{
			if (pinned.Count == 0)
				return;
			List<IMyEntity> gone = null;
			foreach (KeyValuePair<IMyEntity, MatrixD> pair in pinned)
			{
				IMyEntity entity = pair.Key;
				if (entity.Closed || entity.Physics == null)
				{
					(gone ?? (gone = new List<IMyEntity>())).Add(entity);
					continue;
				}
				entity.SetWorldMatrix(pair.Value);
				entity.Physics.LinearVelocity = Vector3.Zero;
				entity.Physics.AngularVelocity = Vector3.Zero;
			}
			if (gone != null)
				foreach (IMyEntity entity in gone)
					pinned.Remove(entity);
		}
	}
}
