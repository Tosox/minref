using System.Collections.Concurrent;
using System.Text.Json;
using System.Xml.Linq;
using Mono.Cecil;
using MinRef.Trimming;

namespace MinRef.Projects;

/// <summary>
/// Asks MSBuild what each project references, wherever those files live and however their
/// HintPaths are spelled - written directly, built from $(Properties), set in
/// Directory.Build.props, or the Include itself being the path.
/// </summary>
internal static class ConsumerProjects
{
    /// <summary>ECMA (mscorlib, System), Microsoft (framework), WPF and ASP.NET, netstandard, CoreLib.</summary>
    private static readonly HashSet<string> FrameworkKeys =
        ["b77a5c561934e089", "b03f5f7f11d50a3a", "31bf3856ad364e35", "cc7b13ffcd2ddd51", "7cec85d7bea7798e"];

    private static readonly ConcurrentDictionary<string, XDocument?> Preprocessed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every project at every target framework, keeping only projects with something to stub.</summary>
    /// <param name="targets">When not empty, the only assemblies to stub (--target).</param>
    /// <param name="excluded">Assemblies never stubbed (--exclude).</param>
    /// <param name="fromPackages">References skipped as restored packages, so "nothing to stub" can say why.</param>
    /// <param name="missing">References whose HintPath names no file, as "Identity: HintPath as written".</param>
    public static List<Consumer> Discover(IEnumerable<string> projects, string stubs, ICollection<string> targets,
                                          ICollection<string> excluded, out List<string> fromPackages, out List<string> missing)
    {
        var root = RepositoryFiles.RepositoryRoot(stubs);
        var consumers = MSBuild.InParallel(projects, p => Evaluate(root, stubs, p, targets).ToList()).SelectMany(c => c).ToList();
        fromPackages = consumers.SelectMany(c => c.FromPackages).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        missing = consumers.SelectMany(c => c.Missing).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        foreach (var consumer in consumers)
        {
            if (targets.Count > 0) consumer.References.RemoveAll(r => !targets.Contains(r.Assembly));
            consumer.References.RemoveAll(r => excluded.Contains(r.Assembly));
        }

        // A project with nothing to stub at one framework may still need the stubs at another.
        var used = consumers.Where(c => c.References.Count > 0).Select(c => c.Project).ToHashSet();
        return consumers.Where(c => used.Contains(c.Project)).ToList();
    }

    /// <summary>
    /// Takes out references merged into a project's output after compiling (ILRepack, ILMerge) and
    /// returns their names. The output then defines the library's types itself and no longer
    /// references it; the library ships inside the output, so it must stay real - a CI build would
    /// merge the stub, `throw null` and all. Call after the real build.
    /// </summary>
    public static List<string> RemoveMerged(List<Consumer> consumers)
    {
        var merged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var consumer in consumers.Where(c => File.Exists(c.TargetPath)))
        {
            using var output = ModuleDefinition.ReadModule(consumer.TargetPath);
            var referenced = new HashSet<string>(output.AssemblyReferences.Select(r => r.Name), StringComparer.OrdinalIgnoreCase);
            var defined = new HashSet<string>(output.Types.Select(t => t.FullName), StringComparer.Ordinal);

            foreach (var reference in consumer.References.Where(r => !referenced.Contains(r.Assembly) && !merged.Contains(r.Assembly)))
            {
                try
                {
                    using var library = ModuleDefinition.ReadModule(reference.File);
                    if (library.Types.Any(t => t.IsPublic && defined.Contains(t.FullName))) merged.Add(reference.Assembly);
                }
                catch (BadImageFormatException) { }
            }
        }

        foreach (var consumer in consumers) consumer.References.RemoveAll(r => merged.Contains(r.Assembly));
        return merged.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Records where the built project found every reference, so those assemblies can be read
    /// without being trimmed. Call after a build, once restore has run.
    /// </summary>
    public static void ResolveSearchDirectories(Consumer consumer)
    {
        var result = MSBuild.Run(
        [
            "msbuild", consumer.Project, "-p:Configuration=Release", "-t:ResolveReferences",
            "-p:BuildProjectReferences=false", "-getItem:ReferencePath", "-getItem:ReferenceCopyLocalPaths",
            "-getProperty:TargetPath", .. consumer.FrameworkArgs,
        ]);
        if (result.Code != 0) return;   // only helps reading attributes; the build itself succeeded

        var json = JsonDocument.Parse(result.Stdout).RootElement;
        consumer.Compiled = FullPaths(MSBuild.Items(json, "ReferencePath")).ToList();
        consumer.SearchDirectories = consumer.Compiled
            .Select(Path.GetDirectoryName)
            .OfType<string>()
            .Where(d => d.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var file in FullPaths(MSBuild.Items(json, "ReferenceCopyLocalPaths")))
            consumer.CopyLocal.Add(Path.GetFullPath(file));
    }

    private static IEnumerable<string> FullPaths(IEnumerable<JsonElement> items) =>
        items.Select(i => MSBuild.Metadata(i, "FullPath")).Where(p => p.Length > 0);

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

    private static JsonElement Query(string project, string? framework)
    {
        List<string> args =
        [
            "-p:Configuration=Release",
            "-getProperty:TargetPath", "-getProperty:TargetFramework", "-getProperty:TargetFrameworks",
            "-getProperty:TargetFrameworkVersion", "-getItem:Reference",
            "-getItem:EmbeddedResource", "-getItem:Content", "-getItem:None",
        ];
        if (framework != null) args.Add("-p:TargetFramework=" + framework);

        return MSBuild.Evaluate(project, args);
    }

    /// <summary>
    /// The target framework moniker. An old-style (non-SDK) project has only TargetFrameworkVersion
    /// - v4.7.2 is net472 - and those only ever target .NET Framework.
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
            .Where(i => MSBuild.Metadata(i, "CopyToOutputDirectory") is "Always" or "PreserveNewest");
        foreach (var file in FullPaths(MSBuild.Items(json, "EmbeddedResource").Concat(copied)))
            consumer.Shipped.Add(Path.GetFullPath(file));

        foreach (var item in MSBuild.Items(json, "Reference"))
        {
            // A HintPath, or the Include itself as a path: <Reference Include="..\lib\*.dll" /> is one item per file.
            var identity = MSBuild.Metadata(item, "Identity");
            var hint = MSBuild.Metadata(item, "HintPath");
            var isPath = hint.Length == 0 && IsAssemblyPath(identity);
            if (isPath) hint = identity;
            if (hint.Length == 0) continue;

            var file = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project)!, hint));
            if (RepositoryFiles.IsInside(file, stubs)) continue;
            if (!File.Exists(file))
            {
                if (!IsPackageCache(file)) consumer.Missing.Add($"{identity}: {WrittenHintPath(project, identity) ?? hint}");
                continue;
            }
            if (IsPackageCache(file)) { consumer.FromPackages.Add(file); continue; }

            AssemblyNameReference assembly;
            try { using var read = AssemblyDefinition.ReadAssembly(file); assembly = AssemblyNameReference.Parse(read.Name.FullName); }
            catch (BadImageFormatException) { continue; }
            if (IsFramework(assembly) && !targets.Contains(assembly.Name)) continue;

            // Embedded interop types (NoPIA) are never stubbed: the compiler copies the COM interfaces
            // into the consumer, and COM calls by vtable slot, so they must come whole from the real one.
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

    /// <summary>
    /// How MinRef.props finds the real file. A HintPath built from a property ($(GameDir)\...) is
    /// kept as written, so it follows each machine's setting. Otherwise the resolved path: relative
    /// to the props file when inside the repository, so it holds on every clone. A HintPath using
    /// $(MSBuildThisFile...) is never kept as written - in MinRef.props it would name MinRef.props.
    /// </summary>
    private static string Probe(string root, string stubs, string file, string? written)
    {
        if (written != null && written.TrimStart().StartsWith("$(") &&
            !written.Contains("MSBuildThisFile", StringComparison.OrdinalIgnoreCase))
            return written.Trim();
        if (!RepositoryFiles.IsInside(file, root)) return file;
        return "$(MSBuildThisFileDirectory)" + RepositoryFiles.Relative(stubs, file);
    }

    /// <summary>
    /// The HintPath as written, before evaluation: from the project file, or failing that from
    /// whatever it imports (a Directory.Build.props, say).
    /// </summary>
    private static string? WrittenHintPath(string project, string identity) =>
        HintPath(XDocument.Load(project), identity) ??
        (PreprocessedProject(project) is { } document ? HintPath(document, identity) : null);

    private static string? HintPath(XDocument document, string identity) =>
        document.Descendants()
            .Where(e => e.Name.LocalName == "Reference" &&
                        string.Equals((string?)e.Attribute("Include"), identity, StringComparison.OrdinalIgnoreCase))
            .Select(e => (string?)e.Attribute("HintPath") ?? (string?)e.Elements().FirstOrDefault(h => h.Name.LocalName == "HintPath"))
            .FirstOrDefault(h => h != null);

    /// <summary>
    /// References added inside a target exist only once the build runs, after the evaluation MinRef
    /// reads. Found here only so that the failure can say why. The SDK's own targets add references
    /// too, but from item lists (@(...)), never by name with a HintPath.
    /// </summary>
    public static List<(string Project, string Target)> ReferencesInTargets(IEnumerable<string> projects) =>
        projects
            .SelectMany(project => (PreprocessedProject(project)?.Descendants() ?? [])
                .Where(e => e.Name.LocalName == "Reference" && !((string?)e.Attribute("Include") ?? "@(").StartsWith("@("))
                .Where(e => e.Attribute("HintPath") != null || e.Elements().Any(h => h.Name.LocalName == "HintPath"))
                .Select(e => e.Ancestors().FirstOrDefault(a => a.Name.LocalName == "Target"))
                .OfType<XElement>()
                .Select(target => (project, (string?)target.Attribute("Name") ?? "")))
            .Distinct()
            .ToList();

    /// <summary>
    /// The file to import MinRef.props at the end of, when one of <paramref name="identities"/> is
    /// defined after the project body - in Directory.Build.targets or a file it imports - where an
    /// import in the project itself would run before the reference exists. Null when every one is
    /// defined in time.
    /// </summary>
    public static string? DefinedAfterBody(string root, string project, ISet<string> identities)
    {
        var document = PreprocessedProject(project);
        if (document?.Root == null) return null;

        // The stack of files being imported at each node; the project's own elements sit outside all of them.
        List<string> imports = [];
        List<(string? File, int Position)> definitions = [];
        var bodyEnd = -1;
        var position = 0;
        foreach (var node in document.Root.DescendantNodes())
        {
            position++;
            if (node is XComment comment)
            {
                if (!IsImportMarker(comment, out var opened)) continue;
                if (opened != null) imports.Add(opened);
                else if (imports.Count > 0) imports.RemoveAt(imports.Count - 1);
                continue;
            }

            if (node is not XElement element) continue;
            if (imports.Count == 0) { bodyEnd = position; continue; }

            if (element.Name.LocalName == "Reference" && identities.Contains((string?)element.Attribute("Include") ?? "") &&
                !element.Ancestors().Any(a => a.Name.LocalName == "Target"))
                definitions.Add((imports.LastOrDefault(i => File.Exists(i) && RepositoryFiles.IsInside(i, root)), position));
        }

        // The last one after the body: imported at that file's end, MinRef.props follows every earlier one too.
        return definitions.Where(d => d.Position > bodyEnd && d.File != null).Select(d => d.File).LastOrDefault();
    }

    /// <summary>
    /// `msbuild -pp` brackets each import with comments: one holding the `&lt;Import Project=...&gt;`
    /// element and, on the next line, the imported file's full path; and a closing `&lt;/Import&gt;`.
    /// </summary>
    /// <param name="opened">The imported file for an opening marker, null for a closing one.</param>
    private static bool IsImportMarker(XComment comment, out string? opened)
    {
        opened = null;
        var lines = comment.Value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var marker = Array.FindIndex(lines, l => l.StartsWith("<Import Project=") || l == "</Import>");
        if (marker < 0 || marker + 1 >= lines.Length) return false;

        if (lines[marker] != "</Import>") opened = lines[marker + 1];
        return true;
    }

    /// <summary>The project with every import inlined (`msbuild -pp`), read once per project; null when that fails.</summary>
    private static XDocument? PreprocessedProject(string project) =>
        Preprocessed.GetOrAdd(project, static project =>
        {
            var file = Path.Combine(Path.GetTempPath(), "minref-pp-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                return MSBuild.Run(["msbuild", project, "-p:Configuration=Release", "-pp:" + file]).Code == 0
                    ? XDocument.Load(file)
                    : null;
            }
            finally
            {
                try { File.Delete(file); } catch (IOException) { }
            }
        });

    /// <summary>
    /// The base class library a target framework already provides; stubbing it would shadow the real
    /// one. Told apart by signing key, not by name: a vendor's Microsoft.Office.Interop.Excel is no
    /// framework's, while Unity's and Mono's mscorlib and System.* carry the same keys as .NET's.
    /// </summary>
    private static bool IsFramework(AssemblyNameReference assembly) =>
        assembly.Name is "mscorlib" or "netstandard" || FrameworkKeys.Contains(assembly.PublicKeyTokenHex());

    /// <summary>packages.config-style HintPaths point into a restored packages folder, which CI restores too.</summary>
    private static bool IsPackageCache(string file) =>
        file.Split(Path.DirectorySeparatorChar).Any(part => part.Equals("packages", StringComparison.OrdinalIgnoreCase));

    private static bool IsAssemblyPath(string include) =>
        include.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || include.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
}
