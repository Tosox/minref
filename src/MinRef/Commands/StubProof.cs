using MinRef.Projects;
using MinRef.Trimming;

namespace MinRef.Commands;

/// <summary>
/// The end of init: builds each project against the stubs alone, as CI will - in Release and, where
/// it was read, in Debug - and verifies each build against its real one.
/// </summary>
internal static class StubProof
{
    /// <param name="Real">The real build's output, which the stub build must reproduce.</param>
    /// <param name="InScratch">The real output lies in a scratch directory, so the stub build goes to one too.</param>
    private sealed record ProofBuild(Consumer Consumer, string Configuration, string Real, bool InScratch);

    private enum Outcome { Matched, Differs, DidNotBuild }

    /// <param name="keepFile">The --keep file in use, named in the advice when a stub build fails.</param>
    public static bool Run(List<Consumer> consumers, string? keepFile)
    {
        var builds = consumers.Select(c => new ProofBuild(c, "Release", c.TargetPath, InScratch: false)).ToList();
        foreach (var consumer in consumers)
            if (consumer.DebugTargetPath is { } debug)
                builds.Add(new ProofBuild(consumer, "Debug", debug, consumer.DebugInScratch));

        using var scratch = new ScratchDirectory();
        var differs = false;

        for (var i = 0; i < builds.Count; i++)
        {
            var outcome = Prove(builds[i], Path.Combine(scratch.Path, i.ToString()), out var log);
            if (outcome == Outcome.DidNotBuild)
            {
                SuggestKeep(log, consumers, keepFile);
                return false;
            }

            differs |= outcome == Outcome.Differs;
        }

        Console.WriteLine();
        if (differs)
        {
            Console.Error.WriteLine("error: the stub build differs from the real one (above). Not safe to push yet.");
            Console.Error.WriteLine("       A member reached by a computed name may need --keep; then rerun init.");
        }
        return !differs;
    }

    /// <param name="output">A directory of this build's own.</param>
    /// <param name="log">What the stub build printed.</param>
    private static Outcome Prove(ProofBuild build, string output, out string log)
    {
        var (consumer, configuration, real, inScratch) = build;
        var name = Path.GetFileName(real);

        // An in-place stub build overwrites the real output, so that is set aside to compare against.
        // In place because a project's own build steps can spell the output path out.
        var expected = real;
        if (!inScratch)
        {
            Directory.CreateDirectory(output);
            expected = Path.Combine(output, name);
            File.Copy(real, expected, true);
        }

        List<string> stubArgs = ["-p:MinRefUseReal=false", .. consumer.FrameworkArgs];
        if (inScratch) stubArgs.AddRange(["-o", output]);

        var built = MSBuild.Build(consumer.Project, configuration, out log, [.. stubArgs]);
        var actual = inScratch ? Path.Combine(output, name) : real;

        var matched = false;
        if (built)
        {
            Console.WriteLine();
            matched = Matches(expected, actual);

            // Kept for the second comparison: the rebuild below overwrites it.
            if (!matched && !inScratch)
            {
                var copy = Path.Combine(output, "stub-" + name);
                File.Copy(actual, copy, true);
                actual = copy;
            }
        }

        // A stub build copies no references to the output, so it must not be what stays there.
        var rebuilt = inScratch || MSBuild.Build(consumer.Project, configuration, consumer.FrameworkArgs);
        if (!rebuilt)
            Console.Error.WriteLine($"warning: could not rebuild {Path.GetFileName(consumer.Project)} {configuration} against the real assemblies");

        if (!built) return Outcome.DidNotBuild;
        if (matched) return Outcome.Matched;

        // The real build predates init's edits to the repository. A build that stamps the working
        // tree's state into its output (GitInfo's IsDirty) differs for that alone, so the stub build
        // is compared with a real build made after the edits as well.
        var fresh = !inScratch ? (rebuilt ? real : null) : RebuildInScratch(build, output + "-real");
        if (fresh == null) return Outcome.Differs;

        Console.WriteLine("The real build above predates init's edits; against one made after them:");
        return Matches(fresh, actual) ? Outcome.Matched : Outcome.Differs;
    }

    /// <summary>A real build into <paramref name="output"/>; the built assembly, or null when it does not build.</summary>
    private static string? RebuildInScratch(ProofBuild build, string output) =>
        MSBuild.Build(build.Consumer.Project, build.Configuration, ["-o", output, .. build.Consumer.FrameworkArgs])
            ? Path.Combine(output, Path.GetFileName(build.Real))
            : null;

    private static bool Matches(string expected, string actual) =>
        Verifier.Run(new VerifyOptions { Expected = expected, Actual = actual }) == ExitCode.Ok;

    /// <summary>
    /// A stub build that fails over a name the compiled code never showed is fixed by a --keep line.
    /// The lines are printed ready to copy.
    /// </summary>
    private static void SuggestKeep(string buildOutput, List<Consumer> consumers, string? keepFile)
    {
        var lines = KeepSuggestions.From(buildOutput, consumers.SelectMany(c => c.References).Select(r => r.File));
        if (lines.Count == 0) return;

        Console.Error.WriteLine();
        Console.Error.WriteLine("error: the stubs lack names your compiled code never shows - an enum used only as a number,");
        Console.Error.WriteLine("       (int)Flags.Middle, or a namespace only a using directive names (read from the PDB when");
        Console.Error.WriteLine("       there is a portable one). These --keep lines add them:");
        Console.Error.WriteLine();
        foreach (var line in lines) Console.Error.WriteLine("         " + line);
        Console.Error.WriteLine();
        Console.Error.WriteLine(keepFile != null
            ? $"       Add them to {keepFile} and rerun init."
            : "       Put them in a file, minref.keep say, and rerun: dotnet minref init --keep minref.keep");
    }
}
