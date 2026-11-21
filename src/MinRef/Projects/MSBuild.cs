using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace MinRef.Projects;

/// <summary>Runs builds and evaluations, and reads what `-getProperty` / `-getItem` print.</summary>
internal static class MSBuild
{
    /// <summary>MSBuild.exe to run instead of the dotnet CLI (init --msbuild); null for dotnet.</summary>
    private static string? _executable;

    private static readonly ConcurrentDictionary<string, string?> Solutions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Builds with MSBuild.exe from here on: a path, or "vs" for the newest Visual Studio's. For
    /// projects only it can build (binary .resx in old-style projects, T4 templates).
    /// </summary>
    /// <returns>Why it cannot be used, or null.</returns>
    public static string? Use(string value)
    {
        _executable = Locate(value);
        if (_executable != null) return null;

        return value.Equals("vs", StringComparison.OrdinalIgnoreCase)
            ? "--msbuild vs: no Visual Studio with MSBuild found (vswhere)"
            : $"--msbuild: {value} not found";
    }

    public static bool Build(string project, string configuration, params string[] extra) =>
        Build(project, configuration, out _, extra);

    /// <param name="output">What the build printed - the compiler errors, when it failed.</param>
    public static bool Build(string project, string configuration, out string output, params string[] extra)
    {
        var stubs = extra.Contains("-p:MinRefUseReal=false");
        Console.WriteLine($"building {Path.GetFileName(project)} {configuration}{(stubs ? " against the stubs" : "")}");

        var result = Run(["build", project, "-c", configuration, "-nologo", "-v", "q", .. extra]);
        output = result.Output;
        if (result.Code == 0) return true;

        Console.Error.WriteLine(result.Output);
        Console.Error.WriteLine($"error: build failed: {project}");
        return false;
    }

    /// <summary>Evaluates a project and returns the JSON that -getProperty / -getItem print.</summary>
    public static JsonElement Evaluate(string project, IEnumerable<string> args)
    {
        var result = Run(["msbuild", project, .. args]);
        if (result.Code != 0) throw new InvalidOperationException($"could not evaluate {project}:\n{result.Output}");
        return JsonDocument.Parse(result.Stdout).RootElement;
    }

    /// <summary>Several properties from one evaluation: each evaluation costs a process start.</summary>
    public static Dictionary<string, string> GetProperties(string project, string configuration, IReadOnlyCollection<string> names,
                                                           params string[] extra)
    {
        // MSBuildProjectName as well: MSBuild prints a lone property as bare text rather than JSON.
        var json = Evaluate(project,
            ["-p:Configuration=" + configuration, "-getProperty:MSBuildProjectName", .. names.Select(n => "-getProperty:" + n), .. extra]);
        return names.ToDictionary(n => n, n => Property(json, n));
    }

    /// <summary>
    /// Runs evaluations side by side, results in order: they only read, each in its own process.
    /// Builds stay one at a time - they share outputs and project references.
    /// </summary>
    public static List<TResult> InParallel<T, TResult>(IEnumerable<T> items, Func<T, TResult> evaluate)
    {
        var list = items.ToList();
        var results = new TResult[list.Count];
        try
        {
            Parallel.For(0, list.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8) },
                         i => results[i] = evaluate(list[i]));
        }
        catch (AggregateException e)
        {
            // The first failure as itself: "One or more errors occurred" says nothing.
            ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw();
        }
        return [.. results];
    }

    public static void ForEachInParallel<T>(IEnumerable<T> items, Action<T> evaluate) =>
        InParallel(items, item => { evaluate(item); return true; });

    /// <summary>Runs `dotnet build ...` or `dotnet msbuild ...`, with the project as the second argument.</summary>
    /// <returns>
    /// Output is everything, for messages. Stdout alone is the JSON of -getProperty / -getItem:
    /// MSBuild writes warnings to stderr even then.
    /// </returns>
    public static (int Code, string Output, string Stdout) Run(IEnumerable<string> args)
    {
        var info = new ProcessStartInfo(_executable ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in Arguments(args.ToList())) info.ArgumentList.Add(arg);

        using var process = Process.Start(info) ?? throw new InvalidOperationException($"could not start {info.FileName}");
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result, output);
    }

    /// <summary>The arguments as given, plus the properties every build MinRef starts needs.</summary>
    private static List<string> Arguments(List<string> args)
    {
        // Regenerate runs inside a build. As a global property this reaches every project a nested
        // build touches, or MinRef.props' regenerate would start itself again without end.
        args.Add("-p:MinRefAutoRegenerate=false");

        // Documented for projects: a deploy step skips builds MinRef starts with Condition="'$(MinRefBuild)' != 'true'".
        args.Add("-p:MinRefBuild=true");

        // A solution build sets $(SolutionDir) and projects import through it; MinRef builds each
        // project on its own, so it passes what the solution would have set.
        if (Solution(args[1]) is { } solution)
        {
            args.Add("-p:SolutionDir=" + Path.GetDirectoryName(solution) + Path.DirectorySeparatorChar);
            args.Add("-p:SolutionPath=" + solution);
            args.Add("-p:SolutionName=" + Path.GetFileNameWithoutExtension(solution));
            args.Add("-p:SolutionFileName=" + Path.GetFileName(solution));
            args.Add("-p:SolutionExt=" + Path.GetExtension(solution));
        }

        return _executable == null ? args : ForMSBuildExe(args);
    }

    /// <summary>The --msbuild value: a path, or "vs" for the newest Visual Studio's, found by vswhere.</summary>
    private static string? Locate(string value)
    {
        if (!value.Equals("vs", StringComparison.OrdinalIgnoreCase))
            return File.Exists(value) ? Path.GetFullPath(value) : null;

        var vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                                   "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(vswhere)) return null;

        var info = new ProcessStartInfo(vswhere) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var arg in new[] { "-latest", "-products", "*", "-requires", "Microsoft.Component.MSBuild", "-find", @"MSBuild\**\Bin\MSBuild.exe" })
            info.ArgumentList.Add(arg);

        using var process = Process.Start(info);
        if (process == null) return null;

        var found = process.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries).FirstOrDefault(l => l.Length > 0);
        process.WaitForExit();
        return found != null && File.Exists(found) ? found : null;
    }

    /// <summary>`dotnet build` / `dotnet msbuild` arguments, as MSBuild.exe takes them.</summary>
    private static List<string> ForMSBuildExe(List<string> args)
    {
        List<string> result = [];
        var restore = args[0] == "build";

        for (var i = 1; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "-c": result.Add("-p:Configuration=" + args[++i]); break;
                case "-o": result.Add("-p:OutDir=" + args[++i].TrimEnd('\\', '/') + Path.DirectorySeparatorChar); break;
                case "-v": result.Add("-v:" + args[++i]); break;
                case "--no-restore": restore = false; break;
                default: result.Add(args[i]); break;
            }
        }

        if (restore) result.Add("-restore");
        return result;
    }

    /// <summary>The nearest solution that lists the project, or null.</summary>
    private static string? Solution(string project)
    {
        if (!project.EndsWith("proj", StringComparison.OrdinalIgnoreCase) || !File.Exists(project)) return null;

        return Solutions.GetOrAdd(Path.GetFullPath(project), full =>
        {
            for (var directory = Path.GetDirectoryName(full); directory != null; directory = Path.GetDirectoryName(directory))
            {
                // Both formats quote the path: "rel\X.csproj" in .sln, Path="rel\X.csproj" in .slnx.
                var listed = "\"" + Path.GetRelativePath(directory, full).Replace('/', '\\') + "\"";
                var found = Directory.EnumerateFiles(directory)
                    .Where(f => f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault(f => File.ReadAllText(f).Replace('/', '\\').Contains(listed, StringComparison.OrdinalIgnoreCase));
                if (found != null) return found;
            }

            return null;
        });
    }

    public static IEnumerable<JsonElement> Items(JsonElement json, string type) =>
        json.TryGetProperty("Items", out var items) && items.TryGetProperty(type, out var list)
            ? list.EnumerateArray()
            : [];

    public static string Property(JsonElement json, string name) =>
        json.GetProperty("Properties").TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";

    public static string Metadata(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";
}
