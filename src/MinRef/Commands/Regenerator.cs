using MinRef.Projects;
using MinRef.Trimming;

namespace MinRef.Commands;

/// <summary>
/// Keeps committed stubs current: replays what minref.args recorded. For stubs made by init that
/// means asking MSBuild again what the projects reference and reading their latest outputs. It
/// runs after every local Release build, so anything not ready yet is a reason to skip, not to fail.
/// </summary>
internal static class Regenerator
{
    public static int Run(IReadOnlyList<string> args)
    {
        if (args.Count > 1) throw new UsageException("regenerate takes at most one directory");

        var directory = args.Count == 1 ? args[0] : "Stubs";
        var file = Path.Combine(directory, Generator.ArgsFile);
        if (!File.Exists(file)) throw new UsageException($"{file} not found - run init or generate first");

        // The saved paths are relative to the stubs directory.
        var stubs = Path.GetFullPath(directory);
        Environment.CurrentDirectory = stubs;
        var saved = File.ReadAllLines(Generator.ArgsFile).Where(l => l.Length > 0).ToList();

        // A parallel build ends every project with a regenerate of the same stubs. One at a time:
        // the next one finds the stubs current.
        using var mutex = new Mutex(false, "MinRef-" + RegenerateStamp.Key(stubs));
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromMinutes(5)))
            {
                Console.Error.WriteLine("warning: another regenerate of these stubs has run for 5 minutes; skipped");
                return ExitCode.Ok;
            }
        }
        catch (AbandonedMutexException) { }   // its holder died mid-run; the mutex is ours now

        try
        {
            return saved.Contains(InitOptions.ProjectOption)
                ? FromProjects(saved, stubs)
                : Generator.Run(GenerateOptions.Parse(saved));
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static int FromProjects(List<string> saved, string stubs)
    {
        if (RegenerateStamp.IsCurrent(stubs)) return Skip("stubs are up to date");

        var options = InitOptions.Parse(saved);
        if (options.MSBuildTool != null && MSBuild.Use(options.MSBuildTool) is { } unusable) return Skip("skipped: " + unusable);

        var consumers = ConsumerProjects.Discover(options.Projects, stubs, options.Targets, options.Excluded, out _, out _);
        if (consumers.Count == 0) return Skip("no real assemblies on disk - nothing to regenerate from");

        if (consumers.FirstOrDefault(c => !File.Exists(c.TargetPath)) is { } unbuilt)
            return Skip($"skipped: {Path.GetFileName(unbuilt.TargetPath)} is not built yet");

        ConsumerProjects.RemoveMerged(consumers);

        // No restore: this runs inside the Release build that triggered it, which has restored.
        using var scratch = new ScratchDirectory();
        BuildDebug(consumers, scratch.Path, restore: false);
        return Generate(consumers, stubs, options);
    }

    private static int Skip(string reason)
    {
        Console.WriteLine(reason);
        return ExitCode.Ok;
    }

    /// <summary>
    /// Builds each consumer in Debug, so that build is read as well. [Conditional("DEBUG")] calls
    /// (Debug.Assert) leave nothing in a Release build, arguments included, yet the compiler binds
    /// those arguments; the same goes for #if DEBUG code. Best effort: a project that does not
    /// build in Debug still gets stubs for Release.
    /// </summary>
    public static void BuildDebug(List<Consumer> consumers, string scratch, bool restore)
    {
        var properties = MSBuild.InParallel(consumers, c =>
            MSBuild.GetProperties(c.Project, "Debug", ["TargetPath", "DebugType"], c.FrameworkArgs));

        for (var i = 0; i < consumers.Count; i++)
        {
            var consumer = consumers[i];

            // In place, where the project's own build steps expect the output - unless Debug builds
            // to the same file as Release, which MinRef still has to read.
            var inPlace = properties[i]["TargetPath"];
            var shared = inPlace.Length == 0 || string.Equals(inPlace, consumer.TargetPath, StringComparison.OrdinalIgnoreCase);
            var output = Path.Combine(scratch, i.ToString());

            List<string> args = ["build", consumer.Project, "-c", "Debug", "-nologo", "-v", "q", .. consumer.FrameworkArgs];
            if (shared) args.AddRange(["-o", output]);
            if (!restore) args.Add("--no-restore");

            // A portable PDB holds the using directives, so one replaces a Windows PDB. Never added
            // where there is none: without debug information the compiler emits different Debug IL.
            var debugType = properties[i]["DebugType"];
            if (debugType.Equals("full", StringComparison.OrdinalIgnoreCase) || debugType.Equals("pdbonly", StringComparison.OrdinalIgnoreCase))
                args.Add("-p:DebugType=portable");

            var built = shared ? Path.Combine(output, Path.GetFileName(consumer.TargetPath)) : inPlace;
            if (MSBuild.Run(args).Code == 0 && File.Exists(built))
            {
                consumer.DebugTargetPath = built;
                consumer.DebugInScratch = shared;
            }
            else
            {
                Console.Error.WriteLine($"warning: {Path.GetFileName(consumer.Project)} does not build in Debug; the stubs cover its Release build only");
            }
        }
    }

    /// <summary>Generates the stubs, then what depends on them: the props, the saved options and the stamp.</summary>
    public static int Generate(List<Consumer> consumers, string stubs, InitOptions options)
    {
        MSBuild.ForEachInParallel(consumers, ConsumerProjects.ResolveSearchDirectories);

        var references = consumers.SelectMany(c => c.References).ToList();
        var referenceDirectories = references.Select(r => Path.GetDirectoryName(r.File)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var generate = new GenerateOptions { OutputDirectory = stubs, KeepFile = options.KeepFile, ScanNameof = options.ScanNameof };
        generate.ReferencesDirectories.AddRange(referenceDirectories);
        generate.SearchDirectories.AddRange(
            consumers.SelectMany(c => c.SearchDirectories).Distinct(StringComparer.OrdinalIgnoreCase).Except(referenceDirectories));
        generate.Targets.UnionWith(options.Targets.Count > 0 ? options.Targets : references.Select(r => r.Assembly));
        generate.Consumers.AddRange(consumers.SelectMany(c => c.Outputs).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase));
        generate.Consumers.AddRange(CompiledAgainstTargets(consumers, references));

        var code = Generator.Run(generate, saveArgs: false);
        if (code != ExitCode.Ok) return code;

        // One props entry per reference per project and framework; PropsWriter merges those that agree.
        var entries = references
            .GroupBy(r => r.Identity + "|" + r.Project + "|" + r.Framework, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(r => r.Identity, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Project, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Framework, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var entry in entries)
            entry.Stub = Generator.FindStub(stubs, entry.Assembly, entry.Version, Path.GetFileName(entry.File));
        RepositoryFiles.WriteIfChanged(Path.Combine(stubs, PropsWriter.FileName), PropsWriter.Write(entries));

        var projects = consumers.Select(c => c.Project).Distinct();
        RepositoryFiles.WriteIfChanged(Path.Combine(stubs, Generator.ArgsFile), options.ToArgs(stubs, projects));

        // Last, once every stub file is written: the stamp records them too.
        IEnumerable<string> keepFile = options.KeepFile != null ? [options.KeepFile] : [];
        RegenerateStamp.Record(stubs, [.. consumers.Select(c => c.TargetPath), .. references.Select(r => r.File), .. keepFile]);

        return ExitCode.Ok;
    }

    /// <summary>
    /// Libraries the consumers compile against that are not stubbed, yet reference a target
    /// themselves - a NuGet package built against the game, an --exclude'd DLL. The compiler reads
    /// their signatures while binding the consumer and loads the target types those name (to rule
    /// out an overload, say), though the consumer's IL never mentions them. So they are read as
    /// consumers too.
    /// </summary>
    private static IEnumerable<string> CompiledAgainstTargets(List<Consumer> consumers, List<StubbedReference> references)
    {
        var stubbed = new HashSet<string>(references.Select(r => Path.GetFullPath(r.File)), StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(references.Select(r => r.Assembly), StringComparer.OrdinalIgnoreCase);
        var outputs = new HashSet<string>(consumers.SelectMany(c => c.Outputs), StringComparer.OrdinalIgnoreCase);

        foreach (var file in consumers.SelectMany(c => c.Compiled).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (stubbed.Contains(file) || outputs.Contains(file) || !File.Exists(file)) continue;

            bool referencesTarget;
            try { referencesTarget = ReferenceResolver.Read(file).MainModule.AssemblyReferences.Any(a => targets.Contains(a.Name)); }
            catch (BadImageFormatException) { continue; }
            if (referencesTarget) yield return file;
        }
    }
}
