using System.Security.Cryptography;
using System.Text;

namespace MinRef.Commands;

/// <summary>
/// What the stubs were last generated from, so the regenerate after every local Release build can
/// stop at once when nothing changed - without evaluating a single project.
///
/// The inputs are files, compared by size and write time: the consumers' Release outputs (rebuilt
/// whenever a source or project file changes), the real assemblies, the keep file, the stubs
/// directory itself, and MinRef. The stamp lives in the temp directory, not the repository: it
/// holds this machine's paths.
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
    private static List<string> Lines(IEnumerable<string> inputs, string stubs) =>
        inputs
            .Concat(Directory.GetFiles(stubs, "*", SearchOption.AllDirectories))
            .Append(typeof(RegenerateStamp).Assembly.Location)
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(file => new FileInfo(file))
            .Select(info => info.Exists ? $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : $"{info.FullName}|missing")
            .ToList();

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
