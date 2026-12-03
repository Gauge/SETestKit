namespace {{pascal}}
{
	/// <summary>
	/// Decisions that need no game: keep them here, pure, so the offline tests can cover them all.
	/// </summary>
	public static class Rules
	{
		public static string Role(bool isServer, bool isDedicated)
		{
			return isDedicated ? "dedicated server" : isServer ? "host" : "client";
		}
	}
}
