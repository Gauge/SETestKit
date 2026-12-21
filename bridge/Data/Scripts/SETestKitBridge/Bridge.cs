using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Sandbox.Game;
using Sandbox.ModAPI;
using VRage.Game.Components;

namespace SETestKitBridge
{
	/// <summary>A command that names something that does not exist: fails does not count it as refused.</summary>
	public class Mistake : Exception { public Mistake(string message) : base(message) { } }

	/// <summary>A target that is not there. A joined player gets grids a little later than the server, so there it is worth waiting.</summary>
	public class Absent : Mistake { public Absent(string message) : base(message) { } }

	/// <summary>
	/// Live control (setk do). setk writes a command file into this mod's local storage; the bridge runs the
	/// lines in the game and writes back one result per line. Waiting happens here, in game time, so nothing
	/// polls. Test worlds only: setk adds it to the world it builds and takes it out of the Mods folder after.
	///
	/// cmd.txt   "@id" then one command per line.
	/// res-id.txt  "kind|line|text" per result, then "end". Kinds: ok, say, pass, fail, err.
	/// ready.txt   written once the session is playable.
	///
	/// This file is the queue and the files; Commands.cs is what the commands do, Targets.cs what a name
	/// refers to, Values.cs reading and changing things, Building.cs making grids.
	/// </summary>
	[MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
	public partial class Bridge : MySessionComponentBase
	{
		const string CommandFile = "cmd.txt", ReadyFile = "ready.txt";
		const int Hz = 60;

		class Line
		{
			public int Number;
			public string Text;
		}

		readonly Queue<Line> pending = new Queue<Line>();
		readonly StringBuilder answer = new StringBuilder();
		Line current;
		string request;
		bool server, ready, reloading, again; // again: run the current line once more
		int tick, resumeAt;

		// A condition being waited for: returns true when it is settled.
		Func<bool> waiting;

		delegate void Work(Args args);

		class Command
		{
			public string Usage;
			public Work Run;
		}

		readonly Dictionary<string, Command> commands = new Dictionary<string, Command>(StringComparer.OrdinalIgnoreCase);

		/// <summary>
		/// Adds a command. setk do help reads the usage and the explanation from these calls in the source, so write
		/// both as plain one-line strings. Throw an exception to fail: its message is what the caller reads.
		/// </summary>
		void On(string verb, string usage, string explanation, Work run)
		{
			commands[verb] = new Command { Usage = usage, Run = run };
		}

		class Value
		{
			public Func<object, string, object> Read;
			public Func<object, string, string, bool> Write;
			public bool FromMod;
			public bool Local;
		}

		static readonly Dictionary<string, List<Value>> values = new Dictionary<string, List<Value>>(StringComparer.OrdinalIgnoreCase);

		/// <summary>
		/// Adds a value for get, expect, until and set. read(item, argument) returns null where the value does not
		/// apply; write(item, argument, new text) returns false there. An item is an IMySlimBlock, an IMyEntity (grid
		/// or character) or the IMySession. A name ending in ":" takes an argument: "res.in:" answers res.in:hydrogen.
		/// </summary>
		void Adds(string name, string explanation, Func<object, string, object> read, Func<object, string, string, bool> write = null, bool local = false)
		{
			List<Value> list;
			if (!values.TryGetValue(name, out list))
				values[name] = list = new List<Value>();
			list.Add(new Value { Read = read, Write = write, Local = local });
		}

		static List<Value> Registered(string name, out string argument)
		{
			int colon = name.IndexOf(':');
			argument = colon < 0 ? "" : name.Substring(colon + 1);
			List<Value> list;
			return values.TryGetValue(colon < 0 ? name : name.Substring(0, colon + 1), out list) ? list : new List<Value>();
		}

		// One per file of commands; a file implements its own.
		partial void AddBasics();
		partial void AddGrids();
		partial void AddIndustry();
		partial void AddWorld();
		partial void AddModding();

		/// <summary>The words after the verb. Options (name=value) and flags are taken out from anywhere after the first.</summary>
		class Args
		{
			public readonly List<string> Words;
			readonly string usage;

			public Args(List<string> words, string usage) { Words = words; this.usage = usage; }

			public int Count { get { return Words.Count; } }

			public string this[int i]
			{
				get
				{
					if (i >= Words.Count)
						throw new Mistake("usage: " + usage);
					return Words[i];
				}
			}

			public void Need(int count)
			{
				if (Words.Count < count)
					throw new Mistake("usage: " + usage);
			}

			public List<string> From(int i) { return i < Words.Count ? Words.GetRange(i, Words.Count - i) : new List<string>(); }

			public string Option(string name, string fallback)
			{
				int i = Words.FindIndex(Math.Min(1, Words.Count), w => w.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase));
				if (i < 0)
					return fallback;
				string value = Words[i].Substring(name.Length + 1);
				Words.RemoveAt(i);
				return value;
			}

			public bool Flag(string name)
			{
				int i = Words.FindIndex(Math.Min(1, Words.Count), w => Same(w, name));
				if (i >= 0)
					Words.RemoveAt(i);
				return i >= 0;
			}
		}

		/// <summary>What changes the world itself: done on a joined player's machine, nobody else would see it.</summary>
		static readonly HashSet<string> ByServer = new HashSet<string>(("build spawn remove clear rebuild move pin unpin damage explode save place construct gridop project "
			+ "transfer queue farm store contract service research turn fire summon voxel lightning trigger").Split(' '));

		static Exception OnlyServer(string what) { return new Mistake("only the server can " + what + ": leave out client (the joined player is a target called client there)"); }

		void Run(string line)
		{
			List<string> words = Words(line);
			Command command;
			if (!commands.TryGetValue(words[0], out command))
				throw new Mistake("no command '" + words[0] + "'; there are " + string.Join(" ", commands.Keys));
			if (!server && ByServer.Contains(words[0].ToLowerInvariant()))
				throw OnlyServer(words[0]);
			command.Run(new Args(words.GetRange(1, words.Count - 1), command.Usage));
		}

		/// <summary>Holds later commands until done() is true, or fails with what was awaited after some game seconds.</summary>
		void WaitFor(Func<bool> done, double seconds, string what)
		{
			int limit = tick + (int)(seconds * Hz);
			waiting = () =>
			{
				if (done())
					return true;
				if (tick >= limit)
					throw new Exception(what + " did not happen within " + Num(seconds) + "s");
				return false;
			};
		}

		public override void LoadData()
		{
			values.Clear();
			Terminal.Shown.Clear();
			Terminal.ShownActions.Clear();
			settingsWere.Clear();
			ClearCost();
			AddBasics();
			AddGrids();
			AddIndustry();
			AddWorld();
			AddModding();
			ListenToMods();
			UpdateOnPause = true;
			server = MyAPIGateway.Multiplayer == null || MyAPIGateway.Multiplayer.IsServer;
			Delete(ReadyFile);
			Delete(CommandFile);
		}

		public override void UpdateAfterSimulation()
		{
			if (reloading || Paused())
				return;
			tick++;
			HoldPinned();

			if (!ready)
			{
				bool playing = MyAPIGateway.Session.Player != null && MyAPIGateway.Session.Player.Character != null;
				bool dedicated = MyAPIGateway.Utilities.IsDedicated;
				// A joined player gets the grids around them in the second after their character.
				if (tick < (server ? Hz / 2 : 2 * Hz) || (!dedicated && !playing && tick < 5 * Hz))
					return;
				// The trash collector deletes small unpowered grids within seconds: test rigs, mostly.
				if (server)
					MyAPIGateway.Session.SessionSettings.TrashRemovalEnabled = false;
				if (playing)
					startedAt = MyAPIGateway.Session.Player.Character.WorldMatrix;
				// Only the server clears, and the game keeps the view in the character: a player who joins again starts in first person.
				if (playing && !server && MyAPIGateway.Session.CameraController != null && !MyAPIGateway.Session.CameraController.IsInFirstPersonView)
					ChooseView(false);
				if (server)
					RememberOriginal();
				Write(ReadyFile, "ready");
				ready = true;
			}

			if (waiting != null)
			{
				bool settled;
				try { settled = waiting(); }
				catch (Exception e)
				{
					if (TryWithTerminal(e))
						return;
					Stop(Reason(e));
					settled = true;
				}
				if (!settled)
					return;
				waiting = null;
			}

			while ((again || pending.Count > 0) && waiting == null && tick >= resumeAt && !reloading)
			{
				if (!again)
					current = pending.Dequeue();
				again = false;
				int before = answer.Length;
				try
				{
					Run(current.Text);
					if (answer.Length == before && waiting == null)
						Result("ok", "");
				}
				catch (Exception e)
				{
					if (!TryLater(e) && !TryWithTerminal(e))
						Stop(Reason(e));
				}
			}

			if (again || pending.Count > 0 || waiting != null || tick < resumeAt)
				return;
			if (request != null)
				Finish();
			else if (tick % 6 == 0)
				Poll();
		}

		Line late;
		int latest;

		bool TryLater(Exception e)
		{
			if (server || !(e is Absent))
				return false;
			if (late != current)
				latest = tick + 3 * Hz;
			late = current;
			again = tick < latest;
			resumeAt = tick + Hz / 10;
			return again;
		}

		/// <summary>The message; and for what the game threw, where, as its messages rarely say what was wrong.</summary>
		static string Reason(Exception e)
		{
			string[] frames = (e.StackTrace ?? "").Split('\n');
			string top = frames[0].Trim();
			return top == "" || top.Contains("SETestKitBridge") ? e.Message : e.Message + " (" + top + (frames.Length > 1 ? " " + frames[1].Trim() : "") + ")";
		}

		/// <summary>Later commands would work from a state that never came about, so an error drops them.</summary>
		void Stop(string message)
		{
			Result("err", message + (pending.Count > 0 ? " (" + pending.Count + " later commands not run)" : ""));
			pending.Clear();
			waiting = null;
			CancelCost();
			StopPilot();
			resumeAt = 0;
		}

		// setk renames cmd.tmp to cmd.txt, so a file seen here is complete.
		void Poll()
		{
			if (!Exists(CommandFile))
				return;
			string text = Read(CommandFile);
			Delete(CommandFile);
			request = "0";
			int number = 0;
			foreach (string raw in text.Split('\n'))
			{
				string line = raw.Trim();
				if (number == 0 && line.Length > 0 && line[0] == '@')
				{
					request = line.Substring(1);
					continue;
				}
				number++;
				if (line.Length > 0 && line[0] != '#')
					pending.Enqueue(new Line { Number = number, Text = line });
			}
			if (MyAPIGateway.Multiplayer.MultiplayerActive)
				resumeAt = tick + Hz / 5;       // what the other machines did just now arrives first
		}

		void Finish()
		{
			Write("res-" + request + ".txt", answer + "end\n");
			answer.Clear();
			request = null;
		}

		void Result(string kind, string text)
		{
			answer.Append(kind).Append('|').Append(current == null ? 0 : current.Number).Append('|')
				.Append(text.Replace("\r", "").Replace("\n", " / ")).Append('\n');
		}

		void Say(string text) { Result("say", text); }

		/// <summary>Loads the world again from disk, mods and scripts included, in the same game.</summary>
		void Reload()
		{
			pending.Clear();
			Result("ok", "");
			Finish();
			reloading = true;
			MyVisualScriptLogicProvider.SessionReloadLastCheckpoint(0);
		}

		// ---- files and text ------------------------------------------------------------------------

		static bool Exists(string file) { return MyAPIGateway.Utilities.FileExistsInLocalStorage(file, typeof(Bridge)); }

		static string Read(string file)
		{
			using (TextReader reader = MyAPIGateway.Utilities.ReadFileInLocalStorage(file, typeof(Bridge)))
				return reader.ReadToEnd();
		}

		static void Write(string file, string text)
		{
			using (TextWriter writer = MyAPIGateway.Utilities.WriteFileInLocalStorage(file, typeof(Bridge)))
				writer.Write(text);
		}

		static void Delete(string file)
		{
			if (Exists(file))
				MyAPIGateway.Utilities.DeleteFileInLocalStorage(file, typeof(Bridge));
		}

		static string Num(double value)
		{
			string text = value.ToString(Math.Abs(value) >= 100 ? "0.#" : "0.###", CultureInfo.InvariantCulture);
			return text == "-0" ? "0" : text;
		}

		static T Choice<T>(string text) where T : struct
		{
			T value;
			if (!Enum.TryParse(text, true, out value))
				throw new Exception("'" + text + "' is none of " + string.Join(", ", Enum.GetNames(typeof(T))));
			return value;
		}

		static double Number(string text)
		{
			double value;
			if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
				throw new Exception("'" + text + "' is not a number");
			return value;
		}

		static long Long(string text)
		{
			long value;
			if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
				throw new Exception("'" + text + "' is not an integer");
			return value;
		}

		/// <summary>Words separated by spaces; "double quotes" keep spaces, anywhere in a word. \n is a new line.</summary>
		static List<string> Words(string line)
		{
			var words = new List<string>();
			var word = new StringBuilder();
			bool quoted = false, any = false;
			foreach (char c in line)
			{
				if (c == '"') { quoted = !quoted; any = true; }
				else if (!quoted && (c == ' ' || c == '\t'))
				{
					if (any) words.Add(word.ToString());
					word.Clear();
					any = false;
				}
				else { word.Append(c); any = true; }
			}
			if (any) words.Add(word.ToString());
			return words.ConvertAll(w => w.Replace("\\n", "\n"));
		}

		/// <summary>The first few names, then how many more there are.</summary>
		static string Some(List<string> names, int limit = 12)
		{
			if (names.Count == 0)
				return "none";
			if (names.Count <= limit)
				return string.Join(", ", names);
			all = string.Join(", ", names);
			return some = string.Join(", ", names.GetRange(0, limit)) + " +" + (names.Count - limit) + " more";
		}

		/// <summary>The last list that was cut short, and all of it: ~ looks through all.</summary>
		static string some, all;

		static bool Contains(string text, string wanted)
		{
			return Has(text, wanted) || ReferenceEquals(text, some) && Has(all, wanted);
		}

		/// <summary>The names most like the one asked for, misspellings included: by the letter pairs they share.</summary>
		static string Close(string wanted, List<string> names)
		{
			wanted = wanted.ToLowerInvariant();
			int pairs = Math.Max(1, wanted.Length - 1);
			var scored = new List<KeyValuePair<double, string>>();
			foreach (string name in names)
			{
				string lower = name.ToLowerInvariant();
				int shared = 0;
				for (int i = 0; i + 2 <= wanted.Length; i++)
					if (lower.Contains(wanted.Substring(i, 2)))
						shared++;
				if (shared >= 0.7 * pairs && shared > 0)
					scored.Add(new KeyValuePair<double, string>(-shared / (double)pairs + lower.Length * 0.001, name));
			}
			scored.Sort((a, b) => a.Key.CompareTo(b.Key));
			return Some(scored.ConvertAll(s => s.Value), 8);
		}

		static bool Has(string text, string part) { return text != null && text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0; }
		static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
	}
}
