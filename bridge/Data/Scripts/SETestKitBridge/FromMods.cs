using System;
using System.Collections.Generic;
using Sandbox.ModAPI;

namespace SETestKitBridge
{
	/// <summary>Commands and values a mod under test adds itself: ModCommands.cs is the other end.</summary>
	public partial class Bridge
	{
		const long Channel = 5369732112;

		void ListenToMods() { MyAPIGateway.Utilities.RegisterMessageHandler(Channel, FromMod); }

		protected override void UnloadData() { MyAPIGateway.Utilities.UnregisterMessageHandler(Channel, FromMod); }

		void FromMod(object message)
		{
			var parts = (object[])message;
			var name = (string)parts[0];
			var run = parts[2] as Func<List<string>, string>;
			if (run == null)
			{
				var read = (Func<object, object>)parts[1];
				var write = (Func<object, string, bool>)parts[2];
				Adds(name, "", (item, argument) => read(item), (item, argument, text) => write(item, text));
				values[name][values[name].Count - 1].FromMod = true;
				return;
			}
			if (commands.ContainsKey(name))
				run = words => { throw new Exception("the mod's command '" + name + "' has the name of one of setk's own: rename it"); };
			On(name, (string)parts[1], "", args =>
			{
				string answer = run(args.Words);
				if (answer != null)
					Say(answer);
			});
		}
	}
}
