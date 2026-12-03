using System.IO;
using System.IO.Compression;
using System.Xml;
using System.Xml.Serialization;
using HarmonyLib;
using Sandbox.Game.SessionComponents;

namespace SETestKit.Testing
{
    /// <summary>Methods replaced because they need Windows or behave as they did in the .NET Framework.</summary>
    internal static class Patches
    {
        internal static void Apply()
        {
            new Harmony("SETestKit").PatchAll(typeof(Patches).Assembly);
        }

        /// <summary>.NET refuses characters and names that the game writes: the .NET Framework did not check them.</summary>
        [HarmonyPatch(typeof(XmlSerializer), "Serialize", typeof(TextWriter), typeof(object))]
        static class ToText
        {
            static bool Prefix(XmlSerializer __instance, TextWriter textWriter, object o) { return Write(__instance, new XmlTextWriter(textWriter), o); }
        }

        [HarmonyPatch(typeof(XmlSerializer), "Serialize", typeof(Stream), typeof(object))]
        static class ToStream
        {
            static bool Prefix(XmlSerializer __instance, Stream stream, object o) { return Write(__instance, new XmlTextWriter(stream, null), o); }
        }

        static bool Write(XmlSerializer serializer, XmlTextWriter writer, object o)
        {
            writer.Formatting = Formatting.Indented;
            writer.Indentation = 2;
            serializer.Serialize(writer, o);
            writer.Flush();
            return false;
        }

        /// <summary>The game's picture decoder relies on reads that return all they were asked for.</summary>
        [HarmonyPatch("SixLabors.ImageSharp.Formats.Png.Zlib.ZlibInflateStream", "InitializeInflateStream")]
        static class Pictures
        {
            static void Postfix(Stream __instance, ref DeflateStream ___compressedStream)
            {
                if (___compressedStream != null)
                    ___compressedStream = new Whole(__instance);
            }

            sealed class Whole : DeflateStream
            {
                internal Whole(Stream from) : base(from, CompressionMode.Decompress, true) { }

                public override int Read(byte[] into, int at, int count)
                {
                    int total = 0, read;
                    while (total < count && (read = base.Read(into, at + total, count - total)) > 0)
                        total += read;
                    return total;
                }
            }
        }

        /// <summary>Mods draw their own pictures, which nobody sees, as they do in the game.</summary>
        [HarmonyPatch(typeof(MySessionComponentGeneratedTextures), "IsSupported", MethodType.Getter)]
        static class Textures
        {
            static bool Prefix(ref bool __result) { __result = true; return false; }
        }
    }
}
