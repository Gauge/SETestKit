namespace SETestKit.TorchPlugin.Library
{
    /// <summary>Found only beside the plugin, as Torch finds a plugin's own libraries.</summary>
    public static class Beside
    {
        public static string Name => "beside";

        /// <summary>A patch with a __field_ parameter, for a plugin that loads this library itself (!setk fields).</summary>
        public static void Suffix(ref int __result, int __field_own) => __result += __field_own * 100;
    }
}
