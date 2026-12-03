using System.Xml;
using HarmonyLib;
using VRage;

namespace SETestKit.Testing
{
    /// <summary>Game methods replaced because they need Windows or the .NET Framework.</summary>
    internal static class Patches
    {
        internal static void Apply()
        {
            new Harmony("SETestKit").PatchAll(typeof(Patches).Assembly);
        }

        /// <summary>.NET 9 refuses the attribute name "xsi:type" in one piece.</summary>
        [HarmonyPatch(typeof(CustomRootWriter), "Init")]
        static class XmlType
        {
            static bool Prefix(CustomRootWriter __instance, string customRootType, XmlWriter target)
            {
                __instance.m_target = target;
                __instance.m_customRootType = customRootType;
                __instance.m_currentDepth = 0;
                target.WriteAttributeString("type", "http://www.w3.org/2001/XMLSchema-instance", customRootType);
                return false;
            }
        }
    }
}
