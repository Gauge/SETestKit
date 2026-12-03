using Sandbox.ModAPI;
using VRage.Game.Components;
using VRage.Utils;

namespace {{pascal}}
{
	/// <summary>The mod's entry point: one per world, on every machine.</summary>
	[MySessionComponentDescriptor(MyUpdateOrder.NoUpdate)]
	public class {{pascal}}Session : MySessionComponentBase
	{
		public static {{pascal}}Session Instance { get; private set; }
		public bool Started { get; private set; }

		public override void LoadData()
		{
			Instance = this;
			Started = true;
			MyLog.Default.WriteLineAndConsole("[{{name}}] loaded on the " + Rules.Role(MyAPIGateway.Session.IsServer, MyAPIGateway.Utilities.IsDedicated));
		}

		protected override void UnloadData()
		{
			Instance = null;
		}
	}
}
