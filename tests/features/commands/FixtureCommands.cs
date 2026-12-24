using System;
using System.Collections.Generic;
using System.Text;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Interfaces.Terminal;
using SETestKitFeatures;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.GUI.TextPanel;
using VRage.Game.ModAPI;
using VRage.Utils;
using VRageMath;

namespace SETestKit
{
	[MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
	public class FixtureCommands : ModCommands
	{
		int ticks;
		string memory = "none", asked = "none", briefingResult = "none";
		const ushort Asking = 4210;
		DateTime started;
		volatile int worked;
		MyParticleEffect activeParticle;

		public override void LoadData()
		{
			base.LoadData();
			MyAPIGateway.Utilities.MessageEntered += Heard;
			if (MyAPIGateway.Multiplayer.IsServer)
				MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(Asking, Asked);
			if (MyAPIGateway.Utilities.FileExistsInWorldStorage("memory.txt", typeof(FixtureCommands)))
				using (var file = MyAPIGateway.Utilities.ReadFileInWorldStorage("memory.txt", typeof(FixtureCommands)))
					memory = file.ReadToEnd();
		}

		protected override void UnloadData()
		{
			if (activeParticle != null) { activeParticle.Stop(); activeParticle = null; }
			MyAPIGateway.Utilities.MessageEntered -= Heard;
			if (MyAPIGateway.Multiplayer.IsServer)
				MyAPIGateway.Multiplayer.UnregisterSecureMessageHandler(Asking, Asked);
			base.UnloadData();
		}

		/// <summary>A chat command, which a mod keeps from the other players.</summary>
		void Heard(string text, ref bool sendToOthers)
		{
			if (!text.StartsWith("/fixture")) return;
			sendToOthers = false;
			MyAPIGateway.Utilities.ShowMessage("Fixture", "understood " + text.Substring(8).Trim());
			MyAPIGateway.Multiplayer.SendMessageToServer(Asking, Encoding.UTF8.GetBytes(text.Substring(8).Trim()));
		}

		/// <summary>At the server, as mods check admin-only chat commands: by who sent the message, never by what it says.</summary>
		void Asked(ushort id, byte[] data, ulong sender, bool fromServer)
		{
			asked = (MyAPIGateway.Session.IsUserAdmin(sender) ? "admitted " : "refused ") + Encoding.UTF8.GetString(data);
		}

		public override void UpdateAfterSimulation() { ticks++; }

		static string Held()
		{
			var input = MyAPIGateway.Input;
			var down = new List<string>();
			if (input.IsLeftMousePressed()) down.Add("mouse1");
			if (input.IsMiddleMousePressed()) down.Add("mouse2");
			if (input.IsRightMousePressed()) down.Add("mouse3");
			if (input.IsAnyShiftKeyPressed()) down.Add("shift");
			return down.Count == 0 ? "none" : string.Join("+", down);
		}

		protected override void Register()
		{
			Adds<IMySession>("ticks", "how often the fixture's own test code has run", world => ticks);
			Adds<IMySession>("presses", "how often a fixture's button was pressed", world => Fixture.Presses, (world, text) => Fixture.Presses = int.Parse(text));
			Adds<IMySession>("fixture.load", "synthetic per-tick workload scale in Fixture (0 = off)", world => Fixture.Workload, (world, text) => Fixture.Workload = int.Parse(text));
			Adds<IMySession>("held", "the mouse buttons and shift the game reads as down, or none", world => Held());
			Adds<IMyTerminalBlock>("shout", "a block's name in capitals", block => block.CustomName.ToUpper());
			Adds<MyCubeBlock>("ownerrelation", "the game's relation from the local player to the block owner",
				block => block.GetPlayerRelationToOwner().ToString());
			On("enlist", "enlist <player name> <faction tag>", "assigns a test player to a faction on the server", words =>
			{
				var players = new List<IMyPlayer>();
				MyAPIGateway.Players.GetPlayers(players, player => player.DisplayName == words[0]);
				IMyFactionCollection factions = MyAPIGateway.Session.Factions;
				IMyFaction faction = factions.TryGetFactionByTag(words[1]);
				if (players.Count != 1 || faction == null)
					throw new Exception("could not enlist " + words[0] + " in " + words[1]);
				factions.SendJoinRequest(faction.FactionId, players[0].IdentityId);
				factions.AcceptJoin(faction.FactionId, players[0].IdentityId);
				return null;
			});
			Adds<IMyCubeGrid>("lost", "moves the grid as far away as numbers go, as some mods hide things", grid => null, (grid, text) =>
			{
				MatrixD matrix = grid.WorldMatrix;
				matrix.Translation = Vector3D.MaxValue;
				grid.WorldMatrix = matrix;
			});
			On("remember", "remember <text>", "the mod writes a file in the world", words =>
			{
				using (var file = MyAPIGateway.Utilities.WriteFileInWorldStorage("memory.txt", typeof(FixtureCommands)))
					file.Write(string.Join(" ", words));
				return null;
			});
			Adds<IMySession>("asked", "the last /fixture chat command the server got: admitted if an admin sent it, else refused", world => asked, (world, text) => asked = text);
			Adds<IMySession>("memory", "what the mod read from its file when the world loaded", world => memory);
			On("shipped", "shipped <file>", "the first line of a file in the mod's own folder", words =>
			{
				if (!MyAPIGateway.Utilities.FileExistsInModLocation(words[0], ModContext.ModItem)) throw new Exception("no such file");
				using (var file = MyAPIGateway.Utilities.ReadFileInModLocation(words[0], ModContext.ModItem))
					return file.ReadLine();
			});
			On("complain", "complain <text>", "the mod logs an exception it caught", words =>
			{
				try { throw new InvalidOperationException(string.Join(" ", words)); }
				catch (Exception e) { MyLog.Default.WriteLineAndConsole(e.ToString()); }
				return null;
			});
			On("notify", "notify <text>", "a notification, as a mod shows it", words => { MyAPIGateway.Utilities.ShowNotification(string.Join(" ", words), 2000); return null; });
			Adds<IMySession>("briefing", "the last mission screen result (OK, CANCEL or none)", world => briefingResult, (world, text) => briefingResult = text);
			On("briefing", "briefing <text>", "a window with a text", words =>
			{
				briefingResult = "open";
				MyAPIGateway.Utilities.ShowMissionScreen("Briefing", "", "", string.Join(" ", words), r => briefingResult = r.ToString(), "Ok");
				return null;
			});
			On("copy", "copy <text>", "copies text to the clipboard", words => { MyClipboardHelper.SetClipboard(string.Join(" ", words)); return null; });
			Adds<IMyTerminalBlock>("plays", "a sound from the block, as a mod plays it", block => null, (block, sound) => new MyEntity3DSoundEmitter((MyEntity)block).PlaySound(new MySoundPair(sound)));
			Adds<IMyTerminalBlock>("lit", "makes the block's Emissive part green", block => null, (block, part) => block.SetEmissiveParts(part, Color.Lime, 1));
			Adds<IMyTextPanel>("sketch", "a bar and a text on the LCD, as a script draws them", panel => null, (panel, text) =>
			{
				panel.ContentType = ContentType.SCRIPT;
				panel.Script = "";
				using (var frame = panel.DrawFrame())
				{
					frame.Add(new MySprite(SpriteType.TEXTURE, "SquareSimple", size: new Vector2(200, 20), color: Color.Red));
					frame.Add(MySprite.CreateText(text, "Debug", Color.White));
				}
			});
			Adds<IMySession>("stopwatch", "seconds since it was set, by DateTime.UtcNow", world => (DateTime.UtcNow - started).TotalSeconds, (world, text) => started = DateTime.UtcNow);
			Adds<IMySession>("worked", "how often the work was done", world => worked);
			Adds<IMyTerminalBlock>("sight", "what a ray from the block's center 50 m up hits, as a turret checks its line of sight", block =>
			{
				Vector3D from = block.WorldMatrix.Translation;
				IHitInfo hit;
				return MyAPIGateway.Physics.CastRay(from, from + block.WorldMatrix.Up * 50, out hit) ? hit.HitEntity.DisplayName : "clear";
			});
			Adds<IMySession>("hour", "the hour, formatted as mods write their log lines", world => $"{DateTime.Now:HH}h, {DateTime.UtcNow.Hour:00}h UTC");
			On("work", "work", "0.2 s of background work", words =>
			{
				DateTime from = DateTime.UtcNow;
				MyAPIGateway.Parallel.StartBackground(() =>
				{
					while ((DateTime.UtcNow - from).TotalSeconds < 0.2) { }
					worked++;
				});
				return null;
			});
			On("late", "late <id>", "registers a button for every battery, as a mod does once its first block is there", words =>
			{
				var late = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlButton, IMyBatteryBlock>(words[0]);
				late.Title = MyStringId.GetOrCompute(words[0]);
				late.Action = b => { };
				MyAPIGateway.TerminalControls.AddControl<IMyBatteryBlock>(late);
				return null;
			});
			On("shout", "shout <word>", "prints it in capitals", words => words[0].ToUpper());
			Adds<IMySession>("particle", "the name of the effect the fixture holds, or none", world => activeParticle == null ? "none" : activeParticle.GetName());
			On("particle", "particle <name|stop>", "starts a particle effect at the camera or stops it", words =>
			{
				if (activeParticle != null) { activeParticle.Stop(); activeParticle = null; }
				if (words[0] == "stop") return null;
				MatrixD m = MyAPIGateway.Session.Camera.WorldMatrix;
				Vector3D pos = m.Translation + m.Forward * 5;
				m.Translation = pos;
				if (!MyParticlesManager.TryCreateParticleEffect(words[0], ref m, ref pos, uint.MaxValue, out activeParticle))
					throw new Exception("could not create particle " + words[0]);
				return null;
			});
		}
	}
}
