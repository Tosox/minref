using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace MinRef.Projects;

/// <summary>
/// The edits init makes to a repository - one import per project, and .gitignore lines - and how
/// MinRef writes its generated files.
/// </summary>
internal static class RepositoryFiles
{
    private const string GitignoreHeader = "# Real reference assemblies - builds without them use Stubs/ (MinRef)";

    private static readonly string[] CompanionExtensions = [".xml", ".pdb", ".mdb"];

    /// <summary>
    /// Writes only what differs. MSBuild counts MinRef.props as a compile input of every consumer:
    /// rewritten unchanged, each Release build would recompile and trigger the next regenerate.
    /// </summary>
    public static void WriteIfChanged(string path, byte[] content)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(content)) return;
        File.WriteAllBytes(path, content);
    }

    public static void WriteIfChanged(string path, string text) =>
        WriteIfChanged(path, new UTF8Encoding(false).GetBytes(text));

    public static void WriteIfChanged(string path, IEnumerable<string> lines) =>
        WriteIfChanged(path, string.Concat(lines.Select(l => l + Environment.NewLine)));

    /// <summary>Adds the import before &lt;/Project&gt; and saves; false if the project already has it.</summary>
    public static bool AddImport(string project, string props)
    {
        var document = XDocument.Load(project, LoadOptions.PreserveWhitespace);
        var root = document.Root ?? throw new InvalidOperationException($"{project} has no root element");

        var imported = root.Elements().Any(e => e.Name.LocalName == "Import" &&
            ((string?)e.Attribute("Project") ?? "").EndsWith(PropsWriter.FileName, StringComparison.OrdinalIgnoreCase));
        if (imported) return false;

        var newline = root.ToString().Contains("\r\n") ? "\r\n" : "\n";
        var import = new XElement(root.Name.Namespace + "Import",
            new XAttribute("Project", Path.GetRelativePath(Path.GetDirectoryName(project)!, props)));
        XNode[] nodes = [new XText(newline + newline + "  "), import];

        // Before the whitespace that precedes </Project>, so the closing tag keeps its own line.
        if (root.LastNode is XText last && string.IsNullOrWhiteSpace(last.Value)) last.AddBeforeSelf(nodes);
        else root.Add(nodes[0], nodes[1], new XText(newline));

        Save(project, document);
        return true;
    }

    /// <summary>Byte for byte what was there except the edit: same BOM, declaration and line endings.</summary>
    private static void Save(string path, XDocument document)
    {
        var bom = File.ReadAllBytes(path).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF });
        var settings = new XmlWriterSettings
        {
            OmitXmlDeclaration = document.Declaration == null,
            Encoding = new UTF8Encoding(bom),
            NewLineHandling = NewLineHandling.None,
        };

        using var writer = XmlWriter.Create(path, settings);
        document.Save(writer);
    }

    /// <summary>
    /// What to stop committing: a directory of real assemblies inside the repository as a whole,
    /// but only when it holds nothing else (a DLL's .xml or .pdb aside) - otherwise just the files,
    /// so that sources, other references or shipped files beside them stay tracked.
    /// </summary>
    public static IEnumerable<string> IgnoredPaths(string root, IEnumerable<string> files)
    {
        var untracked = new HashSet<string>(files.Where(f => IsInside(f, root)).Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);

        foreach (var group in untracked.GroupBy(f => Path.GetDirectoryName(f)!, StringComparer.OrdinalIgnoreCase))
        {
            var directory = group.Key;
            var mixed = SamePath(directory, root) ||
                Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                    .Any(f => !untracked.Contains(f) && !IsCompanion(f, untracked));

            if (!mixed) yield return "/" + Relative(root, directory) + "/";
            else
                foreach (var file in group.Order(StringComparer.OrdinalIgnoreCase))
                    yield return "/" + Relative(root, file);
        }
    }

    /// <summary>Foo.xml, Foo.pdb beside an untracked Foo.dll: documentation and symbols of the same assembly.</summary>
    private static bool IsCompanion(string file, HashSet<string> untracked) =>
        CompanionExtensions.Contains(Path.GetExtension(file).ToLowerInvariant()) &&
        (untracked.Contains(Path.ChangeExtension(file, ".dll")) || untracked.Contains(Path.ChangeExtension(file, ".exe")));

    /// <summary>
    /// Rewrites MinRef's block in .gitignore - its header and the lines under it, up to a blank
    /// line - so a rerun of init takes back what an earlier run ignored. Lines outside the block
    /// are the user's and never touched; a path already ignored there is not repeated.
    /// </summary>
    public static void SetGitignoreBlock(string path, IReadOnlyCollection<string> lines)
    {
        var text = File.Exists(path) ? File.ReadAllText(path) : "";
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var all = text.Length == 0 ? [] : text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (all.Count > 0 && all[^1].Length == 0) all.RemoveAt(all.Count - 1);

        // Take out the old block, remembering where it was.
        var start = all.FindIndex(l => l.Trim() == GitignoreHeader);
        List<string> old = [];
        if (start >= 0)
        {
            var end = start + 1;
            while (end < all.Count && all[end].Trim().Length > 0) end++;
            old = all.GetRange(start + 1, end - start - 1);
            all.RemoveRange(start, end - start);
        }
        else
        {
            start = all.Count;
            if (start > 0 && all[start - 1].Trim().Length > 0) { all.Add(""); start++; }
        }

        var theirs = all.Select(l => l.Trim()).ToHashSet();
        var block = lines.Where(l => !theirs.Contains(l)).Distinct().ToList();
        if (block.Count > 0) all.InsertRange(start, [GitignoreHeader, .. block]);

        // A block taken out entirely takes the blank line it was set apart with.
        else if (old.Count > 0 && start == all.Count && start > 0 && all[start - 1].Trim().Length == 0) all.RemoveAt(start - 1);

        WriteIfChanged(path, string.Concat(all.Select(l => l + newline)));

        foreach (var line in block.Except(old)) Console.WriteLine($"gitignored {line}");
        foreach (var line in old.Except(block)) Console.WriteLine($"no longer gitignored {line}");
    }

    public static bool IsInside(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar) && !Path.IsPathRooted(relative);
    }

    public static bool IsBuildOutput(string root, string path) =>
        Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)
            .Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase) || part.Equals("obj", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The git submodule - or nested repository - a path lies in below <paramref name="root"/>, or
    /// null. Its files belong to another repository: an edit there cannot be committed here.
    /// </summary>
    public static string? SubmoduleOf(string root, string path)
    {
        for (var d = Directory.GetParent(Path.GetFullPath(path)); d != null && IsInside(d.FullName, root); d = d.Parent)
        {
            if (SamePath(d.FullName, root)) return null;
            if (HasGit(d.FullName)) return d.FullName;
        }
        return null;
    }

    /// <summary>The nearest directory above the stubs with a .git, else the one holding them.</summary>
    public static string RepositoryRoot(string stubs)
    {
        var parent = Directory.GetParent(stubs) ?? throw new InvalidOperationException($"{stubs} has no parent directory");

        for (var d = parent; d != null; d = d.Parent)
            if (HasGit(d.FullName)) return d.FullName;

        return parent.FullName;
    }

    /// <summary><paramref name="path"/> relative to <paramref name="from"/>, with forward slashes.</summary>
    public static string Relative(string from, string path) =>
        Path.GetRelativePath(from, Path.GetFullPath(path)).Replace('\\', '/');

    /// <summary>A .git directory, or the .git file a submodule or worktree has.</summary>
    private static bool HasGit(string directory) =>
        Directory.Exists(Path.Combine(directory, ".git")) || File.Exists(Path.Combine(directory, ".git"));

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),
                      StringComparison.OrdinalIgnoreCase);
}
