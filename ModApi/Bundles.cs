using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace Sanctuary.ModApi
{
    /// One of a mod's AssetBundle folders: Gamedata\&lt;Namespace&gt;\&lt;Platform&gt;
    /// inside the mod, laid out exactly as the game's own
    /// Sanctuary_Data\Gamedata\Sanctuary\Windows and as the modding tools
    /// build it (the manifest file named after the platform folder, a
    /// hash.bin, and the .bundle files).
    public sealed class BundleFolder
    {
        /// The folder the bundles were built for: every bundle name in the
        /// manifest starts with "&lt;namespace&gt;/" (lower case), and the game
        /// skips bundles that don't.
        public string Namespace { get; internal set; }
        /// Full path of the platform folder (...\Gamedata\Dycom\Windows).
        public string Path { get; internal set; }
    }

    /// Gameplay mods' art since game build 26880003: Unity AssetBundles in
    /// the mod's own Gamedata\ folder.
    ///
    /// The game already loads mod bundles, from every folder of its own
    /// Sanctuary_Data\Gamedata, into every match, and counts them in the Lua
    /// hash the lobby compares at join. A mod installed there is in every
    /// match and stops its player joining unmodded lobbies. A mod's
    /// Gamedata\ in SanctuaryMods instead joins the game's list
    /// (AssetBundleLoader.GetModBundleFolders) only while the mod is applied,
    /// so like its Lua it is in exactly the matches that picked it, and every
    /// player in such a match has the same list.
    ///
    /// This class names no game type, so the catalog can use it whatever the
    /// game's build; the hooks are in <see cref="BundleHooks"/>.
    public static class Bundles
    {
        internal const string Folder = "Gamedata";

        /// The platform folder the game reads: AssetBundleLoader.Platform.
        internal static string Platform =>
            Application.platform == RuntimePlatform.LinuxPlayer || Application.platform == RuntimePlatform.LinuxEditor
                ? "Linux" : "Windows";

        /// A mod's bundle folders for this platform, by namespace, and what's
        /// wrong with any it has to leave out.
        internal static List<BundleFolder> Find(string modFolder, List<string> problems)
        {
            var result = new List<BundleFolder>();
            var root = System.IO.Path.Combine(modFolder, Folder);
            if (!Directory.Exists(root)) return result;
            var platform = Platform;
            foreach (var dir in Directory.GetDirectories(root).OrderBy(d => d, StringComparer.Ordinal))
            {
                var ns = System.IO.Path.GetFileName(dir);
                var where = $"{Folder}\\{ns}";
                if (string.Equals(ns, "Sanctuary", StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"{where} has the name of the game's own content; left out. Build the bundles under a name of your own");
                    continue;
                }
                var path = System.IO.Path.Combine(dir, platform);
                if (!Directory.Exists(path))
                {
                    var others = Directory.GetDirectories(dir).Select(System.IO.Path.GetFileName).ToList();
                    problems.Add(others.Count > 0
                        ? $"{where} has bundles for {string.Join(", ", others)} only, not {platform}; that art is missing here"
                        : $"{where} has no {platform} folder; left out");
                    continue;
                }
                // Without its manifest the game skips the folder anyway. (A
                // hash.bin is optional: the game's own folder has none.)
                if (!File.Exists(System.IO.Path.Combine(path, platform)))
                {
                    problems.Add($"{where}\\{platform} needs the manifest file '{platform}' the bundle build writes beside the .bundle files; left out");
                    continue;
                }
                if (Directory.Exists(System.IO.Path.Combine(GameGamedata, ns)))
                {
                    problems.Add($"{where} is also installed in the game's Sanctuary_Data\\Gamedata\\{ns}, which the game loads into every match: " +
                                 "delete that copy, or this mod's own is left out");
                    continue;
                }
                result.Add(new BundleFolder { Namespace = ns, Path = path });
            }
            if (result.Count == 0 && problems.Count == 0 && Directory.GetFiles(root, "*.bundle", SearchOption.AllDirectories).Length > 0)
                problems.Add($"{Folder}\\ has .bundle files but no {Folder}\\<name>\\{platform}\\ folder; they are ignored");
            return result;
        }

        /// The game's own Gamedata folder (Data.DataPath + "Gamedata").
        internal static string GameGamedata => System.IO.Path.Combine(Application.dataPath, Folder);

        /// The files of a mod's bundle folders, for its content hash: every
        /// file, as players with different bundles must not start together.
        internal static IEnumerable<string> Files(ModInfo mod) =>
            mod.Bundles.SelectMany(b => Directory.EnumerateFiles(b.Path, "*", SearchOption.AllDirectories)
                .OrderBy(f => f.ToLowerInvariant(), StringComparer.Ordinal));

        /// The bundle folders to add to the game's, in pick order, leaving
        /// out a namespace the game or an earlier mod already has (the game
        /// would skip that folder with an error).
        internal static List<string> ForApplied(IEnumerable<string> gameFolders)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Sanctuary" };
            foreach (var f in gameFolders) seen.Add(System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(f.TrimEnd('\\', '/'))));
            foreach (var mod in Overlay.Applied)
            {
                foreach (var b in mod.Bundles)
                {
                    if (!seen.Add(b.Namespace))
                    {
                        WarnOnce($"'{mod.Name}' has bundles named {b.Namespace}, like another mod or the game's Gamedata; left out.");
                        continue;
                    }
                    if (Directory.Exists(b.Path)) result.Add(b.Path);
                }
            }
            return result;
        }

        private static readonly HashSet<string> Warned = new HashSet<string>(StringComparer.Ordinal);

        internal static void WarnOnce(string message)
        {
            if (Warned.Add(message)) ModApiPlugin.Log?.LogWarning(message);
        }
    }
}
