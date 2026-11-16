using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace MinRef
{
    /// <summary>
    /// The edits init makes to a repository - one import per project, and .gitignore lines - and how
    /// MinRef writes its generated files.
    /// </summary>
    internal static class RepositoryFiles
    {
        // ----- generated files -----

        /// <summary>
        /// Writes only what differs. MinRef.props is imported by every consumer, so MSBuild counts it as a
        /// compile input: rewritten unchanged by each regenerate, it made every Release build recompile,
        /// which triggered the next regenerate - a loop that never settled (12 s for an unchanged build).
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

        // ----- the import -----

        /// <summary>Adds the import before &lt;/Project&gt; and saves; false if the project already has it.</summary>
        public static bool AddImport(string project, string props)
        {
            var document = XDocument.Load(project, LoadOptions.PreserveWhitespace);
            var root = document.Root;

            var imported = root.Elements().Any(e => e.Name.LocalName == "Import" &&
                ((string)e.Attribute("Project") ?? "").EndsWith(Program.PropsFile, StringComparison.OrdinalIgnoreCase));
            if (imported) return false;

            var newline = root.ToString().Contains("\r\n") ? "\r\n" : "\n";
            var import = new XElement(root.Name.Namespace + "Import",
                new XAttribute("Project", Path.GetRelativePath(Path.GetDirectoryName(project), props)));
            var nodes = new XNode[] { new XText(newline + newline + "  "), import };

            // Before the whitespace that precedes </Project>, so the closing tag keeps its own line.
            if (root.LastNode is XText last && string.IsNullOrWhiteSpace(last.Value)) last.AddBeforeSelf(nodes);
            else root.Add(nodes.Concat(new[] { new XText(newline) }));

            Save(project, document);
            return true;
        }

        /// <summary>Byte-for-byte what was there except the edit: same BOM, declaration and line endings.</summary>
        private static void Save(string path, XDocument document)
        {
            var bom = File.ReadAllBytes(path).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF });
            var settings = new XmlWriterSettings
            {
                OmitXmlDeclaration = document.Declaration == null,
                Encoding = new UTF8Encoding(bom),
                NewLineHandling = NewLineHandling.None
            };

            using (var writer = XmlWriter.Create(path, settings)) document.Save(writer);
        }

        // ----- .gitignore -----

        /// <summary>
        /// What to stop committing: a directory of real assemblies inside the repository as a whole - but
        /// only when it holds nothing else (a DLL's .xml or .pdb aside), else just the files. A whole
        /// directory once took along a reference that is not stubbed (System.Net.Http in NeoModLoader) and
        /// files only embedded; a project or sources beside the DLLs are the obvious case.
        /// </summary>
        public static IEnumerable<string> IgnoredPaths(string root, IEnumerable<string> files)
        {
            var untracked = new HashSet<string>(files.Where(f => IsInside(f, root)).Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);

            foreach (var group in untracked.GroupBy(Path.GetDirectoryName, StringComparer.OrdinalIgnoreCase))
            {
                var directory = group.Key;

                var isRoot = string.Equals(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar),
                                           root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
                var mixed = isRoot || Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                    .Any(f => !untracked.Contains(f) && !IsCompanion(f, untracked));

                var paths = mixed ? group.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).AsEnumerable() : new[] { directory };
                foreach (var path in paths)
                    yield return "/" + Relative(root, path) + (mixed ? "" : "/");
            }
        }

        /// <summary>Foo.xml, Foo.pdb beside an untracked Foo.dll: documentation and symbols of the same assembly.</summary>
        private static bool IsCompanion(string file, HashSet<string> untracked) =>
            new[] { ".xml", ".pdb", ".mdb" }.Contains(Path.GetExtension(file).ToLowerInvariant()) &&
            (untracked.Contains(Path.ChangeExtension(file, ".dll")) || untracked.Contains(Path.ChangeExtension(file, ".exe")));

        private const string GitignoreHeader = "# Real reference assemblies - builds without them use Stubs/ (MinRef)";

        /// <summary>
        /// MinRef's block in .gitignore - its header and the lines under it, up to a blank line - written
        /// whole, so a rerun of init (with --exclude, say) takes back what an earlier run ignored. Lines
        /// outside it are the user's and never touched; one already ignored there is not repeated.
        /// </summary>
        public static void SetGitignoreBlock(string path, IReadOnlyCollection<string> lines)
        {
            var text = File.Exists(path) ? File.ReadAllText(path) : "";
            var newline = text.Contains("\r\n") ? "\r\n" : "\n";
            var all = text.Length == 0 ? new List<string>() : text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            if (all.Count > 0 && all[all.Count - 1].Length == 0) all.RemoveAt(all.Count - 1);

            // Take out the old block, remembering where it was.
            var start = all.FindIndex(l => l.Trim() == GitignoreHeader);
            var old = new List<string>();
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

            var theirs = new HashSet<string>(all.Select(l => l.Trim()));
            var block = lines.Where(l => !theirs.Contains(l)).Distinct().ToList();
            if (block.Count > 0) all.InsertRange(start, new[] { GitignoreHeader }.Concat(block));

            // A block taken out entirely takes the blank line it was set apart with.
            else if (old.Count > 0 && start == all.Count && start > 0 && all[start - 1].Trim().Length == 0) all.RemoveAt(start - 1);

            WriteIfChanged(path, string.Concat(all.Select(l => l + newline)));

            foreach (var line in block.Except(old)) Console.WriteLine($"gitignored {line}");
            foreach (var line in old.Except(block)) Console.WriteLine($"no longer gitignored {line}");
        }

        // ----- paths -----

        public static bool IsInside(string path, string directory)
        {
            var relative = Path.GetRelativePath(directory, path);
            return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar) && !Path.IsPathRooted(relative);
        }

        public static bool IsBuildOutput(string root, string path) =>
            Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)
                .Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase) || part.Equals("obj", StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// The git submodule - or nested repository - a path lies in below <paramref name="root"/>, or null. Its
        /// files belong to another repository: an edit there cannot be committed here (Artisan's PunishLib).
        /// </summary>
        public static string SubmoduleOf(string root, string path)
        {
            var top = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            for (var d = Directory.GetParent(Path.GetFullPath(path)); d != null && IsInside(d.FullName, top); d = d.Parent)
            {
                if (string.Equals(d.FullName.TrimEnd(Path.DirectorySeparatorChar), top, StringComparison.OrdinalIgnoreCase)) return null;
                if (File.Exists(Path.Combine(d.FullName, ".git")) || Directory.Exists(Path.Combine(d.FullName, ".git"))) return d.FullName;
            }
            return null;
        }

        /// <summary>The nearest directory above the stubs with a .git, else the one holding them.</summary>
        public static string RepositoryRoot(string stubs)
        {
            for (var d = Directory.GetParent(stubs); d != null; d = d.Parent)
                if (Directory.Exists(Path.Combine(d.FullName, ".git")) || File.Exists(Path.Combine(d.FullName, ".git")))
                    return d.FullName;

            return Directory.GetParent(stubs).FullName;
        }

        public static string Relative(string from, string path) =>
            Path.GetRelativePath(from, Path.GetFullPath(path)).Replace('\\', '/');
    }
}
