using MinRef.Projects;

namespace MinRef;

/// <summary>Walks a command line; <see cref="Value"/> takes the value of the option just read.</summary>
internal sealed class ArgReader(IReadOnlyList<string> args)
{
    private int _next;

    public string Current { get; private set; } = "";

    public bool IsOption => Current.StartsWith('-');

    public bool Next()
    {
        if (_next >= args.Count) return false;
        Current = args[_next++];
        return true;
    }

    public string Value() =>
        _next < args.Count ? args[_next++] : throw new UsageException($"{Current} needs a value");

    public UsageException Unknown() => new($"unknown option '{Current}'");
}

internal sealed class GenerateOptions
{
    /// <summary>Directories holding the real assemblies: what is read, and what may be trimmed.</summary>
    public List<string> ReferencesDirectories { get; } = [];

    /// <summary>Directories to resolve from but never trim: packages and the framework.</summary>
    public List<string> SearchDirectories { get; } = [];

    public string OutputDirectory { get; set; } = "";

    /// <summary>The consumers' compiled assemblies: what decides the surface.</summary>
    public List<string> Consumers { get; } = [];

    /// <summary>Assemblies to trim. Empty means every assembly in the references directories.</summary>
    public HashSet<string> Targets { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? KeepFile { get; set; }

    /// <summary>Pair typeof with string literals to find members named only through nameof.</summary>
    public bool ScanNameof { get; set; } = true;

    public static GenerateOptions Parse(IReadOnlyList<string> args)
    {
        var options = new GenerateOptions();

        for (var reader = new ArgReader(args); reader.Next();)
        {
            switch (reader.Current)
            {
                case "--refs": options.ReferencesDirectories.Add(reader.Value()); break;
                case "--search": options.SearchDirectories.Add(reader.Value()); break;
                case "--out": options.OutputDirectory = reader.Value(); break;
                case "--target": options.Targets.Add(reader.Value()); break;
                case "--keep": options.KeepFile = reader.Value(); break;
                case "--no-nameof-scan": options.ScanNameof = false; break;

                default:
                    if (reader.IsOption) throw reader.Unknown();
                    options.Consumers.Add(reader.Current);
                    break;
            }
        }

        if (options.ReferencesDirectories.Count == 0) throw new UsageException("--refs is required");
        if (options.ReferencesDirectories.FirstOrDefault(d => !Directory.Exists(d)) is string absent)
            throw new UsageException($"--refs directory not found: {absent}");
        if (options.OutputDirectory.Length == 0) throw new UsageException("--out is required");
        if (options.Consumers.Count == 0) throw new UsageException("at least one consumer assembly is required");
        if (options.Consumers.FirstOrDefault(c => !File.Exists(c)) is string missing)
            throw new UsageException($"assembly not found: {missing}");
        if (options.KeepFile != null && !File.Exists(options.KeepFile))
            throw new UsageException($"--keep file not found: {options.KeepFile}");

        return options;
    }

    /// <summary>
    /// These options as arguments again, paths relative to the output directory, so `regenerate`
    /// can replay them from there on any machine.
    /// </summary>
    public List<string> ToArgs()
    {
        string Relative(string path) => RepositoryFiles.Relative(OutputDirectory, path);

        List<string> args = ["--out", "."];

        foreach (var directory in ReferencesDirectories) args.AddRange(["--refs", Relative(directory)]);
        foreach (var directory in SearchDirectories) args.AddRange(["--search", Relative(directory)]);
        foreach (var target in Targets) args.AddRange(["--target", target]);

        if (KeepFile != null) args.AddRange(["--keep", Relative(KeepFile)]);
        if (!ScanNameof) args.Add("--no-nameof-scan");

        args.AddRange(Consumers.Select(Relative));
        return args;
    }
}

internal sealed class InitOptions
{
    /// <summary>
    /// What init saves in minref.args instead of assembly paths: regenerate asks MSBuild again on
    /// whatever machine it runs, so no machine's paths end up committed.
    /// </summary>
    public const string ProjectOption = "--project";

    /// <summary>The stubs directory; null for the default.</summary>
    public string? Out { get; private set; }

    /// <summary>Full paths. Empty means every project under the current directory.</summary>
    public List<string> Projects { get; } = [];

    /// <summary>Assemblies that stay ordinary, committed references.</summary>
    public HashSet<string> Excluded { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> Targets { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Full path.</summary>
    public string? KeepFile { get; private set; }

    /// <summary>"vs" or a path to MSBuild.exe; null builds with dotnet.</summary>
    public string? MSBuildTool { get; private set; }

    public bool ScanNameof { get; private set; } = true;

    public static InitOptions Parse(IReadOnlyList<string> args)
    {
        var options = new InitOptions();

        for (var reader = new ArgReader(args); reader.Next();)
        {
            switch (reader.Current)
            {
                case "--out": options.Out = reader.Value(); break;
                case ProjectOption: options.Projects.Add(Path.GetFullPath(reader.Value())); break;
                case "--exclude": options.Excluded.Add(reader.Value()); break;
                case "--target": options.Targets.Add(reader.Value()); break;
                case "--keep": options.KeepFile = Path.GetFullPath(reader.Value()); break;
                case "--msbuild": options.MSBuildTool = reader.Value(); break;
                case "--no-nameof-scan": options.ScanNameof = false; break;
                default: throw reader.Unknown();
            }
        }

        if (options.KeepFile != null && !File.Exists(options.KeepFile))
            throw new UsageException($"--keep file not found: {options.KeepFile}");

        return options;
    }

    /// <summary>What regenerate replays: the options and the projects, relative to the stubs directory.</summary>
    public List<string> ToArgs(string stubs, IEnumerable<string> projects)
    {
        List<string> args = [];

        foreach (var assembly in Excluded) args.AddRange(["--exclude", assembly]);
        if (MSBuildTool != null) args.AddRange(["--msbuild", MSBuildTool]);
        foreach (var target in Targets) args.AddRange(["--target", target]);
        if (KeepFile != null) args.AddRange(["--keep", RepositoryFiles.Relative(stubs, KeepFile)]);
        if (!ScanNameof) args.Add("--no-nameof-scan");

        foreach (var project in projects) args.AddRange([ProjectOption, RepositoryFiles.Relative(stubs, project)]);
        return args;
    }
}

internal sealed class VerifyOptions
{
    public required string Expected { get; init; }
    public required string Actual { get; init; }

    /// <summary>Assemblies to compare references into. Empty means all of them.</summary>
    public HashSet<string> Targets { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static VerifyOptions Parse(IReadOnlyList<string> args)
    {
        List<string> assemblies = [];
        List<string> targets = [];

        for (var reader = new ArgReader(args); reader.Next();)
        {
            if (reader.Current == "--target") targets.Add(reader.Value());
            else if (reader.IsOption) throw reader.Unknown();
            else assemblies.Add(reader.Current);
        }

        if (assemblies.Count != 2) throw new UsageException("verify takes exactly two assemblies");
        if (assemblies.FirstOrDefault(a => !File.Exists(a)) is string missing)
            throw new UsageException($"assembly not found: {missing}");

        var options = new VerifyOptions { Expected = assemblies[0], Actual = assemblies[1] };
        options.Targets.UnionWith(targets);
        return options;
    }
}
