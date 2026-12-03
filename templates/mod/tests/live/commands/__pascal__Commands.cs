using {{pascal}};
using VRage.Game.Components;
using VRage.Game.ModAPI;

namespace SETestKit
{
	/// <summary>The mod's own setk do commands and values, in the mod only while it is tested: setk how ModCommands.</summary>
	[MySessionComponentDescriptor(MyUpdateOrder.NoUpdate)]
	public class {{pascal}}Commands : ModCommands
	{
		protected override void Register()
		{
			Adds<IMySession>("started", "whether {{name}} has started", world => {{pascal}}Session.Instance.Started);
		}
	}
}
