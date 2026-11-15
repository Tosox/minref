using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace MinRef
{
    /// <summary>
    /// The one-time switch from committed reference assemblies to committed stubs, run in a repository
    /// root. It does every step a person would otherwise do by hand, then proves the result: each
    /// project is rebuilt against the stubs alone and verified against its real build.
    /// </summary>
    internal static class Initializer
    {
        private sealed class Consumer
        {
            public string Project;
            public XDocument Document;
            public List<XElement> References;
            public string TargetPath;
            public string TargetFramework;
        }

        public static int Run(List<string> args)
        {
            if (args.Contains("--out")) return Fail("init always writes Stubs/ beside the references; --out does not apply");

            var root = Directory.GetCurrentDirectory();
            var projects = Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories)
                .Where(p => !IsBuildOutput(root, p))
                .Select(p => (Project: p, Document: XDocument.Load(p, LoadOptions.PreserveWhitespace)))
                .ToList();

            var references = OptionValue(args, "--refs") ?? DetectReferences(root, projects);
            if (references == null)
                return Fail("no project here references assemblies by HintPath - nothing to switch. Already done? Use regenerate.");
            references = Path.GetFullPath(references);

            var consumers = projects
                .Select(p => new Consumer
                {
                    Project = p.Project,
                    Document = p.Document,
                    References = HintReferences(p.Project, p.Document)
                        .Where(r => IsInside(r.File, references)).Select(r => r.Element).ToList()
                })
                .Where(c => c.References.Count > 0)
                .ToList();
            if (consumers.Count == 0) return Fail($"no project references assemblies in {references}");

            var stubs = Path.Combine(Path.GetDirectoryName(references), "Stubs");
            if (Directory.Exists(stubs) && !File.Exists(Path.Combine(stubs, Program.PropsFile)))
                return Fail($"{stubs} exists and was not written by MinRef; move it out of the way first");

            // ----- build against the real assemblies: the baseline the stubs must reproduce -----

            foreach (var c in consumers)
            {
                if (!Build(c.Project)) return 1;
                var properties = Properties(c.Project);
                c.TargetPath = properties.GetProperty("TargetPath").GetString();
                c.TargetFramework = properties.GetProperty("TargetFramework").GetString();
                if (string.IsNullOrEmpty(c.TargetPath) || !File.Exists(c.TargetPath))
                    return Fail($"no single output for {c.Project} (multi-targeting is not supported)");
            }

            // ----- generate -----

            var generate = new List<string>(args);
            if (OptionValue(args, "--refs") == null) generate.AddRange(new[] { "--refs", references });
            generate.AddRange(new[] { "--out", stubs });

            if (OptionValue(args, "--tfm") == null)
            {
                var frameworks = consumers.Select(c => c.TargetFramework).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (frameworks.Count > 1)
                    return Fail($"the projects target {string.Join(", ", frameworks)}; pass --tfm with one they can all reference");
                generate.AddRange(new[] { "--tfm", frameworks[0] });
            }

            // The stubs' signatures name the same engine and loader types the projects get from packages.
            if (OptionValue(args, "--package") == null)
                foreach (var package in Packages(consumers))
                    generate.AddRange(new[] { "--package", package });

            generate.AddRange(consumers.Select(c => c.TargetPath));

            var code = Program.Generate(generate);
            if (code != 0) return code;

            // ----- rewire the projects -----

            var props = Path.Combine(stubs, Program.PropsFile);
            foreach (var c in consumers)
            {
                foreach (var reference in c.References) RemoveWithIndent(reference);
                AddImport(c.Document, Path.GetRelativePath(Path.GetDirectoryName(c.Project), props));
                Save(c.Project, c.Document);
                Console.WriteLine($"rewired {Path.GetRelativePath(root, c.Project)}");
            }

            var ignored = "/" + Path.GetRelativePath(root, references).Replace('\\', '/') + "/";
            if (IsInside(references, root)) AddToGitignore(Path.Combine(root, ".gitignore"), ignored);

            // ----- prove it: build against the stubs alone, as CI will, and compare -----

            var scratch = Path.Combine(Path.GetTempPath(), "minref-init-" + Guid.NewGuid().ToString("N"));
            var failed = false;
            try
            {
                for (var i = 0; i < consumers.Count; i++)
                {
                    var output = Path.Combine(scratch, i.ToString());
                    if (!Build(consumers[i].Project, "-p:MinRefUseReal=false", "-o", output)) return 1;

                    Console.WriteLine();
                    failed |= Verifier.Run(new VerifyOptions
                    {
                        Expected = consumers[i].TargetPath,
                        Actual = Path.Combine(output, Path.GetFileName(consumers[i].TargetPath))
                    }) != 0;
                }
            }
            finally
            {
                try { Directory.Delete(scratch, true); } catch (IOException) { }
            }

            Console.WriteLine();
            if (failed)
            {
                Console.Error.WriteLine("error: the stub build differs from the real one (above). The projects are rewired but");
                Console.Error.WriteLine("       not safe to push - see README \"The one thing you have to configure\".");
                return 1;
            }

            var relative = Path.GetRelativePath(root, references);
            Console.WriteLine("Done - the stub build matches the real one. To stop committing the real assemblies:");
            Console.WriteLine();
            Console.WriteLine($"  git rm -r --cached \"{relative}\"");
            Console.WriteLine("  git add -A");
            Console.WriteLine("  git commit -m \"Build against MinRef stubs instead of committed references\"");
            Console.WriteLine();
            Console.WriteLine("Local Release builds now refresh the stubs; commit them whenever they change. The old");
            Console.WriteLine($"assemblies stay in git history until you rewrite it (git filter-repo --path \"{relative.Replace('\\', '/')}\" --invert-paths).");
            return 0;
        }

        // ----- discovery -----

        private static IEnumerable<(XElement Element, string File)> HintReferences(string project, XDocument document)
        {
            foreach (var reference in document.Descendants().Where(e => e.Name.LocalName == "Reference"))
            {
                var hint = (string)reference.Attribute("HintPath") ??
                           (string)reference.Elements().FirstOrDefault(e => e.Name.LocalName == "HintPath");
                if (string.IsNullOrWhiteSpace(hint) || hint.Contains("$(")) continue;
                yield return (reference, Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project), hint.Trim())));
            }
        }

        /// <summary>The directory inside the repository that most HintPaths point into.</summary>
        private static string DetectReferences(string root, IEnumerable<(string Project, XDocument Document)> projects) =>
            projects
                .SelectMany(p => HintReferences(p.Project, p.Document))
                .Select(r => Path.GetDirectoryName(r.File))
                .Where(d => IsInside(d, root))
                .GroupBy(d => d, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .FirstOrDefault();

        /// <summary>Id:Version of every versioned PackageReference, first one per id.</summary>
        private static IEnumerable<string> Packages(IEnumerable<Consumer> consumers) =>
            consumers
                .SelectMany(c => c.Document.Descendants().Where(e => e.Name.LocalName == "PackageReference"))
                .Select(e => (Id: (string)e.Attribute("Include"),
                              Version: (string)e.Attribute("Version") ??
                                       (string)e.Elements().FirstOrDefault(v => v.Name.LocalName == "Version")))
                .Where(p => !string.IsNullOrEmpty(p.Id) && !string.IsNullOrEmpty(p.Version))
                .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First().Id + ":" + g.First().Version);

        private static bool IsInside(string path, string directory)
        {
            var relative = Path.GetRelativePath(directory, path);
            return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar) && !Path.IsPathRooted(relative);
        }

        private static bool IsBuildOutput(string root, string path) =>
            Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)
                .Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                             part.Equals("obj", StringComparison.OrdinalIgnoreCase));

        private static string OptionValue(List<string> args, string name)
        {
            var i = args.IndexOf(name);
            return i >= 0 && i + 1 < args.Count ? args[i + 1] : null;
        }

        // ----- editing -----

        /// <summary>Removes an element and its indentation, and its ItemGroup once that is empty.</summary>
        private static void RemoveWithIndent(XElement element)
        {
            if (element.PreviousNode is XText indent && string.IsNullOrWhiteSpace(indent.Value)) indent.Remove();
            var parent = element.Parent;
            element.Remove();
            if (parent != null && parent.Name.LocalName == "ItemGroup" && !parent.Elements().Any()) RemoveWithIndent(parent);
        }

        private static void AddImport(XDocument document, string props)
        {
            var root = document.Root;
            var newline = root.ToString().Contains("\r\n") ? "\r\n" : "\n";
            var import = new XElement(root.Name.Namespace + "Import", new XAttribute("Project", props));
            var nodes = new XNode[] { new XText(newline + newline + "  "), import };

            // Before the whitespace that precedes </Project>, so the closing tag keeps its own line.
            if (root.LastNode is XText last && string.IsNullOrWhiteSpace(last.Value)) last.AddBeforeSelf(nodes);
            else root.Add(nodes.Concat(new[] { new XText(newline) }));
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

        private static void AddToGitignore(string path, string line)
        {
            var existing = File.Exists(path) ? File.ReadAllText(path) : "";
            if (existing.Split('\n').Any(l => l.Trim() == line)) return;
            var separator = existing.Length == 0 || existing.EndsWith("\n") ? "" : Environment.NewLine;
            File.AppendAllText(path, $"{separator}# Real reference assemblies - CI builds against Stubs/ (MinRef){Environment.NewLine}{line}{Environment.NewLine}");
            Console.WriteLine($"gitignored {line}");
        }

        // ----- dotnet -----

        private static bool Build(string project, params string[] extra)
        {
            Console.WriteLine($"building {Path.GetFileName(project)}{(extra.Length > 0 ? " against the stubs" : "")}");
            var result = Dotnet(new[] { "build", project, "-c", "Release", "-nologo", "-v", "q" }.Concat(extra));
            if (result.Code == 0) return true;
            Console.Error.WriteLine(result.Output);
            Console.Error.WriteLine($"error: build failed: {project}");
            return false;
        }

        private static JsonElement Properties(string project)
        {
            var result = Dotnet(new[] { "msbuild", project, "-p:Configuration=Release",
                                        "-getProperty:TargetPath", "-getProperty:TargetFramework" });
            if (result.Code != 0) throw new InvalidOperationException($"could not evaluate {project}:\n{result.Output}");
            return JsonDocument.Parse(result.Output).RootElement.GetProperty("Properties");
        }

        private static (int Code, string Output) Dotnet(IEnumerable<string> args)
        {
            var info = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);

            using (var process = Process.Start(info))
            {
                var error = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                return (process.ExitCode, output + error.Result);
            }
        }

        private static int Fail(string message)
        {
            Console.Error.WriteLine($"error: {message}");
            return 2;
        }
    }
}
