using Mono.Cecil;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;

namespace MinRef
{
    /// <summary>One consumer project at one target framework, as MSBuild evaluates it.</summary>
    internal sealed class Consumer
    {
        public string Project;
        public string Framework;
        public bool MultiTargeted;
        public string TargetPath;

        /// <summary>The Debug build's output, read as well; null when Debug does not build.</summary>
        public string DebugTargetPath;

        /// <summary>Debug was built in a scratch directory, not in place: its output would be the Release one.</summary>
        public bool DebugInScratch;

        /// <summary>The references it would lose in CI: files referenced by path, outside any package.</summary>
        public List<StubbedReference> References = new List<StubbedReference>();

        /// <summary>HintPath references into a restored packages folder (packages.config): CI restores them, never stubbed.</summary>
        public List<string> FromPackages = new List<string>();

        /// <summary>Every assembly it was compiled against (ReferencePath), as found after the build.</summary>
        public List<string> Compiled = new List<string>();

        /// <summary>Where its built references were found - packages and framework - to resolve from, never to trim.</summary>
        public List<string> SearchDirectories = new List<string>();

        /// <summary>
        /// Files the build ships - embedded resources, items copied to the output. A reference among them is
        /// still stubbed for compiling, but stays committed: NeoModLoader embeds 0Harmony.dll, and a clone
        /// without it no longer built.
        /// </summary>
        public HashSet<string> Shipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// References the real build copies into its output (Private is not false). Against the stubs
        /// nothing is copied - a stub must never ship - so a plugin bundling its libraries this way
        /// (keepassrpc: Jayrock, Fleck2) would lose them from a CI build without a word.
        /// </summary>
        public HashSet<string> CopyLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Finds out from MSBuild what each project references, wherever those files live and however their
    /// HintPaths are spelled - written directly, built from $(Properties), set in Directory.Build.props,
    /// or the Include itself being the path.
    /// </summary>
    internal static class ConsumerProjects
    {
        /// <summary>Every project at every target framework, keeping only those with something to stub.</summary>
        /// <param name="excluded">Assemblies never stubbed (--exclude): they stay ordinary, committed references.</param>
        /// <param name="fromPackages">References skipped as restored packages - so "nothing to stub" can say why.</param>
        public static List<Consumer> Discover(IEnumerable<string> projects, string stubs, ICollection<string> targets,
                                              ICollection<string> excluded, out List<string> fromPackages)
        {
            var root = RepositoryFiles.RepositoryRoot(stubs);
            var consumers = MSBuild.InParallel(projects, p => Evaluate(root, stubs, p, targets).ToList()).SelectMany(c => c).ToList();
            fromPackages = consumers.SelectMany(c => c.FromPackages).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            foreach (var consumer in consumers)
            {
                if (targets.Count > 0) consumer.References.RemoveAll(r => !targets.Contains(r.Assembly));
                consumer.References.RemoveAll(r => excluded.Contains(r.Assembly));
            }

            // A project with nothing to stub at one framework may still need the stubs at another.
            var used = new HashSet<string>(consumers.Where(c => c.References.Count > 0).Select(c => c.Project));
            return consumers.Where(c => used.Contains(c.Project)).ToList();
        }

        /// <summary>
        /// References merged into a project's output after compiling (ILRepack, ILMerge): the output defines
        /// the library's types itself and no longer references it. Such a library ships inside the output,
        /// so it must stay real - a CI build would merge the stub, `throw null` and all (XUnity.AutoTranslator's
        /// DeepL translator merges MiscUtilities; read from the merged output, it also looked unused).
        /// Taken out of the references like --exclude; returns their names. Asked after the real build.
        /// </summary>
        public static List<string> RemoveMerged(List<Consumer> consumers)
        {
            var merged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var consumer in consumers.Where(c => File.Exists(c.TargetPath)))
            {
                using (var output = ModuleDefinition.ReadModule(consumer.TargetPath))
                {
                    var referenced = new HashSet<string>(output.AssemblyReferences.Select(r => r.Name), StringComparer.OrdinalIgnoreCase);
                    var defined = new HashSet<string>(output.Types.Select(t => t.FullName), StringComparer.Ordinal);

                    foreach (var reference in consumer.References.Where(r => !referenced.Contains(r.Assembly) && !merged.Contains(r.Assembly)))
                    {
                        try
                        {
                            using (var library = ModuleDefinition.ReadModule(reference.File))
                                if (library.Types.Any(t => t.IsPublic && defined.Contains(t.FullName))) merged.Add(reference.Assembly);
                        }
                        catch (BadImageFormatException) { }
                    }
                }
            }

            foreach (var consumer in consumers) consumer.References.RemoveAll(r => merged.Contains(r.Assembly));
            return merged.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// Where the built project found every reference, so their assemblies can be read without being
        /// trimmed. Asked after a build, once restore has run.
        /// </summary>
        public static void ResolveSearchDirectories(Consumer consumer)
        {
            var args = new List<string>
            {
                "msbuild", consumer.Project, "-p:Configuration=Release", "-t:ResolveReferences",
                "-p:BuildProjectReferences=false", "-getItem:ReferencePath", "-getItem:ReferenceCopyLocalPaths",
                "-getProperty:TargetPath"
            };
            if (consumer.MultiTargeted) args.Add("-p:TargetFramework=" + consumer.Framework);

            var result = MSBuild.Dotnet(args);
            if (result.Code != 0) return;   // only a help for reading attributes; the build itself succeeded

            var json = JsonDocument.Parse(result.Stdout).RootElement;
            consumer.Compiled = MSBuild.Items(json, "ReferencePath").Select(i => MSBuild.Metadata(i, "FullPath")).Where(p => p.Length > 0).ToList();
            consumer.SearchDirectories = MSBuild.Items(json, "ReferencePath")
                .Select(i => Path.GetDirectoryName(MSBuild.Metadata(i, "FullPath")))
                .Where(d => !string.IsNullOrEmpty(d))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var full in MSBuild.Items(json, "ReferenceCopyLocalPaths").Select(i => MSBuild.Metadata(i, "FullPath")))
                if (full.Length > 0) consumer.CopyLocal.Add(Path.GetFullPath(full));
        }

        // ----- evaluation -----

        private static IEnumerable<Consumer> Evaluate(string root, string stubs, string project, ICollection<string> targets)
        {
            var outer = Query(project, null);

            var frameworks = MSBuild.Property(outer, "TargetFrameworks");
            if (MSBuild.Property(outer, "TargetFramework").Length == 0 && frameworks.Length > 0)
            {
                foreach (var each in frameworks.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    yield return ToConsumer(root, stubs, project, each, true, Query(project, each), targets);
                yield break;
            }

            yield return ToConsumer(root, stubs, project, Framework(outer), false, outer, targets);
        }

        private static JsonElement Query(string project, string framework)
        {
            var args = new List<string>
            {
                "msbuild", project, "-p:Configuration=Release",
                "-getProperty:TargetPath", "-getProperty:TargetFramework", "-getProperty:TargetFrameworks",
                "-getProperty:TargetFrameworkVersion", "-getItem:Reference",
                "-getItem:EmbeddedResource", "-getItem:Content", "-getItem:None"
            };
            if (framework != null) args.Add("-p:TargetFramework=" + framework);

            var result = MSBuild.Dotnet(args);
            if (result.Code != 0) throw new InvalidOperationException($"could not evaluate {project}:\n{result.Output}");
            return JsonDocument.Parse(result.Stdout).RootElement;
        }

        /// <summary>
        /// The target framework moniker. An old-style (non-SDK) project has none, only
        /// TargetFrameworkVersion - v4.7.2 is net472 - and those only ever target .NET Framework.
        /// </summary>
        private static string Framework(JsonElement json)
        {
            var framework = MSBuild.Property(json, "TargetFramework");
            if (framework.Length > 0) return framework;

            var version = MSBuild.Property(json, "TargetFrameworkVersion");
            return version.Length > 0 ? "net" + version.TrimStart('v', 'V').Replace(".", "") : "";
        }

        private static Consumer ToConsumer(string root, string stubs, string project, string framework, bool multi, JsonElement json,
                                           ICollection<string> targets)
        {
            var consumer = new Consumer
            {
                Project = project,
                Framework = framework,
                MultiTargeted = multi,
                TargetPath = MSBuild.Property(json, "TargetPath"),
            };

            var copied = MSBuild.Items(json, "Content").Concat(MSBuild.Items(json, "None"))
                .Where(i => MSBuild.Metadata(i, "CopyToOutputDirectory") is var copy && (copy == "Always" || copy == "PreserveNewest"));
            foreach (var full in MSBuild.Items(json, "EmbeddedResource").Concat(copied).Select(i => MSBuild.Metadata(i, "FullPath")))
                if (full.Length > 0) consumer.Shipped.Add(Path.GetFullPath(full));

            foreach (var item in MSBuild.Items(json, "Reference"))
            {
                // A HintPath, or the Include itself as a path: <Reference Include="..\lib\*.dll" /> is one item per file.
                var identity = MSBuild.Metadata(item, "Identity");
                var hint = MSBuild.Metadata(item, "HintPath");
                var isPath = hint.Length == 0 && IsAssemblyPath(identity);
                if (isPath) hint = identity;
                if (hint.Length == 0) continue;

                var file = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project), hint));
                if (!File.Exists(file) || RepositoryFiles.IsInside(file, stubs)) continue;
                if (IsPackageCache(file)) { consumer.FromPackages.Add(file); continue; }

                AssemblyNameReference assembly;
                try { using (var a = AssemblyDefinition.ReadAssembly(file)) assembly = AssemblyNameReference.Parse(a.Name.FullName); }
                catch (BadImageFormatException) { continue; }
                if (IsFramework(assembly) && !targets.Contains(assembly.Name)) continue;

                // Embedded interop types (NoPIA): the compiler copies COM interfaces out of the reference into
                // the consumer, so no reference to it is left to read, and a trimmed interface would embed
                // with methods missing or out of order - COM calls by vtable slot. Never stubbed.
                if (MSBuild.Metadata(item, "EmbedInteropTypes").Equals("true", StringComparison.OrdinalIgnoreCase)) continue;

                consumer.References.Add(new StubbedReference
                {
                    Identity = identity,
                    Assembly = assembly.Name,
                    Version = assembly.Version,
                    Probe = Probe(root, stubs, file, WrittenHintPath(project, identity)),
                    IsPath = isPath,
                    Project = RepositoryFiles.Relative(stubs, project),
                    Framework = multi ? framework : null,
                    Metadata = PropsWriter.CarriedMetadata
                        .Select(name => (name, value: MSBuild.Metadata(item, name)))
                        .Where(m => m.value.Length > 0)
                        .ToDictionary(m => m.name, m => m.value),
                    File = file,
                });
            }

            return consumer;
        }

        // ----- where the real file is -----

        /// <summary>
        /// How MinRef.props finds the real file. A HintPath built from a property ($(GameDir)\...) is kept
        /// as written, so it follows each machine's setting. Otherwise the resolved path is used: relative
        /// to the props file when it is inside the repository, so it holds on every clone. Not as written:
        /// $(MSBuildThisFile...) - in MinRef.props it names MinRef.props, not the Directory.Build.props
        /// the HintPath was written in.
        /// </summary>
        private static string Probe(string root, string stubs, string file, string written)
        {
            if (written != null && written.TrimStart().StartsWith("$(") &&
                written.IndexOf("MSBuildThisFile", StringComparison.OrdinalIgnoreCase) < 0)
                return written.Trim();
            if (!RepositoryFiles.IsInside(file, root)) return file;
            return "$(MSBuildThisFileDirectory)" + RepositoryFiles.Relative(stubs, file);
        }

        /// <summary>
        /// The HintPath as written, before evaluation: from the project file, or failing that from
        /// whatever it imports (a Directory.Build.props, say), via MSBuild's preprocessed project.
        /// </summary>
        private static string WrittenHintPath(string project, string identity)
        {
            var hint = HintPath(XDocument.Load(project), identity);
            if (hint != null) return hint;

            var document = PreprocessedProject(project);
            return document == null ? null : HintPath(document, identity);
        }

        /// <summary>
        /// References added inside a target exist only once the build runs, after the evaluation MinRef
        /// reads, so init sees none of them (Mugnum/ValheimMods finds the game through Steam's library
        /// folders at build time). Found here only so that failure can say why. The SDK's own targets
        /// add references too, but from item lists (@(...)), never by name with a HintPath.
        /// </summary>
        public static List<(string Project, string Target)> ReferencesInTargets(IEnumerable<string> projects) =>
            projects
                .SelectMany(project => (PreprocessedProject(project)?.Descendants() ?? Enumerable.Empty<XElement>())
                    .Where(e => e.Name.LocalName == "Reference" && !((string)e.Attribute("Include") ?? "@(").StartsWith("@("))
                    .Where(e => e.Attribute("HintPath") != null || e.Elements().Any(h => h.Name.LocalName == "HintPath"))
                    .Select(e => e.Ancestors().FirstOrDefault(a => a.Name.LocalName == "Target"))
                    .Where(target => target != null)
                    .Select(target => (project, (string)target.Attribute("Name"))))
                .Distinct()
                .ToList();

        /// <summary>
        /// The file to import MinRef.props at the end of, when one of <paramref name="identities"/> is defined
        /// after the project body - Directory.Build.targets, or a file it imports - so an import in the
        /// project ran before the reference existed. The deepest file in the repository that the definition
        /// sits in; null when every one is defined in time (in the project, or a .props before it).
        /// </summary>
        public static string DefinedAfterBody(string root, string project, ISet<string> identities)
        {
            var document = PreprocessedProject(project);
            if (document == null) return null;

            // -pp marks each import with a comment: "<Import Project=...>", then the file's full path; the
            // closing one "</Import>". The project's own elements sit outside every import.
            var imports = new List<string>();
            var definitions = new List<(string File, int Position)>();
            var bodyEnd = -1;
            var position = 0;
            foreach (var node in document.Root.DescendantNodes())
            {
                position++;
                if (node is XComment comment)
                {
                    var lines = comment.Value.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
                    var marker = lines.FindIndex(l => l.StartsWith("<Import Project=") || l == "</Import>");
                    if (marker < 0 || marker + 1 >= lines.Count) continue;
                    if (lines[marker] == "</Import>") { if (imports.Count > 0) imports.RemoveAt(imports.Count - 1); }
                    else imports.Add(lines[marker + 1]);
                    continue;
                }

                if (!(node is XElement element)) continue;
                if (imports.Count == 0) { bodyEnd = position; continue; }

                if (element.Name.LocalName == "Reference" && identities.Contains((string)element.Attribute("Include") ?? "") &&
                    !element.Ancestors().Any(a => a.Name.LocalName == "Target"))
                    definitions.Add((imports.LastOrDefault(i => File.Exists(i) && RepositoryFiles.IsInside(i, root)), position));
            }

            // The last one after the body: imported at its file's end, MinRef.props follows every earlier one too.
            return definitions.Where(d => d.Position > bodyEnd && d.File != null).Select(d => d.File).LastOrDefault();
        }

        /// <summary>The project with every import inlined (`msbuild -pp`), read once per project.</summary>
        private static XDocument PreprocessedProject(string project)
        {
            if (!Preprocessed.TryGetValue(project, out var document))
            {
                var file = Path.Combine(Path.GetTempPath(), "minref-pp-" + Guid.NewGuid().ToString("N") + ".xml");
                try
                {
                    document = MSBuild.Dotnet(new[] { "msbuild", project, "-p:Configuration=Release", "-pp:" + file }).Code == 0
                        ? XDocument.Load(file)
                        : null;
                }
                finally
                {
                    try { File.Delete(file); } catch (IOException) { }
                }

                Preprocessed[project] = document;
            }

            return document;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, XDocument> Preprocessed =
            new System.Collections.Concurrent.ConcurrentDictionary<string, XDocument>(StringComparer.OrdinalIgnoreCase);

        private static string HintPath(XDocument document, string identity) =>
            document.Descendants()
                .Where(e => e.Name.LocalName == "Reference" &&
                            string.Equals((string)e.Attribute("Include"), identity, StringComparison.OrdinalIgnoreCase))
                .Select(e => (string)e.Attribute("HintPath") ?? (string)e.Elements().FirstOrDefault(h => h.Name.LocalName == "HintPath"))
                .FirstOrDefault(h => h != null);

        // ----- what is never stubbed -----

        /// <summary>
        /// The base class library a target framework already provides; stubbing it would shadow the real
        /// one. Told apart by the key it is signed with, not by its name: Microsoft.Office.Interop.Excel and
        /// Microsoft.Web.WebView2 are Microsoft's but no framework's, and a Microsoft.* rule left them
        /// committed in ExcelGPT without a word. Unity's and Mono's mscorlib and System.* carry the same
        /// keys as .NET's. --target names one to stub anyway.
        /// </summary>
        private static bool IsFramework(AssemblyNameReference assembly) =>
            assembly.Name == "mscorlib" || assembly.Name == "netstandard" ||
            FrameworkKeys.Contains(string.Concat((assembly.PublicKeyToken ?? new byte[0]).Select(b => b.ToString("x2"))));

        /// <summary>ECMA (mscorlib, System), Microsoft (framework), WPF and ASP.NET, netstandard, CoreLib.</summary>
        private static readonly HashSet<string> FrameworkKeys = new HashSet<string>
        {
            "b77a5c561934e089", "b03f5f7f11d50a3a", "31bf3856ad364e35", "cc7b13ffcd2ddd51", "7cec85d7bea7798e",
        };

        /// <summary>packages.config-style HintPaths point into a restored packages folder, which CI restores too.</summary>
        private static bool IsPackageCache(string file) =>
            file.Split(Path.DirectorySeparatorChar).Any(part => part.Equals("packages", StringComparison.OrdinalIgnoreCase));

        private static bool IsAssemblyPath(string include) =>
            include.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || include.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }
}
