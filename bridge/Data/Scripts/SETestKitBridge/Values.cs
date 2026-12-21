using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.EntityComponents;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Interfaces;
using Sandbox.ModAPI.Interfaces.Terminal;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRageMath;

namespace SETestKitBridge
{
	/// <summary>
	/// Named values on a grid, block or character, read and set the same way everywhere (get, set, expect,
	/// until). What is not built in here is looked up as a terminal property, so a mod's own are included.
	/// </summary>
	public partial class Bridge
	{
		const string BlockValues = "name type subtype id cell owner integrity built enabled working functional detail data status "
			+ "charge fill input output items volume item:<Type/Subtype> storage:<guid>";
		const string EntityValues = "name id pos speed mass gravity altitude static blocks size owner items item:<Type/Subtype> storage:<guid>";

		static object ReadValue(object item, string name)
		{
			string key = name.ToLowerInvariant(), argument;
			if (item is MyDefinitionBase)
				return DefinitionValue((MyDefinitionBase)item, name);
			foreach (Value value in Registered(name, out argument))
			{
				object found = value.Read == null ? null : value.Read(item, argument);
				if (found != null)
					return found;
			}
			if (item is IMySession)
				return ReadWorld((IMySession)item, name, key);
			var block = item as IMySlimBlock;
			IMyEntity entity = block != null ? block.FatBlock : (IMyEntity)item;

			if (block != null && key.StartsWith("def:"))
				return DefinitionValue(block.BlockDefinition, name.Substring(4));
			if (key.StartsWith("item:"))
				return entity == null ? 0.0 : Amount(entity, Item(name.Substring(5)));
			if (key.StartsWith("storage:"))
			{
				string text;
				return entity != null && entity.Storage != null && entity.Storage.TryGetValue(Guid.Parse(name.Substring(8)), out text) ? text : "none";
			}
			switch (key)
			{
				case "id": return entity == null ? "none" : "#" + entity.EntityId;
				case "items": return entity == null ? "none" : Contents(entity);
			}
			return block != null ? ReadBlock(block, name, key) : ReadEntity(entity, name, key);
		}

		static object ReadEntity(IMyEntity entity, string name, string key)
		{
			var grid = entity as IMyCubeGrid;
			switch (key)
			{
				case "name": return entity.DisplayName;
				case "pos": return Text(entity.WorldMatrix.Translation);
				case "speed": return entity.Physics == null ? 0.0 : (double)entity.Physics.LinearVelocity.Length();
				case "mass":
					float empty, loaded; // a station has no mass to the physics, but its blocks do
					if (grid != null) { ((MyCubeGrid)grid).GetCurrentMass(out empty, out loaded); return (double)loaded; }
					return entity.Physics == null ? 0.0 : (double)entity.Physics.Mass;
				case "gravity": return (double)Gravity(entity.WorldMatrix.Translation).Length();
				case "altitude": return Altitude(entity.WorldMatrix.Translation);
			}
			if (grid != null)
				switch (key)
				{
					case "static": return grid.IsStatic;
					case "size": return grid.GridSizeEnum.ToString();
					case "owner": return grid.BigOwners.Count == 0 ? "0" : grid.BigOwners[0].ToString();
					case "blocks":
						var all = new List<IMySlimBlock>();
						grid.GetBlocks(all);
						return (double)all.Count;
				}
			return Field(Xml(SavedForm(entity)), name) ?? Missing(entity, name, EntityValues);
		}

		static object ReadBlock(IMySlimBlock block, string name, string key)
		{
			IMyCubeBlock fat = block.FatBlock;
			var terminal = fat as IMyTerminalBlock;
			switch (key)
			{
				case "name": return NameOf(block);
				case "type": return TypeOf(block);
				case "subtype": return block.BlockDefinition.Id.SubtypeName;
				case "cell": return block.Min.X + "," + block.Min.Y + "," + block.Min.Z;
				case "integrity": return block.MaxIntegrity > 0 ? 100.0 * (block.BuildIntegrity - block.CurrentDamage) / block.MaxIntegrity : 0.0;
				case "built": return 100.0 * block.BuildLevelRatio;
				case "owner": return fat == null ? "0" : fat.OwnerId.ToString();
				case "working": return fat != null && fat.IsWorking;
				case "functional": return fat == null ? block.BuildLevelRatio >= 1 : fat.IsFunctional;
				case "volume":
					IMyInventory inventory = fat == null ? null : fat.GetInventory(0);
					return inventory == null ? 0.0 : 100.0 * (double)inventory.CurrentVolume / Math.Max(1e-6, (double)inventory.MaxVolume);
				case "input":
					MyResourceSinkComponent sink = fat == null ? null : fat.Components.Get<MyResourceSinkComponent>();
					return sink == null ? 0.0 : (double)sink.CurrentInputByType(MyResourceDistributorComponent.ElectricityId);
				case "output":
					MyResourceSourceComponent source = fat == null ? null : fat.Components.Get<MyResourceSourceComponent>();
					return source == null ? 0.0 : (double)source.CurrentOutputByType(MyResourceDistributorComponent.ElectricityId);
			}
			if (terminal != null)
			{
				switch (key)
				{
					case "data": return terminal.CustomData;
					case "detail":
						terminal.RefreshCustomInfo();
						return (terminal.DetailedInfo + "\n" + terminal.CustomInfo).Trim();
					case "enabled":
						var functional = fat as IMyFunctionalBlock;
						if (functional != null) return functional.Enabled;
						break;
					case "charge":
						var battery = fat as IMyBatteryBlock;
						if (battery != null) return battery.MaxStoredPower > 0 ? 100.0 * battery.CurrentStoredPower / battery.MaxStoredPower : 0.0;
						break;
					case "fill":
						var tank = fat as IMyGasTank;
						if (tank != null) return 100.0 * tank.FilledRatio;
						break;
					case "status":
						var door = fat as IMyDoor;
						if (door != null) return door.Status.ToString();
						var connector = fat as IMyShipConnector;
						if (connector != null) return connector.Status.ToString();
						var piston = fat as IMyPistonBase;
						if (piston != null) return piston.Status + " " + Num(piston.CurrentPosition) + "m";
						var stator = fat as IMyMotorStator;
						if (stator != null) return (stator.IsAttached ? "attached " : "detached ") + Num(stator.Angle * 180 / Math.PI) + "deg";
						break;
				}
				ITerminalProperty property = Property(terminal, name);
				if (property != null)
					switch (property.TypeName)
					{
						case "Boolean": return property.AsBool().GetValue(terminal);
						case "Single": return (double)property.AsFloat().GetValue(terminal);
						case "Color": return property.AsColor().GetValue(terminal).ToString();
						case "Int64": return property.As<long>().GetValue(terminal).ToString();
						case "StringBuilder": return property.As<StringBuilder>().GetValue(terminal).ToString();
						default: throw new Exception("'" + name + "' holds a " + property.TypeName + ", which cannot be read here");
					}
			}
			return Field(Xml(SavedForm(block)), name) ?? Missing(block, name, BlockValues + " " + string.Join(" ", PropertyNames(terminal)));
		}

		static object Missing(object item, string name, string known)
		{
			var names = new List<string>(known.Split(' '));
			names.AddRange(values.Keys);
			names.AddRange(FieldNames(Xml(SavedForm(item))));
			names = new List<string>(new HashSet<string>(names.FindAll(n => !Same(n, name)), StringComparer.OrdinalIgnoreCase));
			throw Terminal.Unknown(TerminalBlockOf(item), "no value '" + name + "' on " + Label(item) + "; close to it: " + Close(name, names) + " (props lists all)");
		}

		static object ReadWorld(IMySession session, string name, string key)
		{
			switch (key)
			{
				case "creative": return session.CreativeMode;
				case "sim": return (double)MyAPIGateway.Physics.SimulationRatio;
				case "mods": return Some(session.Mods.ConvertAll(m => m.Name), 40);
			}
			if (key.StartsWith("var:"))
			{
				object value;
				return MyAPIGateway.Utilities.GetVariable(name.Substring(4), out value) && value != null ? value.ToString() : "none";
			}
			string xml = Xml(session.SessionSettings), text = Field(xml, name);
			if (text == null)
				throw new Mistake("no world setting '" + name + "'; close to it: " + Close(name, WorldNames(xml)));
			return text;
		}

		void SetValue(object item, string name, string value)
		{
			string key = name.ToLowerInvariant(), argument;
			bool serverOnly = false;
			foreach (Value known in Registered(name, out argument))
			{
				if (known.Write == null)
					continue;
				if (!server && !known.FromMod && !known.Local) { serverOnly = true; continue; }
				if (known.Write(item, argument, value))
					return;
			}
			if (!server && (serverOnly || !(item is IMySlimBlock) || key.Contains(":") || key == "fill"))
				throw OnlyServer("set " + name);
			if (item is IMySession)
			{
				if (key.StartsWith("var:")) MyAPIGateway.Utilities.SetVariable(name.Substring(4), value);
				else ChangeSetting(name, value);
				return;
			}
			if (item is MyDefinitionBase)
				throw new Exception("definitions are changed in the mod's .sbc files, then setk sim reload or setk live reload");
			var block = item as IMySlimBlock;
			IMyEntity entity = block != null ? block.FatBlock : (IMyEntity)item;
			if (entity == null)
				throw new Exception(NameOf(block) + " is a plain block: it has nothing to set");

			if (key.StartsWith("storage:"))
			{
				if (entity.Storage == null)
					entity.Storage = new MyModStorageComponent();
				entity.Storage[Guid.Parse(name.Substring(8))] = value;
				return;
			}
			if (key.StartsWith("item:"))
			{
				MyDefinitionId id = Item(name.Substring(5));
				Give(entity, id, Number(value) - Amount(entity, id));
				return;
			}

			var grid = entity as IMyCubeGrid;
			if (block == null)
			{
				if (grid != null && key == "name") grid.CustomName = value;
				else if (grid != null && key == "static")
				{
					if (grid.IsStatic != Bool(value)) grid.IsStatic = Bool(value);
				}
				else if (key == "speed" && entity.Physics != null)
					entity.Physics.LinearVelocity = value.IndexOf(',') < 0 ? (Vector3)entity.WorldMatrix.Forward * (float)Number(value) : (Vector3)Vector(value);
				else throw new Exception("cannot set '" + name + "' here; name, static, speed, item: and storage: can be set");
				return;
			}

			var terminal = entity as IMyTerminalBlock;
			var functional = entity as IMyFunctionalBlock;
			var tank = entity as IMyGasTank;
			if (terminal == null) throw new Exception(NameOf(block) + " has no terminal");
			WithinReach(terminal);
			if (key == "name") terminal.CustomName = value;
			else if (key == "data") terminal.CustomData = value;
			else if (key == "enabled" && functional != null) functional.Enabled = Bool(value);
			else if (key == "fill" && tank != null) tank.ChangeFilledRatio(Number(value) / 100, true);
			else
			{
				ITerminalProperty property = Property(terminal, name);
				if (property == null)
					throw Terminal.Unknown(terminal, "cannot set '" + name + "' on " + NameOf(block) + "; it has " + Some(PropertyNames(terminal), 30));
				switch (property.TypeName)
				{
					case "Boolean": property.AsBool().SetValue(terminal, Bool(value)); break;
					case "Single": property.AsFloat().SetValue(terminal, (float)Number(value)); break;
					case "Int64": property.As<long>().SetValue(terminal, Long(value)); break;
					case "StringBuilder": property.As<StringBuilder>().SetValue(terminal, new StringBuilder(value)); break;
					case "Color": Vector3D c = Vector(value); property.AsColor().SetValue(terminal, new Color((int)c.X, (int)c.Y, (int)c.Z)); break;
					default: throw new Exception("'" + name + "' holds a " + property.TypeName + ", which cannot be set here");
				}
			}
		}

		/// <summary>The game's server ignores what a joined player changes from further away, without a word.</summary>
		void WithinReach(IMyCubeBlock block)
		{
			if (server)
				return;
			IMyCharacter player = MyAPIGateway.Session.Player.Character;
			if (player != null && block.CubeGrid.WorldAABB.Distance(player.GetPosition()) <= 15)
				return;
			foreach (IMyRadioAntenna antenna in block.CubeGrid.GetFatBlocks<IMyRadioAntenna>())
				if (antenna.IsWorking)
					return;
			throw new Exception("the server ignores what a player changes from over 15 m away without an antenna: move client <place>");
		}

		static ITerminalProperty Property(IMyTerminalBlock block, string name)
		{
			var properties = new List<ITerminalProperty>();
			block.GetProperties(properties);
			return properties.Find(p => Same(p.Id, name)) ?? Terminal.All(block).Find(c => Same(c.Id, name)) as ITerminalProperty;
		}

		static List<string> PropertyNames(IMyTerminalBlock block)
		{
			var properties = new List<ITerminalProperty>();
			if (block == null)
				return new List<string>();
			block.GetProperties(properties);
			List<string> names = properties.ConvertAll(p => p.Id);
			foreach (IMyTerminalControl control in Terminal.All(block))
				if (control is ITerminalProperty && !names.Contains(control.Id))
					names.Add(control.Id);
			return names;
		}

		// ---- conditions ----------------------------------------------------------------------------

		/// <summary>name, operator, value: Enabled=false, charge>=50, detail~Stored, count=4. A name alone: it is true.</summary>
		class Condition
		{
			public string Name, Operator, Value, Text;

			public static Condition Parse(string text)
			{
				int at = text.IndexOfAny(new[] { '=', '<', '>', '!', '~' });
				if (at < 0)
					return new Condition { Text = text, Name = text, Operator = "=", Value = "true" };
				if (at == 0)
					throw new Exception("'" + text + "' is not a condition: name=value, also != < <= > >= ~ (contains) and !~");
				char next = at + 1 < text.Length ? text[at + 1] : ' ';
				int length = next == '=' && text[at] != '=' && text[at] != '~' || next == '~' && text[at] == '!' ? 2 : 1;
				int value = at + length + (text[at] == '=' && at + 1 < text.Length && text[at + 1] == '=' ? 1 : 0); // == is =
				return new Condition { Text = text, Name = text.Substring(0, at), Operator = text.Substring(at, length), Value = text.Substring(value) };
			}

			public bool Holds(object actual)
			{
				string text = Text_(actual);
				if (Operator == "~" || Operator == "!~")
					return Contains(text, Value) == (Operator == "~");
				string wanted = Same(Name, "owner") ? ResolveIdentity(Value).ToString() : Value;
				double a, b;
				bool numbers = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out a)
					& double.TryParse(wanted, NumberStyles.Float, CultureInfo.InvariantCulture, out b);
				if (actual is double)
					a = (double)actual;
				// Whole numbers must match exactly: counts, and ids, which a double cannot tell apart.
				double near = a == Math.Floor(a) && b == Math.Floor(b) ? 0 : 1e-3 * Math.Max(1, Math.Abs(b));
				bool equal = Same(text, wanted) || (numbers ? Math.Abs(a) < 1e15 && Math.Abs(a - b) <= near : actual is bool && (bool)actual == Bool(wanted));
				if (Operator == "=") return equal;
				if (Operator == "!=" || Operator == "!") return !equal;
				if (!numbers)
					throw new Exception(Name + " is '" + text + "', not a number");
				return Operator == "<" ? a < b && !equal : Operator == ">" ? a > b && !equal
					: Operator == "<=" ? a < b || equal : a > b || equal;
			}
		}

		/// <summary>Null when every condition holds for everything the target matches; else what was found instead.</summary>
		string Unmet(string text, List<Condition> conditions)
		{
			Target target = Look(text);
			foreach (Condition c in conditions)
			{
				if (Same(c.Name, "exists") || Same(c.Name, "count"))
				{
					object have = Same(c.Name, "count") ? (object)(double)target.Count : target.Count > 0;
					if (!c.Holds(have))
						return c.Name + " is " + Text_(have) + (target.Count == 0 ? " (" + target.Missing + ")" : "");
					continue;
				}
				if (target.Count == 0)
					return target.Missing;
				var wrong = new List<string>();
				foreach (object item in Items(target))
				{
					object have = ReadValue(item, c.Name);
					if (!c.Holds(have))
						wrong.Add(DescribeMismatch(item, c, have) + (target.Count > 1 ? " on " + Label(item) : ""));
				}
				if (wrong.Count > 0)
					return Some(wrong, 4);
			}
			return null;
		}

		string DescribeMismatch(object item, Condition c, object have)
		{
			string key = c.Name.ToLowerInvariant();
			IMyEntity entity = EntityOf(item);
			if (entity != null)
			{
				Vector3D pos = entity.WorldMatrix.Translation;
				if (key.StartsWith("distance:"))
				{
					string place = c.Name.Substring(9);
					Vector3D other = Site(place, 0, false).Translation;
					return c.Name + " is " + Text_(have) + "m (" + Label(item) + " at " + Text(pos) + ", " + place + " at " + Text(other) + ")";
				}
				if (key == "pos" || key == "com")
				{
					Vector3D wanted;
					if (TryVector(c.Value, out wanted))
					{
						Vector3D actual = key == "com" && TryVector(Text_(have), out actual) ? actual : pos;
						return c.Name + " is " + Text_(have) + " (" + Num(Vector3D.Distance(actual, wanted)) + "m from " + c.Value + ")";
					}
				}
				if (key == "speed")
				{
					Vector3D vel = entity.Physics == null ? Vector3D.Zero : (Vector3D)entity.Physics.LinearVelocity;
					return "speed is " + Text_(have) + "m/s (vel " + Text(vel) + " at " + Text(pos) + ")";
				}
				if (key == "angular")
					return "angular is " + Text_(have) + "rad/s (at " + Text(pos) + ")";
				if (key == "altitude" || key == "gravity" || key == "artgravity")
					return c.Name + " is " + Text_(have) + " (at " + Text(pos) + ")";
			}
			return c.Name + " is " + Text_(have);
		}

		static bool TryVector(string text, out Vector3D vec)
		{
			vec = Vector3D.Zero;
			string[] parts = text.Split(',');
			double x, y, z;
			if (parts.Length != 3
				|| !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x)
				|| !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y)
				|| !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out z))
				return false;
			vec = new Vector3D(x, y, z);
			return true;
		}

		static IEnumerable<object> Items(Target target)
		{
			if (target.Blocks != null)
				foreach (IMySlimBlock block in target.Blocks)
					yield return block;
			else if (target.Entity != null || target.Other != null)
				yield return target.Other ?? target.Entity;
		}

		static string Label(object item)
		{
			var block = item as IMySlimBlock;
			return block != null ? NameOf(block) : item is IMyEntity ? ((IMyEntity)item).DisplayName : item is MyDefinitionBase ? Short(((MyDefinitionBase)item).Id) : "world";
		}

		// ---- inventories ---------------------------------------------------------------------------

		static MyDefinitionId Item(string name)
		{
			MyDefinitionId id;
			if (name.IndexOf('/') > 0)
			{
				if (MyDefinitionId.TryParse("MyObjectBuilder_" + name.Replace("MyObjectBuilder_", ""), out id))
				{
					MyPhysicalItemDefinition known;
					if (MyDefinitionManager.Static.TryGetPhysicalItemDefinition(id, out known))
						return id;
				}
			}
			var similar = new List<string>();
			var exact = new List<MyDefinitionId>();
			foreach (MyDefinitionBase def in MyDefinitionManager.Static.GetPhysicalItemDefinitions())
			{
				if (Same(def.Id.SubtypeName, name)) exact.Add(def.Id);
				similar.Add(Short(def.Id));
			}
			if (exact.Count == 1)
				return exact[0];
			throw new Mistake((exact.Count == 0 ? "no item '" : "more than one item '") + name + "'; close to it: " + Close(name, exact.Count > 1 ? exact.ConvertAll(d => Short(d)) : similar));
		}

		static string Short(MyDefinitionId id) { return id.ToString().Replace("MyObjectBuilder_", ""); }

		static double Amount(IMyEntity entity, MyDefinitionId id)
		{
			double total = 0;
			for (int i = 0; i < entity.InventoryCount; i++)
				total += (double)((IMyInventory)entity.GetInventory(i)).GetItemAmount(id);
			return total;
		}

		static string Contents(IMyEntity entity)
		{
			var names = new List<string>();
			for (int i = 0; i < entity.InventoryCount; i++)
				foreach (IMyInventoryItem item in ((IMyInventory)entity.GetInventory(i)).GetItems())
					names.Add(Short(item.Content.GetId()) + "=" + Num((double)item.Amount));
			return names.Count == 0 ? "empty" : Some(names, 20);
		}

		/// <summary>Adds (or, negative, takes) items, in the first inventory that accepts them.</summary>
		static void Give(IMyEntity entity, MyDefinitionId id, double amount)
		{
			var content = MyObjectBuilderSerializer.CreateNewObject(id) as MyObjectBuilder_PhysicalObject;
			if (entity.InventoryCount == 0)
				throw new Exception(entity.DisplayName + " has no inventory");
			double before = Amount(entity, id);
			for (int i = 0; i < entity.InventoryCount; i++)
			{
				double left = amount - (Amount(entity, id) - before);
				if (Math.Abs(left) < 1e-6)
					return;
				var inventory = (IMyInventory)entity.GetInventory(i);
				if (left > 0) inventory.AddItems((MyFixedPoint)left, content);
				else inventory.RemoveItemsOfType((MyFixedPoint)(-left), content);
			}
			double moved = Amount(entity, id) - before;
			if (Math.Abs(moved - amount) > 1e-3 * Math.Max(1, Math.Abs(amount)))
				throw new Exception("only " + Num(moved) + " of " + Num(amount) + " " + Short(id) + " fitted or was there");
		}

		// ---- text and numbers ----------------------------------------------------------------------

		static string Text_(object value)
		{
			return value is bool ? ((bool)value ? "true" : "false") : value is double ? Num((double)value) : value is float ? Num((float)value) : value == null ? "none" : value.ToString();
		}

		static string Text(Vector3D v) { return Num(v.X) + "," + Num(v.Y) + "," + Num(v.Z); }

		static bool Bool(string text)
		{
			if (Same(text, "true") || Same(text, "on") || Same(text, "yes") || text == "1") return true;
			if (Same(text, "false") || Same(text, "off") || Same(text, "no") || text == "0") return false;
			throw new Exception("'" + text + "' is not true or false");
		}

		static Vector3D Vector(string text)
		{
			string[] parts = text.Split(',');
			if (parts.Length != 3)
				throw new Exception("'" + text + "' is not x,y,z");
			return new Vector3D(Number(parts[0]), Number(parts[1]), Number(parts[2]));
		}
	}
}
