using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace SETestKit.Testing
{
    /// <summary>
    /// Where the mod and the game are, as the test build resolved them (SETestKit.props writes them
    /// into the test assembly as AssemblyMetadata "SetkModRoot" and "SetkGameBin").
    /// </summary>
    public static class ModPaths
    {
        static string Metadata(string key)
        {
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                foreach (var m in a.GetCustomAttributes<AssemblyMetadataAttribute>())
                    if (m.Key == key && !string.IsNullOrEmpty(m.Value))
                        return m.Value;
            }
            throw new InvalidOperationException($"no {key}: is the test project importing SETestKit.props, with a setk.ini above it?");
        }

        /// <summary>The mod repository: the folder with setk.ini.</summary>
        public static string ModRoot => Path.GetFullPath(Metadata("SetkModRoot"));
        /// <summary>The game's Bin64.</summary>
        public static string GameBin => Path.GetFullPath(Metadata("SetkGameBin"));
        /// <summary>The game's Content folder (vanilla definitions, models, textures, localisation).</summary>
        public static string GameContent => Path.GetFullPath(Path.Combine(GameBin, "..", "Content"));

        public static string Mod(params string[] parts) => Path.Combine(new[] { ModRoot }.Concat(parts).ToArray());

        /// <summary>
        /// What ships at the mod's root: Content/ in an MDK2 project, the repository itself in a plain mod.
        /// </summary>
        public static string ContentRoot =>
            Directory.Exists(Mod("Content")) ? Mod("Content")
            : Directory.EnumerateDirectories(ModRoot).FirstOrDefault(d => string.Equals(Path.GetFileName(d), "Content", StringComparison.OrdinalIgnoreCase)) ?? ModRoot;
        public static string Content(params string[] parts) => Path.Combine(new[] { ContentRoot }.Concat(parts).ToArray());

        /// <summary>
        /// A path in the mod's content or the game's, matched without regard to case as the game does,
        /// or null. Use it to check that every model, icon and texture a definition names exists.
        /// </summary>
        public static string FindAsset(string relative)
        {
            foreach (var root in new[] { ContentRoot, GameContent })
            {
                string dir = root;
                foreach (var part in relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    string next = Directory.Exists(dir)
                        ? Directory.EnumerateFileSystemEntries(dir).FirstOrDefault(e => string.Equals(Path.GetFileName(e), part, StringComparison.OrdinalIgnoreCase))
                        : null;
                    if (next == null) { dir = null; break; }
                    dir = next;
                }
                if (dir != null && File.Exists(dir))
                    return dir;
            }
            return null;
        }
    }
}
