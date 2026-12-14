using MinRef.Commands;

namespace MinRef;

internal static class ExitCode
{
    public const int Ok = 0;
    public const int Failed = 1;
    public const int Usage = 2;
}

/// <summary>A mistake on the command line: reported with a pointer to --help.</summary>
internal sealed class UsageException(string message) : Exception(message);

internal static class Program
{
    private const string Usage = """
        MinRef - usage-trimmed reference assemblies for exactly the API surface you use.

        Usage:
          dotnet minref init [options]
          dotnet minref regenerate [<stubs dir>]
          dotnet minref generate --refs <dir> --out <dir> [options] <assembly.dll> [assembly.dll ...]
          dotnet minref verify <expected.dll> <actual.dll> [--target <name>]...

        Init is the one-time switch for projects that reference assemblies by HintPath - from a
        folder in the repository, a game install, anywhere. Run it in the repository root: it builds
        the projects, writes a trimmed copy of every assembly they reference that way to Stubs/, adds
        one import of Stubs/MinRef.props to each project, gitignores reference folders inside the
        repository, and proves the switch by building against the stubs alone and verifying. After
        that, a build uses the real assemblies when they are on disk and the stubs when they are not,
        and every local Release build refreshes the stubs. Regenerate refreshes them by hand.

        Options for init:
          --out <dir>         Where to write the stubs. Default: Stubs.
          --project <file>    Switch only this project. Repeatable. Default: every project here.
          --exclude <name>    Assembly never to stub - a library your release ships, say. Repeatable.
          --msbuild vs|<path> Build with Visual Studio's MSBuild.exe, for projects dotnet cannot build.
          --target, --keep, --no-nameof-scan as for generate.

        Generate is the underlying step: it reads your COMPILED assemblies to find what they use, and
        writes each assembly they use it from with everything else removed - every method body
        replaced by `throw null` - plus a readable listing of what was kept.

        Options for generate:
          --refs <dir>        Directory holding real assemblies. Required; repeatable.
          --out <dir>         Where to write the trimmed assemblies. Required.
          --search <dir>      Directory to resolve assemblies from without trimming them (packages,
                              the framework). Repeatable.
          --target <name>     Assembly to trim, by the name inside the file, which can differ from
                              the file name. Repeatable. Defaults to every assembly in --refs.
          --keep <file>       Extra members to keep, one per line, as Namespace.Type or
                              Namespace.Type::Member. For members reached by a computed name.
          --no-nameof-scan    Do not recover members named through nameof.

        Options for verify:
          --target <name>     Restrict the reference comparison to this assembly. Repeatable.

        Exit codes: 0 success, 1 failed, 2 bad usage.
        """;

    private static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? ExitCode.Usage : ExitCode.Ok;
        }

        var rest = args[1..];
        try
        {
            return args[0] switch
            {
                "init" => Initializer.Run(InitOptions.Parse(rest)),
                "regenerate" => Regenerator.Run(rest),
                "generate" => Generator.Run(GenerateOptions.Parse(rest)),
                "verify" => Verifier.Run(VerifyOptions.Parse(rest)),
                _ => throw new UsageException($"unknown command '{args[0]}'"),
            };
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            Console.Error.WriteLine("Run 'dotnet minref --help' for usage.");
            return ExitCode.Usage;
        }
        catch (Exception ex)
        {
            // MINREF_TRACE=1 prints the stack: an unexpected failure is a bug report.
            var trace = Environment.GetEnvironmentVariable("MINREF_TRACE") == "1";
            Console.Error.WriteLine($"error: {(trace ? ex.ToString() : ex.Message)}");
            return ExitCode.Failed;
        }
    }

    public static int Fail(string message)
    {
        Console.Error.WriteLine($"error: {message}");
        return ExitCode.Failed;
    }
}
