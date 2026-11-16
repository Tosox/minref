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

        public static void AddToGitignore(string path, IReadOnlyCollection<string> lines)
        {
            var existing = File.Exists(path) ? File.ReadAllText(path) : "";
            var present = new HashSet<string>(existing.Split('\n').Select(l => l.Trim()));

            var missing = lines.Where(l => !present.Contains(l)).ToList();
            if (missing.Count == 0) return;

            var sb = new StringBuilder();
            if (existing.Length > 0 && !existing.EndsWith("\n")) sb.AppendLine();
            sb.AppendLine("# Real reference assemblies - builds without them use Stubs/ (MinRef)");
            foreach (var line in missing) sb.AppendLine(line);

            File.AppendAllText(path, sb.ToString());
            foreach (var line in missing) Console.WriteLine($"gitignored {line}");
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
