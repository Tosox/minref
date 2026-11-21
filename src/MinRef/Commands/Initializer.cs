using System.Text;
using MinRef.Projects;

namespace MinRef.Commands;

/// <summary>
/// init: the one-time switch from building against real reference assemblies to building against
/// committed stubs, run in a repository root. It ends by proving the switch - each project is
/// rebuilt against the stubs alone and verified against its real build.
/// </summary>
internal static class Initializer
{
    private static readonly string[] ProjectExtensions = [".csproj", ".vbproj", ".fsproj"];

    public static int Run(InitOptions options)
    {
        var root = Directory.GetCurrentDirectory();
        var stubs = Path.GetFullPath(options.Out ?? "Stubs");
        if (Directory.Exists(stubs) && !File.Exists(Path.Combine(stubs, Generator.ArgsFile)))
            return Program.Fail($"{stubs} exists and was not written by MinRef; move it out of the way or pass --out");

        if (options.Projects.FirstOrDefault(p => !File.Exists(p)) is { } absent)
            return Program.Fail($"project not found: {absent}");
        if (options.MSBuildTool != null && MSBuild.Use(options.MSBuildTool) is { } unusable)
            return Program.Fail(unusable);

        var projects = options.Projects.Count > 0 ? options.Projects : FindProjects(root, stubs);
        var consumers = ConsumerProjects.Discover(projects, stubs, options.Targets, options.Excluded, out var fromPackages, out var missing);

        // Projects in git submodules are another repository's files: edits there could not be committed here.
        var inSubmodules = consumers.Where(c => RepositoryFiles.SubmoduleOf(root, c.Project) != null).ToList();
        consumers.RemoveAll(inSubmodules.Contains);
        if (consumers.Count == 0) return Program.Fail(ExplainNothingToStub(root, projects, inSubmodules, fromPackages, missing));

        if (consumers.GroupBy(c => c.TargetPath, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } shared)
            return Program.Fail($"{string.Join(" and ", shared.Select(c => c.Framework))} of {Path.GetFileName(shared.First().Project)} " +
                                $"both build to {shared.Key}. Multi-targeting needs AppendTargetFrameworkToOutputPath left on.");

        // The real build: the baseline the stubs must reproduce, and what they are generated from.
        foreach (var project in consumers.Select(c => c.Project).Distinct())
            if (!MSBuild.Build(project, "Release")) return ExitCode.Failed;

        if (consumers.FirstOrDefault(c => !File.Exists(c.TargetPath)) is { } unbuilt)
            return Program.Fail($"{unbuilt.Project} built, but {unbuilt.TargetPath} is not there");

        var merged = ConsumerProjects.RemoveMerged(consumers);
        if (merged.Count > 0)
            Console.WriteLine($"merged into a build output (ILRepack/ILMerge), so kept real and committed: {string.Join(", ", merged)}");

        // Debug outputs built here are compared against in the proof, so the directory lives until the end.
        using var scratch = new ScratchDirectory();
        Regenerator.BuildDebug(consumers, scratch.Path, restore: true);

        var generated = Regenerator.Generate(consumers, stubs, options);
        if (generated != ExitCode.Ok) return generated;

        if (WireUp(root, stubs, consumers) is { } problem) return Program.Fail(problem);

        // Every real assembly stops being committed - except those the build also ships.
        var shipped = new HashSet<string>(consumers.SelectMany(c => c.Shipped), StringComparer.OrdinalIgnoreCase);
        var files = consumers.SelectMany(c => c.References).Select(r => r.File).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var untracked = RepositoryFiles.IgnoredPaths(root, files.Where(f => !shipped.Contains(f))).ToList();
        RepositoryFiles.SetGitignoreBlock(Path.Combine(root, ".gitignore"), untracked);

        if (!StubProof.Run(consumers, options.KeepFile)) return ExitCode.Failed;

        PrintNextSteps(untracked, files.Where(shipped.Contains).Select(f => RepositoryFiles.Relative(root, f)).ToList());
        WarnCopyLocal(consumers, shipped);
        WarnSubmodules(root, inSubmodules, files.Where(f => !shipped.Contains(f) && RepositoryFiles.IsInside(f, root)));
        return ExitCode.Ok;
    }

    private static List<string> FindProjects(string root, string stubs) =>
        Directory.EnumerateFiles(root, "*.*proj", SearchOption.AllDirectories)
            .Where(p => ProjectExtensions.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase))
            .Where(p => !RepositoryFiles.IsBuildOutput(root, p) && !RepositoryFiles.IsInside(p, stubs))
            .ToList();

    /// <summary>Why no project is left to switch: the likeliest cause first.</summary>
    private static string ExplainNothingToStub(string root, List<string> projects, List<Consumer> inSubmodules, List<string> fromPackages,
                                               List<string> missing)
    {
        if (inSubmodules.Count > 0)
            return "the only projects referencing assemblies by HintPath are in git submodules, which belong to other " +
                   "repositories - init does not change those: " +
                   string.Join(", ", inSubmodules.Select(c => Path.GetRelativePath(root, c.Project)).Distinct());

        // A HintPath built from a property that is not set here, $(GameDir)\..., points nowhere.
        if (missing.Count > 0)
            return "the HintPaths of these references point to files that do not exist - is the property they use set on this machine?\n" +
                   string.Concat(missing.Take(5).Select(m => $"         {m}\n")) +
                   (missing.Count > 5 ? $"         and {missing.Count - 5} more\n" : "") +
                   "       Set it (in Directory.Build.props, say) so the real assemblies are found, and rerun init.";

        // packages.config projects: every HintPath points into a packages folder.
        if (fromPackages.Count > 0)
            return "nothing to stub: every assembly referenced by HintPath comes from a restored NuGet packages folder " +
                   $"({string.Join(", ", fromPackages.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Take(4))}" +
                   $"{(fromPackages.Count > 4 ? ", ..." : "")}), which a CI restore fills too.";

        var inTargets = ConsumerProjects.ReferencesInTargets(projects);
        if (inTargets.Count > 0)
        {
            var message = new StringBuilder(
                "the references are added inside a target, which runs during the build - after the evaluation " +
                "MinRef reads, so it sees none of them:\n");
            foreach (var target in inTargets.GroupBy(r => r.Target))
                message.Append($"         target {target.Key} in {string.Join(", ", target.Select(r => Path.GetFileName(r.Project)).Take(3))}")
                       .Append(target.Count() > 3 ? $" and {target.Count() - 3} more" : "")
                       .Append('\n');
            return message.Append("       Declare them outside the target, in a top-level ItemGroup (a property can still compute the path), and rerun init.")
                          .ToString();
        }

        return "no project here references an assembly by HintPath, so there is nothing to stub. " +
               "(Already switched? The real assemblies must be on disk for init to see them.)";
    }

    /// <summary>Imports MinRef.props into each project and checks that both modes resolve as intended.</summary>
    /// <returns>What is wrong, or null.</returns>
    private static string? WireUp(string root, string stubs, List<Consumer> consumers)
    {
        var props = Path.Combine(stubs, PropsWriter.FileName);
        var projects = consumers.Select(c => c.Project).Distinct().ToList();

        // Into the project - or, when a reference is defined after the project body, the end of the
        // file defining it: an import in the project would run before that reference exists.
        var importInto = MSBuild.InParallel(projects, project =>
        {
            var identities = consumers.Where(c => c.Project == project).SelectMany(c => c.References).Select(r => r.Identity);
            return ConsumerProjects.DefinedAfterBody(root, project, identities.ToHashSet(StringComparer.OrdinalIgnoreCase)) ?? project;
        });
        foreach (var file in importInto)
            if (RepositoryFiles.AddImport(file, props))
                Console.WriteLine($"imported {PropsWriter.FileName} into {Path.GetRelativePath(root, file)}");

        // With the real files on disk the projects must still use them, or this machine would
        // quietly build against the stubs.
        var stubbed = MSBuild.InParallel(consumers, c => StubReferenceInRealMode(c, stubs));
        for (var i = 0; i < consumers.Count; i++)
            if (stubbed[i] is { } stub)
                return $"{consumers[i].Project} builds against {stub} although its real assemblies are on disk: " +
                       $"a path {PropsWriter.FileName} checks does not exist when the project is built.";

        // And in stub mode no reference may still name a real file: the stub build would compile
        // against the real assembly, and verify.
        var strays = MSBuild.InParallel(consumers, RealReferenceInStubMode);
        for (var i = 0; i < consumers.Count; i++)
            if (strays[i] is { } stray)
                return $"{consumers[i].Project} still references {stray} when building against the stubs: " +
                       $"{PropsWriter.FileName} is imported before that reference is defined, in a file imported after " +
                       "the project and outside the repository (a Directory.Build.targets above it?). Move the " +
                       $"reference into the repository, or import {PropsWriter.FileName} at the end of that file.";

        return null;
    }

    /// <summary>A stub that an ordinary evaluation references, or null.</summary>
    private static string? StubReferenceInRealMode(Consumer consumer, string stubs)
    {
        var json = MSBuild.Evaluate(consumer.Project, ["-p:Configuration=Release", "-getItem:Reference", .. consumer.FrameworkArgs]);
        return MSBuild.Items(json, "Reference")
            .SelectMany(item => new[] { MSBuild.Metadata(item, "HintPath"), MSBuild.Metadata(item, "FullPath") })
            .FirstOrDefault(path => path.Length > 0 && Path.IsPathRooted(path) && RepositoryFiles.IsInside(path, stubs));
    }

    /// <summary>A real file that a stub-mode evaluation still references, or null.</summary>
    private static string? RealReferenceInStubMode(Consumer consumer)
    {
        var real = new HashSet<string>(consumer.References.Where(r => r.Stub != null).Select(r => Path.GetFullPath(r.File)),
                                       StringComparer.OrdinalIgnoreCase);
        var json = MSBuild.Evaluate(consumer.Project,
            ["-p:Configuration=Release", "-p:MinRefUseReal=false", "-getItem:Reference", .. consumer.FrameworkArgs]);

        var directory = Path.GetDirectoryName(consumer.Project)!;
        foreach (var item in MSBuild.Items(json, "Reference"))
        {
            var hint = MSBuild.Metadata(item, "HintPath");
            if (hint.Length > 0 && Path.GetFullPath(Path.Combine(directory, hint)) is var hinted && real.Contains(hinted)) return hinted;

            var full = MSBuild.Metadata(item, "FullPath");
            if (real.Contains(full)) return full;
        }
        return null;
    }

    private static void PrintNextSteps(List<string> untracked, List<string> shipped)
    {
        Console.WriteLine("Done - the stub build matches the real one. Commit Stubs/ and the project changes.");

        if (untracked.Count > 0)
        {
            Console.WriteLine("To stop committing the real assemblies:");
            Console.WriteLine();
            Console.WriteLine("  git rm -r --cached " + string.Join(" ", untracked.Select(p => $"\"{p.TrimStart('/')}\"")));
            Console.WriteLine();
            Console.WriteLine("They stay in git history until you rewrite it (git filter-repo --invert-paths --path <each>).");
        }

        if (shipped.Count > 0)
        {
            Console.WriteLine("These stay committed - the build also ships them (embedded, or copied to the output):");
            foreach (var file in shipped) Console.WriteLine("  " + file);
        }

        Console.WriteLine("Local Release builds now refresh the stubs; commit them whenever they change.");
    }

    /// <summary>
    /// The one difference a stub build has besides the stubs: the real build copies a reference
    /// into its output unless Private is false, a stub build copies nothing. Fine for what a host
    /// provides at run time, a loss for a library the release bundles - only the user knows which.
    /// </summary>
    private static void WarnCopyLocal(List<Consumer> consumers, HashSet<string> shipped)
    {
        var copied = SortedNames(consumers.SelectMany(c => c.References.Where(r => c.CopyLocal.Contains(r.File) && !shipped.Contains(r.File))));
        if (copied.Count == 0) return;

        Console.Error.WriteLine();
        Console.Error.WriteLine("warning: the real build copies these into its output (their Private is not false); a build against");
        Console.Error.WriteLine("         the stubs - CI - will not:");
        Console.Error.WriteLine("           " + string.Join(", ", copied));
        Console.Error.WriteLine("         Provided at run time (by a game or host)? Set Private=false on them and this goes away.");
        Console.Error.WriteLine("         Shipped with your release? Keep them out of the stubs, and committed:");
        Console.Error.WriteLine("           dotnet minref init " + ExcludeArgs(copied));
    }

    /// <summary>
    /// Projects in git submodules were left alone. That matters when they compile against an
    /// assembly this init stops committing: CI checks the submodule out unchanged and no longer
    /// finds it.
    /// </summary>
    private static void WarnSubmodules(string root, List<Consumer> inSubmodules, IEnumerable<string> untracked)
    {
        if (inSubmodules.Count == 0) return;

        var removed = new HashSet<string>(untracked.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        var projects = inSubmodules.Select(c => Path.GetRelativePath(root, c.Project)).Distinct();
        var needed = SortedNames(inSubmodules.SelectMany(c => c.References).Where(r => removed.Contains(Path.GetFullPath(r.File))));

        Console.WriteLine();
        Console.WriteLine("Left as they are - in git submodules, so another repository's files: " + string.Join(", ", projects));
        if (needed.Count == 0) return;

        Console.Error.WriteLine("warning: they compile against assemblies init stops committing here, so CI - which checks them out");
        Console.Error.WriteLine("         unchanged - cannot build them:");
        Console.Error.WriteLine("           " + string.Join(", ", needed));
        Console.Error.WriteLine("         Keep those committed, or change the submodule in its own repository:");
        Console.Error.WriteLine("           dotnet minref init " + ExcludeArgs(needed));
    }

    private static List<string> SortedNames(IEnumerable<StubbedReference> references) =>
        references.Select(r => r.Assembly).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();

    private static string ExcludeArgs(IEnumerable<string> assemblies) => string.Join(" ", assemblies.Select(a => "--exclude " + a));
}
