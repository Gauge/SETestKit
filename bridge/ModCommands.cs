using System;
using System.Collections.Generic;
using Sandbox.ModAPI;
using VRage.Game.Components;
using VRage.Game.ModAPI;

namespace SETestKit
{
	/// <summary>
	/// A mod's own setk do commands and values. setk compiles every .cs file in tests/live/commands into the mod for a
	/// live run, with this file, so they can use the mod's internal members; they are taken out again when the game
	/// stops. C# 6, whitelisted API only. Give the subclass [MySessionComponentDescriptor(MyUpdateOrder.NoUpdate)].
	///
	///   protected override void Register()
	///   {
	///       Adds&lt;IMyTerminalBlock&gt;("shots", "how many shots the turret has left", block => Turret.Of(block).Shots);
	///       On("fill", "fill &lt;count&gt;", "loads every turret", words => { Turret.FillAll(int.Parse(words[0])); return null; });
	///   }
	///
	/// then: setk do "expect base/Turret shots=3 within=5". Throw an exception to fail: its message is what the caller reads.
	/// </summary>
	public abstract class ModCommands : MySessionComponentBase
	{
		public const long Channel = 5369732112;

		protected abstract void Register();

		/// <summary>A command. It gets the words after the verb and returns what to print, or null.</summary>
		protected void On(string verb, string usage, string explanation, Func<List<string>, string> run)
		{
			MyAPIGateway.Utilities.SendModMessage(Channel, new object[] { verb, usage, run });
		}

		/// <summary>A value for get, expect, until and set, on blocks, grids, characters or the IMySession that are a T.</summary>
		protected void Adds<T>(string name, string explanation, Func<T, object> read, Action<T, string> write = null) where T : class
		{
			Func<object, object> reads = item => { T found = As<T>(item); return found == null ? null : read(found); };
			Func<object, string, bool> writes = (item, text) =>
			{
				T found = As<T>(item);
				if (found == null || write == null)
					return false;
				write(found, text);
				return true;
			};
			MyAPIGateway.Utilities.SendModMessage(Channel, new object[] { name, reads, writes });
		}

		static T As<T>(object item) where T : class
		{
			var slim = item as IMySlimBlock;
			return item as T ?? (slim == null ? null : slim.FatBlock as T);
		}

		// Every mod has loaded by now, the bridge included.
		public override void BeforeStart() { Register(); }
	}
}
