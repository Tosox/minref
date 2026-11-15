using Mono.Cecil;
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
    /// The one-time switch from building against real reference assemblies to building against
    /// committed stubs, run in a repository root - and the regenerate that keeps them current. Both
    /// work from what MSBuild says each project references, wherever those files live and however
    /// their HintPaths are spelled. Init then proves the result: each project is rebuilt against the
    /// stubs alone and verified against its real build.
    /// </summary>
    internal static class Initializer
    {
        /// <summary>
        /// Saved in minref.args in place of assembly paths. Regenerate re-asks MSBuild on whatever machine
        /// it runs, so a $(GameDir) that differs between machines never ends up baked into the stubs.
        /// </summary>
        public const string ProjectOption = "--project";

        private sealed class Reference
        {
            public string Identity;     // the Reference item's Include, which MinRef.props removes in stub mode
            public string File;         // full path of the real assembly
            public string Assembly;     // the assembly name inside it, which is what gets stubbed
            public string Probe;        // MSBuild expression for File, valid in any consumer
            public bool Publicize;      // Publicize="true": a publicizer must run on the stub too
            public string Project;      // MSBuildProjectName of the consumer it came from
        }

        /// <summary>One project at one target framework.</summary>
        private sealed class Consumer
        {
            public string Project;
            public string Framework;
            public bool MultiTargeted;
            public string TargetPath;
            public List<Reference> References = new List<Reference>();
            public List<string> Packages = new List<string>();
            public List<string> SearchDirectories = new List<string>();
            public List<string> CompileReferences = new List<string>();
            public List<string> RestoreSources = new List<string>();
            /// <summary>Packages the SDK adds itself (NETStandard.Library): a stub listing them again only warns.</summary>
            public HashSet<string> ImplicitPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        // ----- init -----

        public static int Run(List<string> args)
        {
            var root = Directory.GetCurrentDirectory();
            var stubs = Path.GetFullPath(OptionValue(args, "--out") ?? "Stubs");
            if (Directory.Exists(stubs) && !File.Exists(Path.Combine(stubs, Program.ArgsFile)))
                return Fail($"{stubs} exists and was not written by MinRef; move it out of the way or pass --out");

            // Every project under here by default; --project picks some, when others cannot build here.
            var named = Values(args, ProjectOption).Select(Path.GetFullPath).ToList();
            var absent = named.FirstOrDefault(p => !File.Exists(p));
            if (absent != null) return Fail($"project not found: {absent}");
            var projects = named.Count > 0
                ? named
                : Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories)
                    .Where(p => !IsBuildOutput(root, p) && !IsInside(p, stubs))
                    .ToList();
            var options = Without(Without(args, "--out"), ProjectOption);
            var consumers = Discover(projects, stubs, options);

            if (consumers.Count == 0)
                return Fail("no project here references an assembly by HintPath, so there is nothing to stub. " +
                            "(Already switched? The real assemblies must be on disk for init to see them.)");

            // Each framework overwrites the other's output, so there is no single real build to verify against.
            var shared = consumers.GroupBy(c => c.TargetPath, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
            if (shared != null)
                return Fail($"{string.Join(" and ", shared.Select(c => c.Framework))} of {Path.GetFileName(shared.First().Project)} " +
                            $"both build to {shared.Key}. Multi-targeting needs AppendTargetFrameworkToOutputPath left on.");

            // ----- build against the real assemblies: the baseline the stubs must reproduce -----

            foreach (var project in consumers.Select(c => c.Project).Distinct())
                if (!Build(project)) return 1;
            var unbuilt = consumers.FirstOrDefault(c => !File.Exists(c.TargetPath));
            if (unbuilt != null) return Fail($"{unbuilt.Project} built, but {unbuilt.TargetPath} is not there");
            foreach (var c in consumers) ResolveSearchDirectories(c);

            var code = Generate(consumers, stubs, options);
            if (code != 0) return code;

            // ----- wire the projects up -----

            var props = Path.Combine(stubs, Program.PropsFile);
            foreach (var project in consumers.Select(c => c.Project).Distinct())
            {
                var document = XDocument.Load(project, LoadOptions.PreserveWhitespace);
                if (!AddImport(document, Path.GetRelativePath(Path.GetDirectoryName(project), props))) continue;
                Save(project, document);
                Console.WriteLine($"imported {Program.PropsFile} into {Path.GetRelativePath(root, project)}");
            }

            // A probe built from a property defined after the import (in Directory.Build.targets, say)
            // would read as missing here too, and this machine would quietly build against the stubs.
            foreach (var project in consumers.Select(c => c.Project).Distinct())
                if (Properties(project, null, "MinRefUseReal").GetProperty("MinRefUseReal").GetString() != "true")
                    return Fail($"{project} does not see its real assemblies through {Program.PropsFile}. " +
                                "Is a HintPath property defined after the import (Directory.Build.targets)?");

            var untracked = IgnoredPaths(root, consumers.SelectMany(c => c.References).Select(r => r.File).Distinct()).ToList();
            AddToGitignore(Path.Combine(root, ".gitignore"), untracked);

            // ----- prove it: build against the stubs alone, as CI will, and compare -----

            var scratch = Path.Combine(Path.GetTempPath(), "minref-init-" + Guid.NewGuid().ToString("N"));
            var failed = false;
            try
            {
                for (var i = 0; i < consumers.Count; i++)
                {
                    var c = consumers[i];
                    var output = Path.Combine(scratch, i.ToString());
                    var extra = new List<string> { "-p:MinRefUseReal=false", "-o", output };
                    if (c.MultiTargeted) extra.AddRange(new[] { "-f", c.Framework });
                    if (!Build(c.Project, extra.ToArray())) return 1;

                    Console.WriteLine();
                    failed |= Verifier.Run(new VerifyOptions
                    {
                        Expected = c.TargetPath,
                        Actual = Path.Combine(output, Path.GetFileName(c.TargetPath))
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
                Console.Error.WriteLine("error: the stub build differs from the real one (above). Not safe to push yet -");
                Console.Error.WriteLine("       see README \"The one thing you have to configure\", then rerun init.");
                return 1;
            }

            Console.WriteLine("Done - the stub build matches the real one. Commit Stubs/ and the project changes.");
            if (untracked.Count > 0)
            {
                Console.WriteLine("To stop committing the real assemblies:");
                Console.WriteLine();
                Console.WriteLine("  git rm -r --cached " + string.Join(" ", untracked.Select(p => $"\"{p.TrimStart('/')}\"")));
                Console.WriteLine();
                Console.WriteLine("They stay in git history until you rewrite it (git filter-repo --invert-paths --path <each>).");
            }
            Console.WriteLine("Local Release builds now refresh the stubs; commit them whenever they change.");
            return 0;
        }

        // ----- regenerate -----

        /// <summary>
        /// Re-reads the projects init recorded and regenerates from their latest outputs. Runs after every
        /// local Release build, so a project that has not been built yet is a reason to wait, not to fail.
        /// </summary>
        public static int Regenerate(List<string> saved, string stubs)
        {
            var projects = Values(saved, ProjectOption).Select(Path.GetFullPath).ToList();
            var consumers = Discover(projects, stubs, Without(saved, ProjectOption));
            if (consumers.Count == 0)
            {
                Console.WriteLine("no real assemblies on disk - nothing to regenerate from");
                return 0;
            }

            var unbuilt = consumers.FirstOrDefault(c => !File.Exists(c.TargetPath));
            if (unbuilt != null)
            {
                Console.WriteLine($"skipped: {Path.GetFileName(unbuilt.TargetPath)} is not built yet");
                return 0;
            }
            foreach (var c in consumers) ResolveSearchDirectories(c);

            return Generate(consumers, stubs, Without(saved, ProjectOption));
        }

        // ----- shared -----

        /// <summary>Every project at every target framework, with the HintPath references it would lose in CI.</summary>
        private static List<Consumer> Discover(IEnumerable<string> projects, string stubs, List<string> options)
        {
            var targets = new HashSet<string>(Values(options, "--target"), StringComparer.OrdinalIgnoreCase);
            var root = RepositoryRoot(stubs);
            var consumers = projects.SelectMany(p => Evaluate(root, stubs, p)).ToList();
            foreach (var c in consumers)
                c.References.RemoveAll(r => targets.Count > 0 && !targets.Contains(r.Assembly));

            // A project with nothing to stub at one framework may still need the stubs at another.
            var used = new HashSet<string>(consumers.Where(c => c.References.Count > 0).Select(c => c.Project));
            return consumers.Where(c => used.Contains(c.Project)).ToList();
        }

        /// <summary>Generates the stubs, then the props and the saved options that depend on what was generated.</summary>
        private static int Generate(List<Consumer> consumers, string stubs, List<string> options)
        {
            var references = consumers.SelectMany(c => c.References)
                .GroupBy(r => r.Identity, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                .OrderBy(r => r.Identity, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var generate = new List<string>(options) { "--out", stubs };
            foreach (var directory in references.Select(r => Path.GetDirectoryName(r.File)).Distinct(StringComparer.OrdinalIgnoreCase))
                generate.AddRange(new[] { "--refs", directory });
            var stubbed = new HashSet<string>(references.Select(r => Path.GetDirectoryName(r.File)), StringComparer.OrdinalIgnoreCase);
            foreach (var directory in consumers.SelectMany(c => c.SearchDirectories).Distinct(StringComparer.OrdinalIgnoreCase))
                if (!stubbed.Contains(directory)) generate.AddRange(new[] { "--search", directory });

            // Only when every consumer told us. Within one framework the stub projects get every consumer's
            // packages, so their references add up; across frameworks a type must exist in each (Span is not
            // in net472). Intersecting per project dropped Unity whenever a sibling project had no Unity
            // package - and with it ScriptableObject as a base, which silently lost Unity's == overload.
            if (consumers.All(c => c.CompileReferences.Count > 0))
            {
                var common = consumers
                    .GroupBy(c => c.Framework, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.SelectMany(c => c.CompileReferences.Select(Path.GetFileName)))
                    .Aggregate((a, b) => a.Intersect(b, StringComparer.OrdinalIgnoreCase))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var file in consumers.SelectMany(c => c.CompileReferences)
                             .Where(f => common.Contains(Path.GetFileName(f)))
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                    generate.AddRange(new[] { "--compile-reference", file });
            }
            if (OptionValue(options, "--target") == null)
                foreach (var assembly in references.Select(r => r.Assembly).Distinct(StringComparer.OrdinalIgnoreCase))
                    generate.AddRange(new[] { "--target", assembly });

            // The stubs target every framework a consumer does, so each picks its own match.
            if (OptionValue(options, "--tfm") == null)
                generate.AddRange(new[] { "--tfm", string.Join(";",
                    consumers.Select(c => c.Framework).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.OrdinalIgnoreCase)) });

            // The stubs' signatures name the same types the projects get from their packages.
            if (OptionValue(options, "--package") == null)
                foreach (var package in consumers.SelectMany(c => c.Packages).Distinct(StringComparer.OrdinalIgnoreCase))
                    generate.AddRange(new[] { "--package", package });

            foreach (var source in consumers.SelectMany(c => c.RestoreSources).Distinct(StringComparer.OrdinalIgnoreCase))
                generate.AddRange(new[] { "--restore-source", source });

            generate.AddRange(consumers.Select(c => c.TargetPath).Distinct(StringComparer.OrdinalIgnoreCase));

            var code = Program.Generate(generate, saveArgs: false);
            if (code != 0) return code;

            var publicized = consumers.SelectMany(c => c.References).Where(r => r.Publicize)
                .Select(r => new KeyValuePair<string, string>(r.Assembly, r.Project))
                .Distinct().ToList();
            File.WriteAllText(Path.Combine(stubs, Program.PropsFile), ProjectWriter.WriteProps(
                references.Select(r => new KeyValuePair<string, string>(r.Identity, r.Probe)).ToList(), publicized));

            var saved = Rebase(options, stubs);
            foreach (var project in consumers.Select(c => c.Project).Distinct())
                saved.AddRange(new[] { ProjectOption, Relative(stubs, project) });
            File.WriteAllLines(Path.Combine(stubs, Program.ArgsFile), saved);
            return 0;
        }

        // ----- discovery -----

        /// <summary>A project at each of its target frameworks, as MSBuild evaluates it.</summary>
        private static IEnumerable<Consumer> Evaluate(string root, string stubs, string project)
        {
            var outer = Query(project, null);
            var frameworks = Property(outer, "TargetFrameworks");
            if (Property(outer, "TargetFramework").Length == 0 && frameworks.Length > 0)
            {
                foreach (var each in frameworks.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    yield return ToConsumer(root, stubs, project, each, true, Query(project, each));
                yield break;
            }

            yield return ToConsumer(root, stubs, project, Framework(outer), false, outer);
        }

        /// <summary>
        /// The target framework moniker. An old-style (non-SDK) project has none, only
        /// TargetFrameworkVersion - v4.7.2 is net472 - and those only ever target .NET Framework.
        /// </summary>
        private static string Framework(JsonElement json)
        {
            var framework = Property(json, "TargetFramework");
            if (framework.Length > 0) return framework;
            var version = Property(json, "TargetFrameworkVersion");
            return version.Length > 0 ? "net" + version.TrimStart('v', 'V').Replace(".", "") : "";
        }

        private static Consumer ToConsumer(string root, string stubs, string project, string framework, bool multi, JsonElement json)
        {
            var consumer = new Consumer
            {
                Project = project,
                Framework = framework,
                MultiTargeted = multi,
                TargetPath = Property(json, "TargetPath"),
                // Feeds the project declares itself; a NuGet.Config the stubs share by sitting below it.
                RestoreSources = (Property(json, "RestoreAdditionalProjectSources") + ";" + Property(json, "RestoreSources"))
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            };

            foreach (var item in Items(json, "Reference"))
            {
                // A HintPath, or the Include itself as a path: <Reference Include="..\lib\*.dll" /> is one item per file.
                var identity = Metadata(item, "Identity");
                var hint = Metadata(item, "HintPath");
                if (hint.Length == 0 && IsAssemblyPath(identity)) hint = identity;
                if (hint.Length == 0) continue;
                var file = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project), hint));
                if (!File.Exists(file) || IsPackageCache(file) || IsInside(file, stubs)) continue;

                string assembly;
                try { using (var a = AssemblyDefinition.ReadAssembly(file)) assembly = a.Name.Name; }
                catch (BadImageFormatException) { continue; }
                if (IsFramework(assembly)) continue;

                consumer.References.Add(new Reference
                {
                    Identity = identity,
                    File = file,
                    Assembly = assembly,
                    Probe = Probe(root, stubs, file, WrittenHintPath(project, identity)),
                    Publicize = string.Equals(Metadata(item, "Publicize"), "true", StringComparison.OrdinalIgnoreCase),
                    Project = Path.GetFileNameWithoutExtension(project)
                });
            }

            // Under central package management the version lives on a PackageVersion item instead.
            var central = Items(json, "PackageVersion")
                .GroupBy(i => Metadata(i, "Identity"), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => Metadata(g.First(), "Version"), StringComparer.OrdinalIgnoreCase);
            foreach (var item in Items(json, "PackageReference"))
            {
                if (string.Equals(Metadata(item, "IsImplicitlyDefined"), "true", StringComparison.OrdinalIgnoreCase)) consumer.ImplicitPackages.Add(Metadata(item, "Identity"));
                var id = Metadata(item, "Identity");
                var version = Metadata(item, "VersionOverride");
                if (version.Length == 0) version = Metadata(item, "Version");
                if (version.Length == 0) central.TryGetValue(id, out version);
                if (!string.IsNullOrEmpty(version)) consumer.Packages.Add(id + ":" + version);
            }

            return consumer;
        }

        private static JsonElement Query(string project, string framework)
        {
            var args = new List<string>
            {
                "msbuild", project, "-p:Configuration=Release",
                "-getProperty:TargetPath", "-getProperty:TargetFramework", "-getProperty:TargetFrameworks", "-getProperty:TargetFrameworkVersion",
                "-getProperty:RestoreAdditionalProjectSources", "-getProperty:RestoreSources",
                "-getItem:Reference", "-getItem:PackageReference", "-getItem:PackageVersion"
            };
            if (framework != null) args.Add("-p:TargetFramework=" + framework);

            var result = Dotnet(args);
            if (result.Code != 0) throw new InvalidOperationException($"could not evaluate {project}:\n{result.Output}");
            return JsonDocument.Parse(result.Output).RootElement;
        }

        /// <summary>
        /// Where the built project found every reference - packages and framework included - so their
        /// assemblies can be read without being stubbed. Asked after a build, once restore has run.
        /// </summary>
        private static void ResolveSearchDirectories(Consumer consumer)
        {
            var args = new List<string> { "msbuild", consumer.Project, "-p:Configuration=Release", "-t:ResolveReferences",
                                          "-p:BuildProjectReferences=false", "-getItem:ReferencePath", "-getProperty:TargetPath" };
            if (consumer.MultiTargeted) args.Add("-p:TargetFramework=" + consumer.Framework);
            var result = Dotnet(args);
            if (result.Code != 0) return;   // only a help for reading attributes; the build itself succeeded

            var paths = Items(JsonDocument.Parse(result.Output).RootElement, "ReferencePath").ToList();
            consumer.SearchDirectories = paths
                .Select(i => Path.GetDirectoryName(Metadata(i, "FullPath")))
                .Where(d => !string.IsNullOrEmpty(d))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // What a stub project sees too: the framework and packages, not the project's own DLL references,
            // which it gets as stubs or not at all. Package assemblies carry a HintPath as well, so the
            // package id is what tells them apart.
            // The packages that actually supplied compile references, at the versions restore picked. Not
            // the PackageReference list: that holds build-time tools too, and MinVer in a stub project
            // would version the stub from git and break the AssemblyVersion it has to match.
            // A targeting pack (NETStandard.Library.Ref) looks like a package too, but is the framework itself.
            var packages = paths
                .Where(i => Metadata(i, "FrameworkReferenceName").Length == 0 && !consumer.ImplicitPackages.Contains(Metadata(i, "NuGetPackageId")))
                .Select(i => (Id: Metadata(i, "NuGetPackageId"), Version: Metadata(i, "NuGetPackageVersion")))
                .Where(p => p.Id.Length > 0 && p.Version.Length > 0)
                .Select(p => p.Id + ":" + p.Version)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (packages.Count > 0) consumer.Packages = packages;

            var stubbed = new HashSet<string>(consumer.References.Select(r => r.File), StringComparer.OrdinalIgnoreCase);
            consumer.CompileReferences = paths
                .Where(i => Metadata(i, "HintPath").Length == 0 || Metadata(i, "NuGetPackageId").Length > 0)
                .Select(i => Metadata(i, "FullPath"))
                .Where(f => f.Length > 0 && !stubbed.Contains(f))
                .ToList();
        }

        private static JsonElement Properties(string project, string framework, string name)
        {
            // Two properties, because MSBuild prints a lone one as bare text rather than JSON.
            var args = new List<string> { "msbuild", project, "-p:Configuration=Release", "-getProperty:" + name, "-getProperty:MSBuildProjectName" };
            if (framework != null) args.Add("-p:TargetFramework=" + framework);
            var result = Dotnet(args);
            if (result.Code != 0) throw new InvalidOperationException($"could not evaluate {project}:\n{result.Output}");
            return JsonDocument.Parse(result.Output).RootElement.GetProperty("Properties");
        }

        /// <summary>
        /// How MinRef.props finds the real file. A HintPath built from a property ($(GameDir)\...) is kept
        /// as written, so it follows each machine's setting. Otherwise the resolved path is used: relative
        /// to the props file when it is inside the repository, so it holds on every clone.
        /// </summary>
        private static string Probe(string root, string stubs, string file, string written)
        {
            if (written != null && written.TrimStart().StartsWith("$(")) return written.Trim();
            if (!IsInside(file, root)) return file;
            return "$(MSBuildThisFileDirectory)" + Relative(stubs, file);
        }

        /// <summary>
        /// The HintPath as written, before evaluation: from the project file, or failing that from
        /// whatever it imports (a Directory.Build.props, say), via MSBuild's preprocessed project.
        /// </summary>
        private static string WrittenHintPath(string project, string identity)
        {
            var hint = HintPath(XDocument.Load(project), identity);
            if (hint != null) return hint;

            if (!Preprocessed.TryGetValue(project, out var document))
            {
                var file = Path.Combine(Path.GetTempPath(), "minref-pp-" + Guid.NewGuid().ToString("N") + ".xml");
                try
                {
                    document = Dotnet(new[] { "msbuild", project, "-p:Configuration=Release", "-pp:" + file }).Code == 0
                        ? XDocument.Load(file)
                        : null;
                }
                finally
                {
                    try { File.Delete(file); } catch (IOException) { }
                }
                Preprocessed[project] = document;
            }

            return document == null ? null : HintPath(document, identity);
        }

        private static readonly Dictionary<string, XDocument> Preprocessed =
            new Dictionary<string, XDocument>(StringComparer.OrdinalIgnoreCase);

        private static string HintPath(XDocument document, string identity) =>
            document.Descendants()
                .Where(e => e.Name.LocalName == "Reference" &&
                            string.Equals((string)e.Attribute("Include"), identity, StringComparison.OrdinalIgnoreCase))
                .Select(e => (string)e.Attribute("HintPath") ?? (string)e.Elements().FirstOrDefault(h => h.Name.LocalName == "HintPath"))
                .FirstOrDefault(h => h != null);

        private static IEnumerable<JsonElement> Items(JsonElement json, string type) =>
            json.TryGetProperty("Items", out var items) && items.TryGetProperty(type, out var list)
                ? list.EnumerateArray()
                : Enumerable.Empty<JsonElement>();

        private static string Property(JsonElement json, string name) =>
            json.GetProperty("Properties").TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";

        private static string Metadata(JsonElement item, string name) =>
            item.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";

        /// <summary>
        /// The base class library a target framework already provides; stubbing it would shadow the real
        /// one. shortcut: name-based, so a third-party assembly named System.* is never stubbed; pass
        /// --target if one ever needs to be.
        /// </summary>
        private static bool IsFramework(string assembly) =>
            assembly == "mscorlib" || assembly == "netstandard" || assembly == "System" ||
            assembly.StartsWith("System.", StringComparison.Ordinal) ||
            assembly.StartsWith("Microsoft.", StringComparison.Ordinal);

        private static bool IsAssemblyPath(string include) =>
            include.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || include.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

        /// <summary>packages.config-style HintPaths point into a restored packages folder, which CI restores too.</summary>
        private static bool IsPackageCache(string file) =>
            file.Split(Path.DirectorySeparatorChar).Any(part => part.Equals("packages", StringComparison.OrdinalIgnoreCase));

        // ----- gitignore -----

        /// <summary>
        /// What to stop committing: each directory of real assemblies inside the repository - or just the
        /// files, where the directory also holds a project or source (a DLL next to the .csproj, say).
        /// </summary>
        private static IEnumerable<string> IgnoredPaths(string root, IEnumerable<string> files)
        {
            foreach (var group in files.Where(f => IsInside(f, root))
                         .GroupBy(Path.GetDirectoryName, StringComparer.OrdinalIgnoreCase))
            {
                var directory = group.Key;
                var mixed = string.Equals(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar),
                                          root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ||
                            Directory.EnumerateFiles(directory, "*.cs*", SearchOption.AllDirectories).Any();
                var paths = mixed ? group.Distinct(StringComparer.OrdinalIgnoreCase) : new[] { directory };
                foreach (var path in paths)
                    yield return "/" + Relative(root, path) + (mixed ? "" : "/");
            }
        }

        private static void AddToGitignore(string path, IReadOnlyCollection<string> lines)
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

        // ----- project editing -----

        /// <summary>Adds the import before &lt;/Project&gt;; false if the project already has it.</summary>
        private static bool AddImport(XDocument document, string props)
        {
            var root = document.Root;
            if (root.Elements().Any(e => e.Name.LocalName == "Import" &&
                                         ((string)e.Attribute("Project") ?? "").EndsWith(Program.PropsFile, StringComparison.OrdinalIgnoreCase)))
                return false;

            var newline = root.ToString().Contains("\r\n") ? "\r\n" : "\n";
            var import = new XElement(root.Name.Namespace + "Import", new XAttribute("Project", props));
            var nodes = new XNode[] { new XText(newline + newline + "  "), import };

            // Before the whitespace that precedes </Project>, so the closing tag keeps its own line.
            if (root.LastNode is XText last && string.IsNullOrWhiteSpace(last.Value)) last.AddBeforeSelf(nodes);
            else root.Add(nodes.Concat(new[] { new XText(newline) }));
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

        // ----- helpers -----

        private static bool IsInside(string path, string directory)
        {
            var relative = Path.GetRelativePath(directory, path);
            return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar) && !Path.IsPathRooted(relative);
        }

        private static bool IsBuildOutput(string root, string path) =>
            Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)
                .Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                             part.Equals("obj", StringComparison.OrdinalIgnoreCase));

        /// <summary>The nearest directory above the stubs with a .git, else the one holding them.</summary>
        private static string RepositoryRoot(string stubs)
        {
            for (var d = Directory.GetParent(stubs); d != null; d = d.Parent)
                if (Directory.Exists(Path.Combine(d.FullName, ".git")) || File.Exists(Path.Combine(d.FullName, ".git")))
                    return d.FullName;
            return Directory.GetParent(stubs).FullName;
        }

        private static string Relative(string from, string path) =>
            Path.GetRelativePath(from, Path.GetFullPath(path)).Replace('\\', '/');

        /// <summary>The path-valued options, re-expressed relative to <paramref name="directory"/> for regenerate.</summary>
        private static List<string> Rebase(List<string> options, string directory)
        {
            var result = new List<string>(options);
            for (var i = 0; i + 1 < result.Count; i++)
                if (result[i] == "--keep" || result[i] == "--refs")
                    result[i + 1] = Relative(directory, result[i + 1]);
            return result;
        }

        private static string OptionValue(List<string> args, string name) => Values(args, name).FirstOrDefault();

        private static IEnumerable<string> Values(List<string> args, string name)
        {
            for (var i = 0; i + 1 < args.Count; i++)
                if (args[i] == name) yield return args[i + 1];
        }

        private static List<string> Without(List<string> args, string name)
        {
            var result = new List<string>();
            for (var i = 0; i < args.Count; i++)
            {
                if (args[i] == name) { i++; continue; }
                result.Add(args[i]);
            }
            return result;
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

        private static (int Code, string Output) Dotnet(IEnumerable<string> args)
        {
            var info = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);

            // Regenerate runs inside a build; a nested build that triggered MinRef.props' regenerate again
            // would recurse without end (it did: ResolveReferences builds project references). The global
            // property reaches every project a nested build touches.
            if (info.ArgumentList[0] == "build" || info.ArgumentList[0] == "msbuild")
                info.ArgumentList.Add("-p:MinRefAutoRegenerate=false");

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
