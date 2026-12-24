using System.Collections.Generic;
using Sandbox.Game;
using Sandbox.Game.Components;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage;
using VRage.Voxels;
using VRageMath;

namespace SETestKitBridge
{
	/// <summary>What clear puts back besides removing what was built, so that a scenario never depends on the one before.</summary>
	public partial class Bridge
	{
		// World settings as they were before the first change.
		static readonly Dictionary<string, string> settingsWere = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
		MatrixD startedAt;
		bool viewChanged;     // a scenario wrote thirdperson here: clear puts the camera back in first person

		// Places a script gave names to.
		readonly Dictionary<string, MatrixD> marks = new Dictionary<string, MatrixD>(System.StringComparer.OrdinalIgnoreCase);

		// What the world held when it became playable. A mod, a split or a drop can add things no command made.
		readonly HashSet<long> original = new HashSet<long>();
		readonly HashSet<uint> originalEffects = new HashSet<uint>();

		static bool Passing(IMyEntity entity)
		{
			return !entity.Closed && !entity.MarkedForClose
				&& (entity is IMyCubeGrid || entity is IMyFloatingObject || entity is IMyCharacter || entity is MyInventoryBagEntity
					|| entity is IMyMeteor || entity is MySafeZone);
		}

		// Ground that was dug, filled or blown up since the world loaded.
		readonly List<MyTuple<IMyVoxelBase, Vector3I, Vector3I>> dug = new List<MyTuple<IMyVoxelBase, Vector3I, Vector3I>>();
		bool restoring;

		void RememberOriginal()
		{
			var ground = new List<IMyVoxelBase>();
			MyAPIGateway.Session.VoxelMaps.GetInstances(ground);
			foreach (IMyVoxelBase voxels in ground)
				if (((MyVoxelBase)voxels).RootVoxel == voxels)
					((MyVoxelBase)voxels).RangeChanged += (changed, min, max, data) => { if (!restoring) dug.Add(MyTuple.Create((IMyVoxelBase)changed, min, max)); };
			var all = new HashSet<IMyEntity>();
			MyAPIGateway.Entities.GetEntities(all, Passing);
			foreach (IMyEntity entity in all)
				original.Add(entity.EntityId);
			foreach (MyParticleEffect fx in MyParticlesManager.Effects)
				originalEffects.Add(fx.Id);
		}

		void RemoveNew()
		{
			var all = new HashSet<IMyEntity>();
			MyAPIGateway.Entities.GetEntities(all, Passing);
			var players = new List<IMyPlayer>();
			MyAPIGateway.Players.GetPlayers(players);
			var bodies = new HashSet<IMyEntity>();
			foreach (IMyPlayer p in players)
				if (p.Character != null)
					bodies.Add(p.Character);
			IMyPlayer local = MyAPIGateway.Session.Player;
			if (local != null && local.Character != null)
				bodies.Add(local.Character);
			foreach (IMyEntity entity in all)
				if (!original.Contains(entity.EntityId) && !bodies.Contains(entity))
					entity.Close();
		}

		/// <summary>Deletes what a command made under this name, with what hangs on it: rotor heads, piston tops and wheels are grids of their own.</summary>
		void Discard(string name)
		{
			IMyEntity entity;
			if (!named.TryGetValue(name, out entity))
				return;
			named.Remove(name);
			pinned.Remove(entity);
			var joined = new List<IMyCubeGrid>();
			if (!entity.Closed && entity is IMyCubeGrid)
				MyAPIGateway.GridGroups.GetGroup((IMyCubeGrid)entity, GridLinkTypeEnum.Mechanical, joined);
			foreach (IMyCubeGrid grid in joined)
				grid.Close();
			if (!entity.Closed)
				entity.Close();
		}

		static void ChangeSetting(string name, string value)
		{
			string was = Field(Xml(MyAPIGateway.Session.SessionSettings), name);
			SetSetting(name, value);
			if (was != null && !settingsWere.ContainsKey(name))
				settingsWere[name] = was;
		}

		// Players' promote levels before the first change (setk sim only: the engine does what the game's Players screen does).
		readonly Dictionary<ulong, MyPromoteLevel> promotedWere = new Dictionary<ulong, MyPromoteLevel>();

		void ChangePromoteLevel(IMyPlayer player, MyPromoteLevel level)
		{
			if (level < MyPromoteLevel.None || level > MyPromoteLevel.Owner)     // Choice takes any number too
				throw new System.Exception("'" + level + "' is none of " + string.Join(", ", System.Enum.GetNames(typeof(MyPromoteLevel))));
			MyPromoteLevel was = MyAPIGateway.Session.GetUserPromoteLevel(player.SteamUserId);
			if (level == MyPromoteLevel.Owner)
				throw new System.Exception("the game makes a player Owner only as the world loads (the dedicated server's Administrators); Admin is the most a running game gives");
			if (was == MyPromoteLevel.Owner)
				throw new System.Exception(player.DisplayName + " is Owner, and the game keeps it: offline every player is, and so is the player hosting the game");
			SendPromote(player.SteamUserId, level);
			if (!promotedWere.ContainsKey(player.SteamUserId))
				promotedWere[player.SteamUserId] = was;
		}

		static void SendPromote(ulong steamId, MyPromoteLevel level)
		{
			var ask = new Dictionary<string, string>();
			ask["steam"] = steamId.ToString();
			ask["level"] = level.ToString();
			MyAPIGateway.Utilities.SendModMessage(5354446980, ask);
			if (!ask.ContainsKey("*"))
				throw new System.Exception("only setk sim promotes players; in the game the server's admin does, in the Players screen");
		}

		void RestorePromoteLevels()
		{
			foreach (KeyValuePair<ulong, MyPromoteLevel> player in promotedWere)
				SendPromote(player.Key, player.Value);
			promotedWere.Clear();
		}

		int lastFrame, pausedFor;

		/// <summary>
		/// Some menus pause the game, and nothing would answer until a person closed them. The respawn menu is one: it
		/// opens 5 seconds after a death, so the player is brought back in its place. Coming back sooner does not help:
		/// the game kills the new character when the 5 seconds are over.
		/// </summary>
		bool Paused()
		{
			int frame = MyAPIGateway.Session.GameplayFrameCounter;
			if (frame != lastFrame)
			{
				lastFrame = frame;
				pausedFor = 0;
				return false;
			}
			IMyPlayer player = MyAPIGateway.Session.Player;
			if (++pausedFor % 60 != 30)
				return true;
			if (ready && player != null && (player.Character == null || player.Character.IsDead))
				MyVisualScriptLogicProvider.SpawnPlayer(startedAt, Vector3D.Zero, player.IdentityId);
			else if (ready)
			{
				if (request == null)
					Poll();
				if (pending.Count > 0)
					current = pending.Dequeue();
				if (request != null)
				{
					Stop("the game is paused by a menu: key Escape closes it");
					Finish();
				}
			}
			return true;
		}

		void RestoreGround()
		{
			restoring = true;
			foreach (MyTuple<IMyVoxelBase, Vector3I, Vector3I> range in dug)
				if (!range.Item1.Closed && range.Item1.Storage != null)     // whole leaves of the octree, 16 voxels wide
					range.Item1.Storage.DeleteRange(MyStorageDataTypeFlags.ContentAndMaterial, range.Item2 / 16 * 16, range.Item3 / 16 * 16 + 15, true);
			dug.Clear();
			restoring = false;
		}

		void RestoreSettings()
		{
			foreach (KeyValuePair<string, string> setting in settingsWere)
				SetSetting(setting.Key, setting.Value);
			settingsWere.Clear();
		}

		/// <summary>Alive and well, where the player was when the world loaded, seen through their own eyes; also stops new particle effects once the closed grids are gone, and waits for them to finish tearing down.</summary>
		void RestorePlayer()
		{
			IMyPlayer player = MyAPIGateway.Session.Player;
			bool playerRestored = player == null;
			if (!playerRestored)
				ReleaseActiveControl();
			// A closed grid's blocks update once more in the next tick, before the game deletes it, and an exhaust reads its
			// effect then: stopped now, that effect would be back in the pool, emptied. Its blocks stop their own as it goes.
			int gridsGone = tick + 2;
			HashSet<uint> stopping = null;
			WaitFor(() => // a dead one comes back by themselves: see Paused
			{
				if (tick < gridsGone)
					return false;
				if (stopping == null)
					stopping = StopNewEffects();
				if (!playerRestored)
				{
					IMyCharacter character = player.Character;
					if (character == null || character.IsDead)
						return false;
					character.SetWorldMatrix(startedAt);
					if (character.Physics != null)
						character.Physics.ClearSpeed();
					MyVisualScriptLogicProvider.SetPlayersHealth(player.IdentityId, 100);
					MyVisualScriptLogicProvider.SetPlayersEnergyLevel(player.IdentityId, 1);
					MyVisualScriptLogicProvider.SetPlayersOxygenLevel(player.IdentityId, 1);
					MyVisualScriptLogicProvider.SetPlayersHydrogenLevel(player.IdentityId, 1);
					// Nobody can eat while the last meal still works. (Health keeps its own effect: the game's auto-healing.)
					var stats = character.Components.Get<MyCharacterStatComponent>();
					if (stats != null)
						foreach (MyEntityStat stat in stats.Stats)
							if (stat != stats.Health)
								stat.ClearEffects();
					View("player", "", 0);
					if (viewChanged)
					{
						ChooseView(false);
						viewChanged = false;
					}
					playerRestored = true;
				}
				return !AnyEffectActive(stopping);
			}, 10, playerRestored ? "stopping particle effects" : "bringing the player back");
		}
	}
}
