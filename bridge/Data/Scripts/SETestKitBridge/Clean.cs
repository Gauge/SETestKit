using System.Collections.Generic;
using Sandbox.Game;
using Sandbox.Game.Components;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRageMath;

namespace SETestKitBridge
{
	/// <summary>What clear puts back besides removing what was built, so that a scenario never depends on the one before.</summary>
	public partial class Bridge
	{
		// World settings as they were before the first change.
		static readonly Dictionary<string, string> settingsWere = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
		MatrixD startedAt;

		// What the world held when it became playable. A mod, a split or a drop can add things no command made.
		readonly HashSet<long> original = new HashSet<long>();

		static bool Passing(IMyEntity entity)
		{
			return !entity.Closed && !entity.MarkedForClose
				&& (entity is IMyCubeGrid || entity is IMyFloatingObject || entity is IMyCharacter || entity is MyInventoryBagEntity);
		}

		void RememberOriginal()
		{
			var all = new HashSet<IMyEntity>();
			MyAPIGateway.Entities.GetEntities(all, Passing);
			foreach (IMyEntity entity in all)
				original.Add(entity.EntityId);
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

		void RestoreSettings()
		{
			foreach (KeyValuePair<string, string> setting in settingsWere)
				SetSetting(setting.Key, setting.Value);
			settingsWere.Clear();
		}

		/// <summary>Alive and well, where the player was when the world loaded, seen through their own eyes.</summary>
		void RestorePlayer()
		{
			IMyPlayer player = MyAPIGateway.Session.Player;
			if (player == null)
				return;
			WaitFor(() => // a dead one comes back by themselves: see Paused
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
				return true;
			}, 10, "bringing the player back");
		}
	}
}
