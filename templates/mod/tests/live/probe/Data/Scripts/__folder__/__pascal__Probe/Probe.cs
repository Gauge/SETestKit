using System.Collections.Generic;
using Sandbox.ModAPI;
using SETestKit.Probe;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.ModAPI;

namespace {{pascal}}.LiveTest
{
	/// <summary>
	/// The in-game test (setk live e2e). Deployed into the mod's own script folder (setk.ini
	/// [probe] mode=inject), so it can read the mod's internals; never shipped. Steps run at
	/// simulation ticks (60 a second); see SETestKit's probe/ProbeBase.cs.
	/// </summary>
	[MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
	public class Probe : ProbeBase
	{
		protected override string Tag { get { return "{{pascal}}Probe"; } }

		protected override void Schedule()
		{
			At(60, () => Require({{pascal}}Session.Instance != null && {{pascal}}Session.Instance.Started, "the session component loaded"));
			At(120, () =>
			{
				var found = new HashSet<IMyEntity>();
				MyAPIGateway.Entities.GetEntities(found, e => e is IMyCubeGrid && e.DisplayName == "TestRig");
				Check(found.Count == 1, "the test world has its TestRig grid (tests/live/grids.py)");
				Ready("rig");
			});
		}
	}
}
