using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Interfaces;
using Sandbox.ModAPI.Interfaces.Terminal;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Definitions;
using VRage.Game.Entity;
using VRage.Game.GUI.TextPanel;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;

namespace SETestKitBridge
{
	/// <summary>Modding surfaces: definitions, localisation, chat, messages, events, PBs, LCDs, terminal controls, storage, subparts.</summary>
	public partial class Bridge
	{
		bool watching, damageHooked, terminalHooked, lastChatSent = true;
		bool costMeasured, costActive;
		double costUs, costInsn, costBytes;
		string costTop = "none";
		readonly List<string> watched = new List<string>();
		readonly HashSet<uint> playedEffects = new HashSet<uint>();
		ScreenManagerEvent watchScreenAdded, watchScreenRemoved;
		readonly Dictionary<long, Action<object>> modWatchers = new Dictionary<long, Action<object>>();
		readonly Dictionary<ushort, Action<ushort, byte[], ulong, bool>> netWatchers = new Dictionary<ushort, Action<ushort, byte[], ulong, bool>>();

		partial void AddModding()
		{
			MyAPIGateway.Entities.OnCloseAll += UnhookModding;

			// ---- definitions, localisation, DLC, mods ------------------------------------------------

			Adds("def.errors", "definition errors and criticals recorded while loading the world, or none",
				(item, arg) => item is IMySession ? DefinitionErrors(TErrorSeverity.Error) : null);

			Adds("def.warnings", "all definition notices, warnings and errors recorded while loading, or none",
				(item, arg) => item is IMySession ? DefinitionErrors(TErrorSeverity.Notice) : null);

			Adds("loc:", "localised text for a key, or missing if the key does not exist",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					MyStringId id = MyStringId.GetOrCompute(arg);
					return MyTexts.Exists(id) ? MyTexts.GetString(id) : "missing";
				});

			Adds("dlc:", "whether the local player owns a named DLC",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					IMyDLC info;
					if (!MyAPIGateway.DLC.TryGetDLC(arg, out info))
					{
						var names = new List<string>();
						foreach (IMyDLC d in MyAPIGateway.DLC.GetDLCs()) names.Add(d.Name);
						throw new Mistake("no DLC '" + arg + "'; close to it: " + Close(arg, names));
					}
					ulong me = MyAPIGateway.Multiplayer != null ? MyAPIGateway.Multiplayer.MyId : 0UL;
					return (object)MyAPIGateway.DLC.HasDLC(info.Name, me);
				});

			Adds("dlcs", "names of all DLCs known to the game",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					var names = new List<string>();
					foreach (IMyDLC d in MyAPIGateway.DLC.GetDLCs()) names.Add(d.Name);
					return Some(names, 40);
				});

			Adds("mods.detail", "loaded mods in load order with published IDs and dependency markers",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					var list = new List<string>();
					foreach (MyObjectBuilder_Checkpoint.ModItem m in MyAPIGateway.Session.Mods)
						list.Add(m.Name + "(" + m.PublishedFileId + (m.IsDependency ? ",dep" : "") + ")");
					return Some(list, 40);
				});

			// ---- storage, ownership, models, subparts, color, gamelogic ------------------------------

			Adds("storage.unclaimed", "ModStorage GUIDs on this entity that are not claimed in EntityComponents.sbc and will be lost on save",
				(item, arg) =>
				{
					IMyEntity entity = EntityOf(item);
					if (entity == null) return null;
					if (entity.Storage == null) return "none";
					HashSet<Guid> claimed = ClaimedStorageGuids();
					var bad = new List<string>();
					foreach (KeyValuePair<Guid, string> kv in entity.Storage)
						if (!claimed.Contains(kv.Key))
							bad.Add(kv.Key.ToString());
					return Some(bad, 20);
				});

			Adds("storage.guids", "ModStorage GUIDs claimed across loaded mods (dup: marks duplicates)",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					var seen = new HashSet<Guid>();
					var list = new List<string>();
					foreach (MyModStorageComponentDefinition def in MyDefinitionManager.Static.GetEntityComponentDefinitions<MyModStorageComponentDefinition>())
						if (def.RegisteredStorageGuids != null)
							foreach (Guid g in def.RegisteredStorageGuids)
								list.Add((seen.Add(g) ? "" : "dup:") + g);
					return Some(list, 40);
				});

			Adds("global:", "text of a file in GlobalStorage (set empty to delete)",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					if (!MyAPIGateway.Utilities.FileExistsInGlobalStorage(arg)) return "none";
					using (TextReader r = MyAPIGateway.Utilities.ReadFileInGlobalStorage(arg))
						return r.ReadToEnd();
				},
				(item, arg, val) =>
				{
					if (!(item is IMySession)) return false;
					if (val.Length == 0)
					{
						if (MyAPIGateway.Utilities.FileExistsInGlobalStorage(arg))
							MyAPIGateway.Utilities.DeleteFileInGlobalStorage(arg);
					}
					else
						using (TextWriter w = MyAPIGateway.Utilities.WriteFileInGlobalStorage(arg))
							w.Write(val);
					return true;
				});

			Adds("model", "asset path of a block or entity model",
				(item, arg) =>
				{
					IMyEntity entity = EntityOf(item);
					if (entity == null)
					{
						var slim = item as IMySlimBlock;
						Matrix turn;
						return slim == null ? null : slim.CalculateCurrentModel(out turn) ?? "none";
					}
					return entity.Model != null ? entity.Model.AssetName : "none";
				});

			Adds("subparts", "subpart names on a block or entity, or none",
				(item, arg) =>
				{
					var me = EntityOf(item) as MyEntity;
					if (me == null) return item is IMySlimBlock ? "none" : null;
					if (me.Subparts == null || me.Subparts.Count == 0) return "none";
					return Some(new List<string>(me.Subparts.Keys), 40);
				});

			Adds("subpart:", "local position of a named subpart (x,y,z)",
				(item, arg) =>
				{
					IMyEntity entity = EntityOf(item);
					if (entity == null) return null;
					MyEntitySubpart sub;
					if (!entity.TryGetSubpart(arg, out sub))
					{
						var me = entity as MyEntity;
						var names = me != null && me.Subparts != null ? new List<string>(me.Subparts.Keys) : new List<string>();
						throw new Mistake("no subpart '" + arg + "' on " + Label(item) + "; it has " + Some(names, 20));
					}
					return Text(sub.PositionComp.LocalMatrixRef.Translation);
				});

			Adds("subpart.turn:", "how far a named subpart is turned, in degrees (x,y,z)", (item, arg) =>
			{
				IMyEntity entity = EntityOf(item);
				MyEntitySubpart sub;
				if (entity == null || !entity.TryGetSubpart(arg, out sub))
					return null;
				Vector3 angles;
				Matrix turned = sub.PositionComp.LocalMatrixRef;
				Matrix.GetEulerAnglesXYZ(ref turned, out angles);
				return Text(new Vector3D(Math.Round(MathHelper.ToDegrees(angles.X)), Math.Round(MathHelper.ToDegrees(angles.Y)), Math.Round(MathHelper.ToDegrees(angles.Z))));
			});

			Adds("color", "block paint or entity ColorMaskHSV (h,s,v)",
				(item, arg) =>
				{
					var slim = item as IMySlimBlock;
					if (slim != null) return Text(slim.ColorMaskHSV);
					var entity = item as IMyEntity;
					return entity != null && entity.Render != null ? Text(entity.Render.ColorMaskHsv) : null;
				},
				(item, arg, val) =>
				{
					Vector3 hsv = (Vector3)Vector(val);
					var slim = item as IMySlimBlock;
					if (slim != null)
					{
						slim.CubeGrid.ColorBlocks(slim.Min, slim.Max, hsv);
						return true;
					}
					var grid = item as IMyCubeGrid;
					if (grid != null)
					{
						grid.ColorBlocks(grid.Min, grid.Max, hsv);
						return true;
					}
					var entity = item as IMyEntity;
					if (entity != null && entity.Render != null)
					{
						entity.Render.ColorMaskHsv = hsv;
						return true;
					}
					return false;
				});

			Adds("gamelogic", "attached GameLogic component type and NeedsUpdate flags, or none",
				(item, arg) =>
				{
					IMyEntity entity = EntityOf(item);
					if (entity == null) return item is IMySlimBlock ? "none" : null;
					if (entity.GameLogic == null) return "none";
					var gl = entity.GameLogic as MyGameLogicComponent;
					return gl == null ? entity.GameLogic.GetType().Name : gl.GetType().Name + " update=" + gl.NeedsUpdate;
				});

			// ---- comboboxes, dynamic terminal controls, GUI & HUD ------------------------------------

			Adds("combo:", "options (key=text) of a terminal combobox control",
				(item, arg) =>
				{
					IMyTerminalBlock block = TerminalBlockOf(item);
					if (block == null) return null;
					List<IMyTerminalControl> all = Terminal.All(block);
					IMyTerminalControl found = all.Find(c => Same(c.Id, arg));
					var combo = found as IMyTerminalControlCombobox;
					if (combo == null)
					{
						var combos = new List<string>();
						foreach (IMyTerminalControl c in all)
							if (c is IMyTerminalControlCombobox) combos.Add(c.Id);
						throw Terminal.Unknown(block, "no combobox '" + arg + "' on " + Label(item) + "; it has " + Some(combos, 20));
					}
					return Some(Terminal.ComboboxOptions(combo), 40);
				});

			Adds("controls", "terminal control IDs on a block",
				(item, arg) =>
				{
					IMyTerminalBlock block = TerminalBlockOf(item);
					if (block == null) return null;
					if (PlayerAlive() && !Terminal.Known(block))
						throw new Terminal.NeverOpened(block, "");
					return Some(Terminal.All(block).ConvertAll(c => c.Id), 60);
				});

			Adds("actions.all", "all terminal action IDs on a block, including those a button panel cannot use",
				(item, arg) =>
				{
					IMyTerminalBlock block = TerminalBlockOf(item);
					if (block == null) return null;
					if (PlayerAlive() && !Terminal.Known(block))
						throw new Terminal.NeverOpened(block, "");
					return Some(Terminal.ActionsOf(block).ConvertAll(a => a.Id), 60);
				});

			Adds("ui.screen", "name of the active GUI gameplay screen, or none",
				(item, arg) => item is IMySession ? (string.IsNullOrEmpty(MyAPIGateway.Gui.ActiveGamePlayScreen) ? "none" : MyAPIGateway.Gui.ActiveGamePlayScreen) : null);

			Adds("ui.page", "active terminal page enum",
				(item, arg) => item is IMySession ? MyAPIGateway.Gui.GetCurrentScreen.ToString() : null);

			Adds("hud.objective", "HUD objective line title and current objective, or hidden",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					IMyHudObjectiveLine obj = MyAPIGateway.Utilities.GetObjectiveLine();
					return obj != null && obj.Visible ? obj.Title + ": " + obj.CurrentObjective : "hidden";
				});

			// ---- programmable blocks -----------------------------------------------------------------

			Adds("pb.code", "programmable block script source (setting recompiles)",
				(item, arg) => { IMyProgrammableBlock pb = PbOf(item); return pb == null ? null : pb.ProgramData ?? ""; },
				(item, arg, val) =>
				{
					IMyProgrammableBlock pb = PbOf(item);
					if (pb == null) return false;
					pb.ProgramData = val;
					pb.Recompile();
					return true;
				});

			Adds("pb.errors", "whether a programmable block has compile errors",
				(item, arg) => { IMyProgrammableBlock pb = PbOf(item); return pb == null ? null : (object)pb.HasCompileErrors; });

			Adds("pb.storage", "programmable block Storage string",
				(item, arg) => { IMyProgrammableBlock pb = PbOf(item); return pb == null ? null : pb.StorageData ?? ""; },
				(item, arg, val) =>
				{
					IMyProgrammableBlock pb = PbOf(item);
					if (pb == null) return false;
					pb.StorageData = val;
					return true;
				});

			// ---- LCD screens & TextSurfaceScripts ----------------------------------------------------

			Adds("screen.count", "number of LCD surfaces on a block",
				(item, arg) =>
				{
					var p = EntityOf(item) as IMyTextSurfaceProvider;
					return p == null ? null : (object)(double)p.SurfaceCount;
				});

			Adds("screen.text", "text on an LCD surface (optionally :index)",
				SurfaceRead(s => s.GetText()),
				SurfaceWrite((s, val) => { if (s.ContentType == ContentType.NONE) s.ContentType = ContentType.TEXT_AND_IMAGE; s.WriteText(val, false); }));
			AddIndexed("screen.text");

			Adds("screen.content", "ContentType of an LCD surface (NONE, TEXT_AND_IMAGE, SCRIPT, optionally :index)",
				SurfaceRead(s => s.ContentType.ToString()),
				SurfaceWrite((s, val) => { s.ContentType = Choice<ContentType>(val); }));
			AddIndexed("screen.content");

			Adds("screen.script", "running TextSurfaceScript ID on an LCD surface (setting switches to SCRIPT, optionally :index)",
				SurfaceRead(s => string.IsNullOrEmpty(s.Script) ? "none" : s.Script),
				SurfaceWrite((s, val) =>
				{
					if (Same(val, "none") || val.Length == 0) { s.Script = ""; return; }
					var scripts = new List<string>();
					s.GetScripts(scripts);
					string exact = scripts.Find(x => Same(x, val));
					if (exact == null)
						throw new Mistake("no LCD script '" + val + "'; close to it: " + Close(val, scripts));
					s.ContentType = ContentType.SCRIPT;
					s.Script = exact;
				}));
			AddIndexed("screen.script");

			Adds("screen.scripts", "registered TextSurfaceScript IDs available on an LCD surface (optionally :index)",
				SurfaceRead(s => { var list = new List<string>(); s.GetScripts(list); return Some(list, 60); }));
			AddIndexed("screen.scripts");

			Adds("screen.image", "currently shown image ID on an LCD surface (optionally :index)",
				SurfaceRead(s => string.IsNullOrEmpty(s.CurrentlyShownImage) ? "none" : s.CurrentlyShownImage),
				SurfaceWrite((s, val) =>
				{
					s.ClearImagesFromSelection();
					if (!Same(val, "none") && val.Length > 0)
					{
						s.ContentType = ContentType.TEXT_AND_IMAGE;
						s.AddImageToSelection(val, true);
					}
				}));
			AddIndexed("screen.image");

			Adds("screen.sprites", "available sprite texture names on an LCD surface (optionally :index)",
				SurfaceRead(s => { var list = new List<string>(); s.GetSprites(list); return Some(list, 40); }));
			AddIndexed("screen.sprites");

			Adds("drawn:", "how many lines, sprites and triangles of a material were in the last picture, like drawn:GizmoDrawLine (setk sim only)",
				(item, arg) =>
				{
					int count = 0;
					if (item is IMySession)
						Shown("drawn").TryGetValue(arg, out count);
					return item is IMySession ? (object)(double)count : null;
				});
			Adds("drawn", "the materials in the last picture, with counts (setk sim only)",
				(item, arg) => item is IMySession ? Some(Counts(Shown("drawn")), 40) : null);
			Adds("notes", "the notifications on the screen (setk sim only)",
				(item, arg) => item is IMySession ? Some(new List<string>(Shown("notes").Keys), 20) : null);
			Adds("chat", "the lines in the player's chat, \"sender: text\", also those only a mod's ShowMessage wrote (setk sim only)",
				(item, arg) => item is IMySession ? Some(new List<string>(Shown("chat").Keys), 40) : null);
			Adds("texts", "the texts in the open windows, like a mission screen (setk sim only)",
				(item, arg) => item is IMySession ? Some(new List<string>(Shown("texts").Keys), 60) : null);
			Adds("clipboard", "the text last copied to the clipboard, or none (setk sim only)",
				(item, arg) => item is IMySession ? DialogCall("clipboard")["val"] : null);
			Adds("sounds", "what the player hears now, or heard in the last second; on a block or grid only what comes from there (setk sim only)",
				(item, arg) =>
				{
					IMyEntity entity = EntityOf(item);
					return entity == null && !(item is IMySession) ? null
						: Some(new List<string>(Shown(entity == null ? "sounds" : "sounds:" + entity.EntityId).Keys), 40);
				});
			Adds("glow", "colours given to the glowing parts of a model, like Emissive=0,255,0 or Emissive=0,255,0*0.5 (setk sim only)",
				(item, arg) =>
				{
					IMyEntity entity = EntityOf(item);
					return entity == null ? null : Some(new List<string>(Shown("glow:" + entity.EntityId).Keys), 40);
				});
			Adds("glow:", "colour given to one glowing part of a model, like glow:Emissive0=0,255,0 (setk sim only)",
				(item, arg) =>
				{
					IMyEntity entity = EntityOf(item);
					if (entity == null) return null;
					foreach (string part in Shown("glow:" + entity.EntityId).Keys)
						if (part.StartsWith(arg + "=", StringComparison.OrdinalIgnoreCase))
							return part.Substring(arg.Length + 1);
					return "none";
				});
			Func<object, string, object> sprites = (item, arg) => SurfaceOf(item, arg) == null ? null
				: Some(new List<string>(Shown("sprites:" + EntityOf(item).EntityId + ":" + (string.IsNullOrEmpty(arg) ? 0 : (int)Number(arg))).Keys), 60);
			Adds("screen.drawn", "what an LCD surface shows: texts, and pictures as \"name WxH r,g,b\" (optionally :index, setk sim only)", sprites);
			Adds("screen.drawn:", "what an LCD surface shows (setk sim only)", sprites);

			Adds("screen.gentex", "whether GeneratedTextures is supported on this host",
				(item, arg) => item is IMySession ? (object)MyAPIGateway.GeneratedTextures.IsSupported : null);

			// ---- events, chat, particles, campaign ---------------------------------------------------

			Adds("events", "recorded watch events separated by |, or none",
				(item, arg) => item is IMySession ? (watched.Count == 0 ? "none" : string.Join(" | ", watched)) : null);

			Adds("events.count", "number of recorded watch events",
				(item, arg) => item is IMySession ? (object)(double)watched.Count : null);

			Adds("chat.sent", "whether the last chat command was left to send to others (false if a mod handled it)",
				(item, arg) => item is IMySession ? (object)lastChatSent : null);

			Adds("particles", "names of active particle effects, or none",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					var list = new List<string>();
					foreach (MyParticleEffect e in MyParticlesManager.Effects)
						list.Add(e.GetName() + (e.IsStopped ? "(stopped)" : ""));
					return Some(list, 30);
				});

			Adds("particles.count", "number of active particle effects",
				(item, arg) => item is IMySession ? (object)(double)MyParticlesManager.InstanceCount : null);

			Adds("frame", "simulation frame counter (GameplayFrameCounter)",
				(item, arg) => item is IMySession ? (object)(double)MyAPIGateway.Session.GameplayFrameCounter : null);

			Adds("campaign", "active campaign name, or none",
				(item, arg) => item is IMySession ? (MyCampaignManager.Static.IsCampaignRunning ? MyCampaignManager.Static.ActiveCampaignName : "none") : null);

			Adds("players", "number of online human players",
				(item, arg) =>
				{
					if (!(item is IMySession)) return null;
					var list = new List<IMyPlayer>();
					MyAPIGateway.Players.GetPlayers(list, p => !p.IsBot);
					return (object)(double)list.Count;
				});

			Adds("dedicated", "whether this machine is a dedicated server",
				(item, arg) => item is IMySession ? (object)MyAPIGateway.Utilities.IsDedicated : null);

			Adds("cost.us", "mod CPU microseconds per tick from the last cost (setk sim only)",
				(item, arg) => item is IMySession ? (costMeasured ? (object)costUs : "none") : null);
			Adds("cost.insn", "mod CPU instructions per tick from the last cost, steady on a busy machine (cycles on Windows, setk sim only)",
				(item, arg) => item is IMySession ? (costMeasured ? (object)costInsn : "none") : null);
			Adds("cost.bytes", "managed bytes the mod allocated per tick in the last cost (setk sim only)",
				(item, arg) => item is IMySession ? (costMeasured ? (object)costBytes : "none") : null);
			Adds("cost.top", "top mod methods and components from the last cost (setk sim only)",
				(item, arg) => item is IMySession ? (costMeasured ? costTop : "none") : null);

			// ---- commands ----------------------------------------------------------------------------

			On("play", "play <effect> <place> [scale=1] [vel=0,0,0]", "starts a particle effect at a place", args =>
			{
				float scale = (float)Number(args.Option("scale", "1"));
				string velText = args.Option("vel", "");
				args.Need(2);
				string name = args[0];
				MatrixD matrix = Site(args[1], 1, false);
				Vector3D pos = matrix.Translation;
				MyParticleEffect fx;
				if (!MyParticlesManager.TryCreateParticleEffect(name, ref matrix, ref pos, uint.MaxValue, out fx) || fx == null)
					throw new Exception("particle effect '" + name + "' did not start (unknown name, camera further than DistanceMax, or limit reached)");
				if (scale != 1f)
					fx.UserScale = scale;
				if (velText != "")
					fx.Velocity = (Vector3)Vector(velText);
				playedEffects.Add(fx.Id);
			});

			On("reloaddefs", "reloaddefs", "reloads game and mod definitions in the running world without restarting", args =>
			{
				StopPlayedEffects();
				MyDefinitionManager.Static.UnloadData(false);
				MyDefinitionManager.Static.LoadData(MyAPIGateway.Session.Mods);
			});

			On("chat", "chat <text>", "says it as the player does: mods see it first (MessageEntered), then the other players unless a mod keeps it", args =>
			{
				args.Need(1);
				string text = string.Join(" ", args.Words);
				bool sendToOthers = true;
				ulong sender = MyAPIGateway.Multiplayer != null ? MyAPIGateway.Multiplayer.MyId : 0UL;
				MyAPIUtilities.Static.EnterMessage(sender, text, ref sendToOthers);
				lastChatSent = sendToOthers;
				if (sendToOthers)
					MyAPIGateway.Utilities.SendMessage(text);
			});

			On("modmsg", "modmsg <id> <text>", "sends a mod-to-mod message via Utilities.SendModMessage", args =>
			{
				args.Need(2);
				long id = Long(args[0]);
				MyAPIGateway.Utilities.SendModMessage(id, string.Join(" ", args.From(1)));
			});

			On("netmsg", "netmsg <ushortId> <text> [server|self|others] [raw]", "sends a multiplayer mod message (UTF-8, or base64 with raw)", args =>
			{
				bool raw = false, gotMode = false;
				string mode = "server";
				while (args.Count > 2)
				{
					string last = args.Words[args.Count - 1];
					if (!raw && Same(last, "raw")) { raw = true; args.Words.RemoveAt(args.Count - 1); }
					else if (!gotMode && (Same(last, "server") || Same(last, "self") || Same(last, "others")))
					{ mode = last.ToLowerInvariant(); gotMode = true; args.Words.RemoveAt(args.Count - 1); }
					else break;
				}
				args.Need(2);
				ushort id = (ushort)Number(args[0]);
				string payload = string.Join(" ", args.From(1));
				byte[] data = raw ? Convert.FromBase64String(payload) : Encoding.UTF8.GetBytes(payload);
				bool ok = mode == "others" ? MyAPIGateway.Multiplayer.SendMessageToOthers(id, data, true)
					: mode == "self" ? MyAPIGateway.Multiplayer.SendMessageTo(id, data, MyAPIGateway.Multiplayer.MyId, true)
					: MyAPIGateway.Multiplayer.SendMessageToServer(id, data, true);
				if (!ok)
					throw new Exception("the game refused to send netmsg " + id);
			});

			On("watch", "watch on|off|clear | watch modmsg <id> | watch netmsg <ushortId>", "records entity, screen, damage, chat, mod and network events into world events", args =>
			{
				string sub = args[0].ToLowerInvariant();
				if (sub == "on") StartWatching();
				else if (sub == "off") StopWatching();
				else if (sub == "clear") watched.Clear();
				else if (sub == "modmsg")
				{
					long id = Long(args[1]);
					if (!modWatchers.ContainsKey(id))
					{
						Action<object> h = p => Record("modmsg:" + id + ":" + (p == null ? "null" : p.ToString()));
						modWatchers[id] = h;
						MyAPIGateway.Utilities.RegisterMessageHandler(id, h);
					}
				}
				else if (sub == "netmsg")
				{
					ushort id = (ushort)Number(args[1]);
					if (!netWatchers.ContainsKey(id))
					{
						Action<ushort, byte[], ulong, bool> h = (hid, data, sender, fromServer) =>
							Record("netmsg:" + hid + ":" + sender + ":" + (fromServer ? "srv" : "cli") + ":" + (data == null ? "" : Encoding.UTF8.GetString(data)));
						netWatchers[id] = h;
						MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(id, h);
					}
				}
				else
					throw new Mistake("usage: watch on|off|clear | watch modmsg <id> | watch netmsg <ushortId>");
			});

			On("dialog", "dialog press <label> | dialog set <label> <value> | dialog plugin [name] | dialog close",
				"on the topmost open window only: clicks a button, sets the control next to a label (the nearest on its row; two quote marks as the value empty a textbox) or closes it; the label is one argument, in quotes when it has spaces; or opens a loaded client plugin's config dialog (setk sim only)", args =>
			{
				args.Need(1);
				string sub = args[0].ToLowerInvariant();
				if (sub == "press")
				{
					args.Need(2);
					if (args.Count > 2)
						throw new Mistake("a label with spaces needs quotes: dialog press \"" + string.Join(" ", args.From(1)) + "\"");
					DialogCall("press", args[1]);
					resumeAt = tick + 2;
				}
				else if (sub == "set")
				{
					args.Need(3);       // "" is a value: dialog set "Name" "" empties a textbox
					DialogCall("set", args[1], string.Join(" ", args.From(2)));
					resumeAt = tick + 2;
				}
				else if (sub == "plugin")
				{
					DialogCall("plugin", args.Count > 1 ? string.Join(" ", args.From(1)) : "");
					WaitFor(() => DialogReady(), 3, "the plugin config dialog opening");
				}
				else if (sub == "close")
				{
					DialogCall("close");
					WaitFor(() => DialogReady(), 3, "the dialog closing");
				}
				else
					throw new Mistake("usage: dialog press <label> | dialog set <label> <value> | dialog plugin [name] | dialog close");
			});

			On("terminal", "terminal <block>|close", "opens a block's terminal on the screen, or closes it. Controls a mod adds to it work without this", args =>
			{
				if (Same(args[0], "close"))
				{
					MyAPIGateway.Gui.CloseTerminalScreen();
					resumeAt = tick + 2;
					return;
				}
				IMyTerminalBlock block = null;
				foreach (object item in Items(Find(args[0]))) { block = TerminalBlockOf(item); break; }
				if (block == null)
					throw new Exception(args[0] + " is not a terminal block");
				if (!OpenTerminal(block))
					throw new Exception("there is no living player to open a terminal");
				WaitFor(() => Terminal.Shown.ContainsKey(block.EntityId), 3, "the terminal of " + block.CustomName + " opening");
			});

			On("cost", "cost [ticks] [all]", "measures the mod's own time, instructions, allocations per tick and top methods (default 100 ticks; all includes dependency mods, setk sim only)", args =>
			{
				bool allMods = args.Flag("all");
				int ticks = args.Count > 0 ? (int)Long(args[0]) : 100;
				if (ticks < 1 || ticks > 60000)
					throw new Mistake("cost takes 1 to 60000 ticks");
				CostCall("start", allMods ? "all" : "");
				costActive = true;
				int beginAt = tick + 10, endAt = beginAt + ticks;
				bool begun = false;
				waiting = () =>
				{
					if (!begun)
					{
						if (tick < beginAt)
							return false;
						CostCall("begin");
						begun = true;
						return false;
					}
					if (tick < endAt)
						return false;
					Dictionary<string, string> reply = CostCall("stop", ticks.ToString());
					costActive = false;
					costMeasured = true;
					costUs = Number(reply["us"]);
					costInsn = Number(reply["insn"]);
					costBytes = Number(reply["bytes"]);
					costTop = reply["top"];
					Say(reply["summary"]);
					return true;
				};
			});
		}

		// ---- helpers -------------------------------------------------------------------------------

		static Func<object, string, object> SurfaceRead(Func<Sandbox.ModAPI.Ingame.IMyTextSurface, object> read)
		{
			return (item, arg) =>
			{
				Sandbox.ModAPI.Ingame.IMyTextSurface s = SurfaceOf(item, arg);
				return s == null ? null : read(s);
			};
		}

		static Func<object, string, string, bool> SurfaceWrite(Action<Sandbox.ModAPI.Ingame.IMyTextSurface, string> write)
		{
			return (item, arg, val) =>
			{
				Sandbox.ModAPI.Ingame.IMyTextSurface s = SurfaceOf(item, arg);
				if (s == null) return false;
				write(s, val);
				return true;
			};
		}

		void AddIndexed(string name)
		{
			Value v = values[name][values[name].Count - 1];
			Adds(name + ":", "", v.Read, v.Write);
		}

		static Sandbox.ModAPI.Ingame.IMyTextSurface SurfaceOf(object item, string arg)
		{
			var provider = EntityOf(item) as IMyTextSurfaceProvider;
			if (provider == null) return null;
			int index = string.IsNullOrEmpty(arg) ? 0 : (int)Number(arg);
			if (index < 0 || index >= provider.SurfaceCount)
				throw new Exception(Label(item) + " has " + provider.SurfaceCount + " screen(s), not #" + index);
			return provider.GetSurface(index);
		}

		static IMyEntity EntityOf(object item)
		{
			var slim = item as IMySlimBlock;
			return slim != null ? slim.FatBlock : item as IMyEntity;
		}

		static IMyTerminalBlock TerminalBlockOf(object item) { return EntityOf(item) as IMyTerminalBlock; }
		static IMyProgrammableBlock PbOf(object item) { return EntityOf(item) as IMyProgrammableBlock; }

		static bool PlayerAlive()
		{
			IMyPlayer player = MyAPIGateway.Session.Player;
			return player != null && player.Character != null && !player.Character.IsDead;
		}

		bool OpenTerminal(IMyTerminalBlock block)
		{
			if (!PlayerAlive())
				return false;
			if (!terminalHooked) // late, so that the mods have added theirs by the time these run
			{
				terminalHooked = true;
				MyAPIGateway.TerminalControls.CustomControlGetter += OnCustomControls;
				MyAPIGateway.TerminalControls.CustomActionGetter += OnCustomActions;
			}
			Terminal.Shown.Remove(block.EntityId);
			MyAPIGateway.Gui.ShowTerminalPage(MyTerminalPageEnum.ControlPanel, MyAPIGateway.Session.Player.Character, block);
			return true;
		}

		/// <summary>Opens the terminal a command failed for, so that the mods add their controls, and runs the command again.</summary>
		bool TryWithTerminal(Exception e)
		{
			var never = e as Terminal.NeverOpened;
			if (never == null || !OpenTerminal(never.Block))
				return false;
			int limit = tick + Hz;
			bool closing = false;
			waiting = () =>
			{
				if (!Terminal.Shown.ContainsKey(never.Block.EntityId))
				{
					if (tick < limit)
						return false;
					Terminal.Saw(never.Block, Terminal.All(never.Block));
				}
				if (!closing)
					MyAPIGateway.Gui.CloseTerminalScreen();
				closing = true;
				// It fades out first, and takes the player's input while it does.
				if (!string.IsNullOrEmpty(MyAPIGateway.Gui.ActiveGamePlayScreen) && tick < limit + Hz)
					return false;
				return again = true;
			};
			return true;
		}

		void OnCustomControls(IMyTerminalBlock block, List<IMyTerminalControl> controls)
		{
			if (block != null && controls != null)
				Terminal.Saw(block, new List<IMyTerminalControl>(controls));
		}

		void OnCustomActions(IMyTerminalBlock block, List<IMyTerminalAction> actions)
		{
			if (block != null && actions != null)
				Terminal.ShownActions[block.EntityId] = new List<IMyTerminalAction>(actions);
		}

		void StartWatching()
		{
			if (watching) return;
			watching = true;
			MyAPIGateway.Entities.OnEntityAdd += OnWatchEntityAdd;
			MyAPIGateway.Entities.OnEntityRemove += OnWatchEntityRemove;
			if (watchScreenAdded == null)
			{
				watchScreenAdded = s => Record("screen+:" + (s == null ? "null" : s.GetType().Name));
				watchScreenRemoved = s => Record("screen-:" + (s == null ? "null" : s.GetType().Name));
			}
			MyVisualScriptLogicProvider.ScreenAdded += watchScreenAdded;
			MyVisualScriptLogicProvider.ScreenRemoved += watchScreenRemoved;
			MyAPIGateway.Utilities.MessageEnteredSender += OnWatchChat;
			MyAPIGateway.Utilities.MessageRecieved += OnWatchHeard;
			if (!damageHooked)
			{
				damageHooked = true;
				MyAPIGateway.Session.DamageSystem.RegisterAfterDamageHandler(int.MaxValue, OnWatchDamage);
			}
		}

		void StopWatching()
		{
			if (watching)
			{
				watching = false;
				MyAPIGateway.Entities.OnEntityAdd -= OnWatchEntityAdd;
				MyAPIGateway.Entities.OnEntityRemove -= OnWatchEntityRemove;
				if (watchScreenAdded != null)
				{
					MyVisualScriptLogicProvider.ScreenAdded -= watchScreenAdded;
					MyVisualScriptLogicProvider.ScreenRemoved -= watchScreenRemoved;
				}
				MyAPIGateway.Utilities.MessageEnteredSender -= OnWatchChat;
				MyAPIGateway.Utilities.MessageRecieved -= OnWatchHeard;
			}
			foreach (KeyValuePair<long, Action<object>> kv in modWatchers)
				MyAPIGateway.Utilities.UnregisterMessageHandler(kv.Key, kv.Value);
			modWatchers.Clear();
			foreach (KeyValuePair<ushort, Action<ushort, byte[], ulong, bool>> kv in netWatchers)
				MyAPIGateway.Multiplayer.UnregisterSecureMessageHandler(kv.Key, kv.Value);
			netWatchers.Clear();
		}

		void UnhookModding()
		{
			MyAPIGateway.Entities.OnCloseAll -= UnhookModding;
			StopWatching();
			CancelCost();
			if (terminalHooked)
			{
				terminalHooked = false;
				MyAPIGateway.TerminalControls.CustomControlGetter -= OnCustomControls;
				MyAPIGateway.TerminalControls.CustomActionGetter -= OnCustomActions;
			}
		}

		void Record(string entry)
		{
			if (watched.Count >= 200) watched.RemoveAt(0);
			watched.Add(entry);
		}

		void OnWatchEntityAdd(IMyEntity e) { Record("entity+:" + (string.IsNullOrEmpty(e.DisplayName) ? e.GetType().Name : e.DisplayName)); }
		void OnWatchEntityRemove(IMyEntity e) { Record("entity-:" + (string.IsNullOrEmpty(e.DisplayName) ? e.GetType().Name : e.DisplayName)); }
		void OnWatchHeard(ulong sender, string msg) { Record("heard:" + sender + ":" + msg); }
		void OnWatchChat(ulong sender, string msg, ref bool send) { Record("chat:" + sender + ":" + msg); }
		void OnWatchDamage(object target, MyDamageInformation info)
		{
			if (watching) Record("damage:" + info.Type.String + ":" + Num(info.Amount));
		}

		static string DefinitionErrors(TErrorSeverity minimum)
		{
			var list = new List<string>();
			foreach (MyDefinitionErrors.Error e in MyDefinitionErrors.GetErrors())
				if (e.Severity >= minimum)
					list.Add(e.ErrorSeverity + ":" + e.ModName + ":" + e.Message);
			return list.Count == 0 ? "none" : Some(list, 20);
		}

		static HashSet<Guid> ClaimedStorageGuids()
		{
			var set = new HashSet<Guid>();
			foreach (MyModStorageComponentDefinition def in MyDefinitionManager.Static.GetEntityComponentDefinitions<MyModStorageComponentDefinition>())
				if (def.RegisteredStorageGuids != null)
					foreach (Guid g in def.RegisteredStorageGuids)
						set.Add(g);
			return set;
		}

		/// <summary>Finds a definition across all game definition collections, not only GetAllDefinitions().</summary>
		/// <summary>Definitions the game keeps apart from GetAllDefinitions.</summary>
		static MyDefinitionBase OtherDefinition(MyDefinitionId id)
		{
			MyDefinitionBase found = MyDefinitionManager.Static.GetDefinition<MyDefinitionBase>(id)
				?? FindIn(id, MyDefinitionManager.Static.GetPlanetsGeneratorsDefinitions())
				?? FindIn(id, MyDefinitionManager.Static.GetVoxelMaterialDefinitions())
				?? FindIn(id, MyDefinitionManager.Static.GetLCDTexturesDefinitions())
				?? FindIn(id, MyDefinitionManager.Static.GetSoundDefinitions())
				?? FindIn(id, MyDefinitionManager.Static.GetSpawnGroupDefinitions())
				?? FindIn(id, MyDefinitionManager.Static.GetWeatherDefinitions())
				?? FindIn(id, MyDefinitionManager.Static.GetTransparentMaterialDefinitions());
			if (found != null)
				return found;
			MyAmmoDefinition ammo;
			if (MyDefinitionManager.Static.TryGetAmmoDefinition(id, out ammo)) return ammo;
			MyWeaponDefinition weapon;
			if (MyDefinitionManager.Static.TryGetWeaponDefinition(id, out weapon)) return weapon;
			MyPrefabDefinition prefab = MyDefinitionManager.Static.GetPrefabDefinition(id.SubtypeName);
			return prefab != null && prefab.Id == id ? prefab : null;
		}

		static MyDefinitionBase FindIn<T>(MyDefinitionId id, IEnumerable<T> defs) where T : MyDefinitionBase
		{
			if (defs == null) return null;
			foreach (T def in defs)
				if (def != null && def.Id == id)
					return def;
			return null;
		}

		/// <summary>
		/// Reads common typed fields directly from definition classes, including fields GetObjectBuilder() omits
		/// (e.g. Component Mass, Battery MaxStoredPower). Returns null if not handled here so XML fallback can run.
		/// </summary>
		static object TypedDefinitionValue(MyDefinitionBase def, string name)
		{
			string k = name.ToLowerInvariant();
			switch (k)
			{
				case "id": return Short(def.Id);
				case "type": return def.Id.TypeId.ToString().Replace("MyObjectBuilder_", "");
				case "subtype": return def.Id.SubtypeName;
				case "displayname": return def.DisplayNameText ?? "";
				case "public": return def.Public;
				case "enabled": return def.Enabled;
				case "mod": return def.Context == null || def.Context.IsBaseGame ? "game" : def.Context.ModName;
				case "dlcs": return def.DLCs == null || def.DLCs.Length == 0 ? "none" : string.Join(", ", def.DLCs);
			}
			var phys = def as MyPhysicalItemDefinition;
			if (phys != null)
			{
				switch (k)
				{
					case "mass": return (double)phys.Mass;
					case "volume": return (double)phys.Volume;
					case "maxstackamount": return (double)phys.MaxStackAmount;
					case "minimalpriceperunit": return (double)phys.MinimalPricePerUnit;
					case "health": return (double)phys.Health;
					case "model": return phys.Model ?? "none";
				}
				var comp = def as MyComponentDefinition;
				if (comp != null)
				{
					if (k == "maxintegrity") return (double)comp.MaxIntegrity;
					if (k == "dropprobability") return (double)comp.DropProbability;
				}
				var mag = def as MyAmmoMagazineDefinition;
				if (mag != null)
				{
					if (k == "capacity") return (double)mag.Capacity;
					if (k == "ammodefinitionid") return Short(mag.AmmoDefinitionId);
				}
			}
			var cube = def as MyCubeBlockDefinition;
			if (cube != null)
			{
				switch (k)
				{
					case "cubesize": return cube.CubeSize.ToString();
					case "size": return cube.Size.X + "," + cube.Size.Y + "," + cube.Size.Z;
					case "pcu": return (double)cube.PCU;
					case "maxintegrity": return (double)cube.MaxIntegrity;
					case "buildtimeseconds": return cube.IntegrityPointsPerSec > 0 ? (double)(cube.MaxIntegrity / cube.IntegrityPointsPerSec) : 0.0;
					case "integritypointspersec": return (double)cube.IntegrityPointsPerSec;
					case "disassembleratio": return (double)cube.DisassembleRatio;
					case "deformationratio": return (double)cube.DeformationRatio;
					case "model": return cube.Model ?? "none";
					case "blockpairname": return cube.BlockPairName ?? "";
					case "mass": return (double)cube.Mass;
					case "isairtight": return cube.IsAirTight.HasValue ? (object)cube.IsAirTight.Value : "auto";
					case "generaldamagemultiplier": return (double)cube.GeneralDamageMultiplier;
					case "components":
						if (cube.Components == null || cube.Components.Length == 0) return "none";
						var parts = new List<string>();
						foreach (MyCubeBlockDefinition.Component c in cube.Components)
							parts.Add(c.Definition.Id.SubtypeName + "x" + c.Count);
						return string.Join(", ", parts);
				}
			}
			var power = def as MyPowerProducerDefinition;
			if (power != null && k == "maxpoweroutput") return (double)power.MaxPowerOutput;
			var bat = def as MyBatteryBlockDefinition;
			if (bat != null)
			{
				if (k == "maxstoredpower") return (double)bat.MaxStoredPower;
				if (k == "initialstoredpowerratio") return (double)bat.InitialStoredPowerRatio;
				if (k == "requiredpowerinput") return (double)bat.RequiredPowerInput;
				if (k == "rechargemultiplier") return (double)bat.RechargeMultiplier;
			}
			var reactor = def as MyReactorDefinition;
			if (reactor != null)
			{
				if (k == "fuelproductiontocapacitymultiplier") return (double)reactor.FuelProductionToCapacityMultiplier;
				if (k == "inventorymaxvolume") return (double)reactor.InventoryMaxVolume;
			}
			var thrust = def as MyThrustDefinition;
			if (thrust != null)
			{
				if (k == "forcemagnitude") return (double)thrust.ForceMagnitude;
				if (k == "maxpowerconsumption") return (double)thrust.MaxPowerConsumption;
				if (k == "minpowerconsumption") return (double)thrust.MinPowerConsumption;
				if (k == "thrustertype") return thrust.ThrusterType.String;
			}
			var tank = def as MyGasTankDefinition;
			if (tank != null)
			{
				if (k == "capacity") return (double)tank.Capacity;
				if (k == "storedgasid") return Short(tank.StoredGasId);
			}
			var cargo = def as MyCargoContainerDefinition;
			if (cargo != null && k == "inventorysize") return Text(cargo.InventorySize);
			var prod = def as MyProductionBlockDefinition;
			if (prod != null)
			{
				if (k == "standbypowerconsumption") return (double)prod.StandbyPowerConsumption;
				if (k == "operationalpowerconsumption") return (double)prod.OperationalPowerConsumption;
				if (k == "inventorymaxvolume") return (double)prod.InventoryMaxVolume;
			}
			var asm = def as MyAssemblerDefinition;
			if (asm != null && k == "assemblyspeed") return (double)asm.AssemblySpeed;
			var refn = def as MyRefineryDefinition;
			if (refn != null)
			{
				if (k == "refinespeed") return (double)refn.RefineSpeed;
				if (k == "materialefficiency") return (double)refn.MaterialEfficiency;
			}
			var jump = def as MyJumpDriveDefinition;
			if (jump != null)
			{
				if (k == "powerneededforjump") return (double)jump.PowerNeededForJump;
				if (k == "maxjumpdistance") return (double)jump.MaxJumpDistance;
				if (k == "maxjumpmass") return (double)jump.MaxJumpMass;
				if (k == "requiredpowerinput") return (double)jump.RequiredPowerInput;
			}
			var gyro = def as MyGyroDefinition;
			if (gyro != null)
			{
				if (k == "forcemagnitude") return (double)gyro.ForceMagnitude;
				if (k == "requiredpowerinput") return (double)gyro.RequiredPowerInput;
			}
			var antenna = def as MyRadioAntennaDefinition;
			if (antenna != null && k == "maxbroadcastradius") return (double)antenna.MaxBroadcastRadius;
			var beacon = def as MyBeaconDefinition;
			if (beacon != null && k == "maxbroadcastradius") return (double)beacon.MaxBroadcastRadius;
			var ore = def as MyOreDetectorDefinition;
			if (ore != null && k == "maximumrange") return (double)ore.MaximumRange;
			var piston = def as MyPistonBaseDefinition;
			if (piston != null)
			{
				if (k == "minimum") return (double)piston.Minimum;
				if (k == "maximum") return (double)piston.Maximum;
				if (k == "maxvelocity") return (double)piston.MaxVelocity;
			}
			var bp = def as MyBlueprintDefinitionBase;
			if (bp != null && k == "baseproductiontimeinseconds") return (double)bp.BaseProductionTimeInSeconds;
			var wep = def as MyWeaponDefinition;
			if (wep != null && k == "reloadtime") return (double)wep.ReloadTime;
			var ammo = def as MyAmmoDefinition;
			if (ammo != null)
			{
				if (k == "desiredspeed") return (double)ammo.DesiredSpeed;
				if (k == "maxtrajectory") return (double)ammo.MaxTrajectory;
				if (k == "backkickforce") return (double)ammo.BackkickForce;
			}
			var proj = def as MyProjectileAmmoDefinition;
			if (proj != null)
			{
				if (k == "projectilemassdamage") return (double)proj.ProjectileMassDamage;
				if (k == "projectilehealthdamage") return (double)proj.ProjectileHealthDamage;
			}
			var mis = def as MyMissileAmmoDefinition;
			if (mis != null)
			{
				if (k == "missileexplosionradius") return (double)mis.MissileExplosionRadius;
				if (k == "missileexplosiondamage") return (double)mis.MissileExplosionDamage;
			}
			var vox = def as MyVoxelMaterialDefinition;
			if (vox != null)
			{
				if (k == "minedore") return vox.MinedOre ?? "none";
				if (k == "minedoreratio") return (double)vox.MinedOreRatio;
				if (k == "canbeharvested") return vox.CanBeHarvested;
			}
			var planet = def as MyPlanetGeneratorDefinition;
			if (planet != null)
			{
				if (k == "surfacegravity") return (double)planet.SurfaceGravity;
				if (k == "hasatmosphere") return planet.HasAtmosphere;
			}
			var sg = def as MySpawnGroupDefinition;
			if (sg != null)
			{
				if (k == "frequency") return (double)sg.Frequency;
				if (k == "ispirate") return sg.IsPirate;
				if (k == "iscargoship") return sg.IsCargoShip;
				if (k == "isencounter") return sg.IsEncounter;
			}
			var lcd = def as MyLCDTextureDefinition;
			if (lcd != null)
			{
				if (k == "texturepath") return lcd.TexturePath ?? "none";
				if (k == "spritepath") return lcd.SpritePath ?? "none";
				if (k == "selectable") return lcd.Selectable;
			}
			return null;
		}

		/// <summary>Asks the engine (testing/SETestKit.Engine/Screens.cs), which answers at once.</summary>
		static Dictionary<string, int> Shown(string what)
		{
			var counts = new Dictionary<string, int>();
			MyAPIGateway.Utilities.SendModMessage(5354446977, new KeyValuePair<string, Dictionary<string, int>>(what, counts));
			if (!counts.Remove("*"))
				throw new Exception("only setk sim knows what is shown and heard; in the game use looks");
			return counts;
		}

		static List<string> Counts(Dictionary<string, int> counts)
		{
			var list = new List<string>();
			foreach (KeyValuePair<string, int> pair in counts)
				list.Add(pair.Key + "=" + pair.Value);
			list.Sort();
			return list;
		}

		static Dictionary<string, string> DialogCall(string op, string first = "", string second = "")
		{
			var ask = new Dictionary<string, string>();
			ask["op"] = op;
			if (op == "press" || op == "set") ask["label"] = first;
			if (op == "set")
			{
				ask["val"] = second;
				try { ask["bool"] = Bool(second) ? "1" : "0"; }     // a checkbox takes the words set takes: the engine has no list of its own
				catch (Exception) { }
			}
			if (op == "plugin") ask["name"] = first;
			MyAPIGateway.Utilities.SendModMessage(5354446981, ask);
			if (!ask.Remove("*"))
				throw new Exception("only setk sim drives dialogs and reads the clipboard; in the game use click or key");
			string err;
			if (ask.TryGetValue("err", out err) && !string.IsNullOrEmpty(err))
				throw new Exception(err);
			return ask;
		}

		static bool DialogReady()
		{
			return DialogCall("ready")["ready"] == "1";
		}

		static void CloseDialogs()
		{
			var ask = new Dictionary<string, string>();
			ask["op"] = "close";
			ask["all"] = "1";
			MyAPIGateway.Utilities.SendModMessage(5354446981, ask);
		}

		static Dictionary<string, string> CostCall(string command, string arg = "")
		{
			var reply = new Dictionary<string, string>();
			reply["cmd"] = command;
			reply["arg"] = arg;
			MyAPIGateway.Utilities.SendModMessage(5354446978, reply);
			if (!reply.Remove("*"))
				throw new Exception("only setk sim measures mod cost; in unit tests use Cost.Check");
			return reply;
		}

		void CancelCost()
		{
			if (!costActive)
				return;
			costActive = false;
			try { CostCall("cancel"); }
			catch (Exception) { }
		}

		void ClearCost()
		{
			CancelCost();
			costMeasured = false;
			costUs = 0;
			costInsn = 0;
			costBytes = 0;
			costTop = "none";
		}
	}
}
