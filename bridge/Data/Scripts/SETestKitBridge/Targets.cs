using System;
using System.Collections.Generic;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;
using VRage.ModAPI;

namespace SETestKitBridge
{
	/// <summary>
	/// What a command acts on:
	///   player             the local player's character
	///   rover              a grid: the name it was built with, its display name, or part of it
	///   rover/Battery      blocks on it: by subtype, else any part of name, subtype or type
	///   "rover/=Main Cell" by exact name
	///   rover/Battery[1]   the second match
	///   rover/@1,0,2       the block in that cell
	///   */Battery          on every grid
	///   #123               an entity id
	///   world              the session: its settings, and var:name
	///   def:Type/Subtype   a definition
	/// </summary>
	public partial class Bridge
	{
		class Target
		{
			public string Text;
			public IMyEntity Entity;
			public List<IMySlimBlock> Blocks;
			public object Other; // the session, or a definition
			public string Missing;

			public int Count { get { return Blocks != null ? Blocks.Count : Entity != null || Other != null ? 1 : 0; } }
			public IMyCubeGrid Grid { get { return Entity as IMyCubeGrid; } }
		}

		readonly Dictionary<string, IMyEntity> named = new Dictionary<string, IMyEntity>(StringComparer.OrdinalIgnoreCase);

		/// <summary>Finds a target; one that matches nothing is an error that lists what there is.</summary>
		Target Find(string text)
		{
			Target target = Look(text);
			if (target.Count == 0)
				throw new Absent(target.Missing);
			return target;
		}

		/// <summary>Finds a target that may not exist (Count 0, Missing says why).</summary>
		Target Look(string text)
		{
			var target = new Target { Text = text };
			if (Same(text, "world") || text.StartsWith("def:"))
			{
				target.Other = text.StartsWith("def:") ? (object)Definition(text.Substring(4)) : MyAPIGateway.Session;
				return target;
			}
			int slash = text.IndexOf('/');
			string owner = slash < 0 ? text : text.Substring(0, slash);

			if (owner == "*" && slash > 0)
			{
				target.Blocks = new List<IMySlimBlock>();
				foreach (IMyCubeGrid grid in Grids())
					target.Blocks.AddRange(Match(grid, text.Substring(slash + 1)));
				target.Missing = "no block on any grid matches '" + text.Substring(slash + 1) + "'";
				return target;
			}

			target.Entity = FindEntity(owner, out target.Missing);
			if (slash < 0 || target.Entity == null)
				return target;
			if (target.Grid == null)
				throw new Exception("'" + owner + "' is not a grid");
			target.Blocks = Match(target.Grid, text.Substring(slash + 1));
			if (target.Blocks.Count == 0)
				target.Missing = "no block on " + owner + " matches '" + text.Substring(slash + 1) + "'; it has " + Some(Census(target.Grid));
			return target;
		}

		IMyEntity FindEntity(string name, out string missing)
		{
			missing = null;
			if (Same(name, "player"))
			{
				IMyPlayer player = MyAPIGateway.Session.Player;
				if (player == null || player.Character == null)
					missing = MyAPIGateway.Utilities.IsDedicated ? "a dedicated server has no player of its own: client expect ..." : "the player has no character";
				return player == null ? null : player.Character;
			}
			int joined;
			if (name.StartsWith("client") && int.TryParse(name == "client" ? "1" : name.Substring(6), out joined) && joined > 0)
			{
				var players = new List<IMyPlayer>();
				MyAPIGateway.Players.GetPlayers(players, p => p.SteamUserId == MyAPIGateway.Multiplayer.ServerId + (ulong)joined);
				if (players.Count == 0 || players[0].Character == null)
					missing = name + " has not joined: " + name + " <command>";
				return players.Count == 0 ? null : players[0].Character;
			}
			IMyEntity entity;
			if (name.StartsWith("#"))
			{
				long id;
				if (long.TryParse(name.Substring(1), out id) && MyAPIGateway.Entities.TryGetEntityById(id, out entity))
					return entity;
				missing = "no entity " + name;
				return null;
			}
			if (named.TryGetValue(name, out entity))
			{
				if (!entity.Closed)
					return entity;
				named.Remove(name);
			}

			List<IMyCubeGrid> grids = Grids(), found = grids.FindAll(g => Same(g.DisplayName, name));
			if (found.Count == 0)
				found = grids.FindAll(g => Has(g.DisplayName, name));
			if (found.Count == 1)
				return found[0];
			missing = found.Count == 0
				? "no grid '" + name + "'; there are " + Some(grids.ConvertAll(g => g.DisplayName))
				: found.Count + " grids match '" + name + "': " + Some(found.ConvertAll(g => g.DisplayName + " #" + g.EntityId));
			if (found.Count > 1)
				throw new Exception(missing);
			return null;
		}

		static List<IMyCubeGrid> Grids()
		{
			var entities = new HashSet<IMyEntity>();
			MyAPIGateway.Entities.GetEntities(entities, e => e is IMyCubeGrid && !e.Closed && !e.MarkedForClose);
			var grids = new List<IMyCubeGrid>();
			foreach (IMyEntity e in entities)
				grids.Add((IMyCubeGrid)e);
			return grids;
		}

		static List<IMySlimBlock> Match(IMyCubeGrid grid, string filter)
		{
			var all = new List<IMySlimBlock>();
			grid.GetBlocks(all);
			if (filter.Length == 0 || filter == "*")
				return all;

			if (filter[0] == '@')
			{
				VRageMath.Vector3D cell = Vector(filter.Substring(1));
				IMySlimBlock block = grid.GetCubeBlock(VRageMath.Vector3I.Round(cell));
				return block == null ? new List<IMySlimBlock>() : new List<IMySlimBlock> { block };
			}

			int index = -1, open = filter.LastIndexOf('[');
			bool indexed = open > 0 && filter.EndsWith("]") && int.TryParse(filter.Substring(open + 1, filter.Length - open - 2), out index);
			if (indexed)
				filter = filter.Substring(0, open);

			// The game numbers names ("Battery", "Battery 2"), so a plain word means all of them.
			bool exact = filter.Length > 0 && filter[0] == '=';
			List<IMySlimBlock> found = exact ? all.FindAll(b => Same(NameOf(b), filter.Substring(1)))
				: all.FindAll(b => Same(b.BlockDefinition.Id.SubtypeName, filter));
			if (found.Count == 0 && !exact)
				found = all.FindAll(b => Has(NameOf(b), filter) || Has(b.BlockDefinition.Id.SubtypeName, filter) || Has(TypeOf(b), filter));
			if (!indexed)
				return found;
			return index >= 0 && index < found.Count ? new List<IMySlimBlock> { found[index] } : new List<IMySlimBlock>();
		}

		static string TypeOf(IMySlimBlock block) { return block.BlockDefinition.Id.TypeId.ToString().Replace("MyObjectBuilder_", ""); }

		static string NameOf(IMySlimBlock block)
		{
			var terminal = block.FatBlock as IMyTerminalBlock;
			return terminal != null && !string.IsNullOrEmpty(terminal.CustomName) ? terminal.CustomName
				: string.IsNullOrEmpty(block.BlockDefinition.Id.SubtypeName) ? TypeOf(block) : block.BlockDefinition.Id.SubtypeName;
		}

		/// <summary>The grid's block names with how many there are of each, functional blocks first.</summary>
		static List<string> Census(IMyCubeGrid grid)
		{
			var all = new List<IMySlimBlock>();
			grid.GetBlocks(all);
			all.Sort((a, b) => (a.FatBlock == null).CompareTo(b.FatBlock == null));
			return Counted(all.ConvertAll(b => NameOf(b)));
		}

		static List<string> Counted(List<string> names)
		{
			var order = new List<string>();
			var counts = new Dictionary<string, int>();
			foreach (string name in names)
			{
				int n;
				if (!counts.TryGetValue(name, out n))
					order.Add(name);
				counts[name] = n + 1;
			}
			return order.ConvertAll(n => counts[n] > 1 ? n + " x" + counts[n] : n);
		}
	}
}
