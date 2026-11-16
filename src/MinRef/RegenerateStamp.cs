using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace MinRef
{
    /// <summary>
    /// What the stubs were last generated from, so the regenerate that follows every local Release build
    /// can stop at once when nothing changed. It ran in full every time: an unchanged two-project build
    /// took 12 s instead of 1, most of it MSBuild re-evaluating the projects - so this check needs none.
    ///
    /// The inputs are files, compared by size and write time: the consumers' Release outputs (rewritten
    /// whenever a source or project file changes - CoreCompile tracks every imported project), the real
    /// assemblies, the keep files, the stubs directory itself, and MinRef. The stamp lives in the temp
    /// directory, not the repository: it holds this machine's paths.
    /// </summary>
    internal static class RegenerateStamp
    {
        public static bool IsCurrent(string stubs)
        {
            var path = StampPath(stubs);
            if (!File.Exists(path)) return false;

            var recorded = File.ReadAllLines(path);
            return recorded.Length > 0 && recorded.SequenceEqual(Lines(recorded.Select(l => l.Split('|')[0]), stubs));
        }

        public static void Record(string stubs, IEnumerable<string> inputs) =>
            File.WriteAllLines(StampPath(stubs), Lines(inputs, stubs));

        /// <summary>One line per input - path, size, write time - the stubs directory's own files included.</summary>
        private static List<string> Lines(IEnumerable<string> inputs, string stubs)
        {
            var files = inputs
                .Concat(Directory.GetFiles(stubs, "*", SearchOption.AllDirectories))
                .Append(typeof(RegenerateStamp).Assembly.Location)
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

            return files.Select(f =>
            {
                var info = new FileInfo(f);
                return info.Exists ? $"{f}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : $"{f}|missing";
            }).ToList();
        }

        /// <summary>A short name for one stubs directory, the same from any process.</summary>
        public static string Key(string stubs) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(stubs).ToUpperInvariant())), 0, 8);

        private static string StampPath(string stubs)
        {
            var directory = Path.Combine(Path.GetTempPath(), "minref");
            Directory.CreateDirectory(directory);
            return Path.Combine(directory, Key(stubs) + ".stamp");
        }
    }
}
