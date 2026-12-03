using System;
using System.Collections.Generic;
using System.Text;
using Sandbox.Definitions;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.ObjectBuilders;

namespace SETestKitBridge
{
	/// <summary>
	/// Every saved field of anything, by the name it has in the world file: the game writes a block, entity,
	/// definition or the world settings as XML, and the field is read from that. So a value needs no code here
	/// to be readable, and what a mod saves in its own object builders is included.
	/// </summary>
	public partial class Bridge
	{
		static string Xml(object builder) { return MyAPIGateway.Utilities.SerializeToXML(builder); }

		static object SavedForm(object item)
		{
			var block = item as IMySlimBlock;
			return block != null ? (object)block.GetObjectBuilder() : ((IMyEntity)item).GetObjectBuilder();
		}

		/// <summary>A field's text, or null. Inner names reach nested fields: Inventory/Items.</summary>
		static string Field(string xml, string path)
		{
			foreach (string name in path.Split('/'))
			{
				int start = Open(xml, name, 0);
				if (start < 0)
					return null;
				int bracket = xml.IndexOf('>', start);
				if (xml[bracket - 1] == '/')
					return "";
				string tag = xml.Substring(start + 1, name.Length);
				// The matching close, past any field of the same name inside it.
				int depth = 1, at = bracket + 1;
				while (true)
				{
					int close = xml.IndexOf("</" + tag + ">", at, StringComparison.Ordinal), open = Open(xml, tag, at);
					if (close < 0)
						return null;
					if (open >= 0 && open < close)
					{
						int end = xml.IndexOf('>', open);
						if (xml[end - 1] != '/')
							depth++;
						at = end + 1;
						continue;
					}
					if (--depth == 0)
					{
						xml = xml.Substring(bracket + 1, close - bracket - 1);
						break;
					}
					at = close + 1;
				}
			}
			return Unescape(System.Text.RegularExpressions.Regex.Replace(xml.Trim(), @">\s+<", "><"));
		}

		static int Open(string xml, string name, int from)
		{
			while ((from = xml.IndexOf("<" + name, from, StringComparison.OrdinalIgnoreCase)) >= 0)
			{
				char next = xml[from + 1 + name.Length];
				if (next == '>' || next == ' ' || next == '/')
					return from;
				from++;
			}
			return -1;
		}

		static string Unescape(string text)
		{
			return text.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"").Replace("&apos;", "'").Replace("&amp;", "&");
		}

		/// <summary>The names of the top-level fields.</summary>
		/// <summary>World settings, and the values any of setk's commands can read there.</summary>
		static List<string> WorldNames(string xml)
		{
			List<string> names = FieldNames(xml);
			names.AddRange(values.Keys);
			return names;
		}

		static List<string> FieldNames(string xml)
		{
			var names = new List<string>();
			int depth = 0, at = 0;
			while ((at = xml.IndexOf('<', at)) >= 0 && at + 1 < xml.Length)
			{
				int end = xml.IndexOf('>', at);
				if (end < 0)
					break;
				char first = xml[at + 1];
				if (first == '/') depth--;
				else if (first != '?' && first != '!')
				{
					if (depth == 1)
						names.Add(xml.Substring(at + 1, end - at - 1).Split(' ', '/')[0]);
					if (xml[end - 1] != '/')
						depth++;
				}
				at = end + 1;
			}
			return names;
		}

		/// <summary>
		/// Changes saved fields of a block by building it again from its changed saved form, in place. The only way
		/// to reach state the game offers scripts no setter for; the block gets a new entity id.
		/// </summary>
		static void Rebuild(IMySlimBlock block, Dictionary<string, string> fields)
		{
			IMyCubeGrid grid = block.CubeGrid;
			var builder = block.GetObjectBuilder(true);
			string whole = Xml(new MyObjectBuilder_CubeGrid { CubeBlocks = new List<MyObjectBuilder_CubeBlock> { builder } });
			int start = Open(whole, "MyObjectBuilder_CubeBlock", 0), end = whole.IndexOf("</CubeBlocks>", StringComparison.Ordinal);
			string head = whole.Substring(0, start), xml = whole.Substring(start, end - start), tail = whole.Substring(end);
			foreach (KeyValuePair<string, string> field in fields)
			{
				string value = field.Value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
				int at = Open(xml, field.Key, 0);
				if (at < 0)
					throw new Exception("no saved field '" + field.Key + "' on " + NameOf(block) + "; close to it: " + Close(field.Key, FieldNames(xml)));
				int bracket = xml.IndexOf('>', at);
				string tag = xml.Substring(at + 1, field.Key.Length), written = "<" + tag + ">" + value + "</" + tag + ">";
				int close = xml[bracket - 1] == '/' ? bracket + 1 : xml.IndexOf("</" + tag + ">", bracket, StringComparison.Ordinal) + tag.Length + 3;
				xml = xml.Substring(0, at) + written + xml.Substring(close);
			}
			var changed = MyAPIGateway.Utilities.SerializeFromXML<MyObjectBuilder_CubeGrid>(head + xml + tail).CubeBlocks[0];
			changed.EntityId = 0;
			grid.RemoveBlock(block, true);
			if (grid.AddBlock(changed, false) == null)
				throw new Exception("the game refused the changed block; it is gone");
		}

		/// <summary>def:Type/Subtype, or a block's own definition.</summary>
		static MyDefinitionBase Definition(string name)
		{
			MyDefinitionId id;
			MyDefinitionBase found = null;
			if (MyDefinitionId.TryParse("MyObjectBuilder_" + name.Replace("MyObjectBuilder_", ""), out id))
			{
				foreach (MyDefinitionBase def in MyDefinitionManager.Static.GetAllDefinitions())
					if (def.Id == id)
						found = def;
				found = found ?? OtherDefinition(id);
			}
			if (found != null)
				return found;
			var names = new List<string>();
			foreach (MyDefinitionBase def in MyDefinitionManager.Static.GetAllDefinitions())
				names.Add(Short(def.Id));
			throw new Exception("no definition '" + name + "'; close to it: " + Close(name, names));
		}

		static string DefinitionValue(MyDefinitionBase def, string name)
		{
			object typed = TypedDefinitionValue(def, name);
			if (typed != null)
				return Text_(typed);
			MyObjectBuilder_DefinitionBase builder = def.GetObjectBuilder();
			string xml = Xml(builder), value = Field(xml, name);
			// Definitions write out only some fields and leave the rest at their defaults, which would read as real.
			if (value != null && value == Field(Xml(MyObjectBuilderSerializer.CreateNewObject(builder.TypeId)), name))
				throw new Exception("the game does not report '" + name + "' for " + Short(def.Id) + " (or it is the default, " + (value == "" ? "empty" : value) + "): read it in the .sbc file");
			if (value == null)
				throw new Exception("the game does not report '" + name + "' for " + Short(def.Id) + "; it has " + Some(FieldNames(xml), 40));
			return value;
		}
	}
}
