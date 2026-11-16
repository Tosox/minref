using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MinRef
{
    /// <summary>
    /// The one-time switch from building against real reference assemblies to building against
    /// committed stubs, run in a repository root - and the regenerate that keeps them current. Init
    /// ends by proving the switch: each project is rebuilt against the stubs alone and verified
    /// against its real build.
    /// </summary>
    internal static class Initializer
    {
        /// <summary>
        /// Saved in minref.args in place of assembly paths. Regenerate re-asks MSBuild on whatever machine
        /// it runs, so a $(GameDir) that differs between machines never ends up baked into the stubs.
        /// </summary>
        public const string ProjectOption = "--project";

        /// <summary>Every language that compiles to IL MinRef can read - VB was skipped silently (the Revit SDK samples).</summary>
        private static readonly HashSet<string> ProjectExtensions =
            new HashSet<string>(new[] { ".csproj", ".vbproj", ".fsproj" }, StringComparer.OrdinalIgnoreCase);

        // ----- init -----

        public static int Run(List<string> args)
        {
            var root = Directory.GetCurrentDirectory();
            var stubs = Path.GetFullPath(OptionValue(args, "--out") ?? "Stubs");
            if (Directory.Exists(stubs) && !File.Exists(Path.Combine(stubs, Program.ArgsFile)))
                return Fail($"{stubs} exists and was not written by MinRef; move it out of the way or pass --out");

            // Which projects: every one under here, or the --project ones when others cannot build here.
            var named = Values(args, ProjectOption).Select(Path.GetFullPath).ToList();
            var absent = named.FirstOrDefault(p => !File.Exists(p));
            if (absent != null) return Fail($"project not found: {absent}");

            var projects = named.Count > 0
                ? named
                : Directory.EnumerateFiles(root, "*.*proj", SearchOption.AllDirectories)
                    .Where(p => ProjectExtensions.Contains(Path.GetExtension(p)))
                    .Where(p => !RepositoryFiles.IsBuildOutput(root, p) && !RepositoryFiles.IsInside(p, stubs))
                    .ToList();

            // What they reference.
            var options = Without(Without(args, "--out"), ProjectOption);
            var tool = UseMSBuild(options);
            if (tool != null) return Fail(tool);

            var consumers = ConsumerProjects.Discover(projects, stubs, Targets(options), Excluded(options), out var fromPackages);

            // Another repository's projects are left as they are: their edits could not be committed here.
            var inSubmodules = consumers.Where(c => RepositoryFiles.SubmoduleOf(root, c.Project) != null).ToList();
            consumers.RemoveAll(inSubmodules.Contains);
            if (consumers.Count == 0 && inSubmodules.Count > 0)
                return Fail("the only projects referencing assemblies by HintPath are in git submodules, which belong to other " +
                            "repositories - init does not change those: " +
                            string.Join(", ", inSubmodules.Select(c => Path.GetRelativePath(root, c.Project)).Distinct()));

            if (consumers.Count == 0)
            {
                // Plankton: every HintPath points into a packages.config folder, which a CI restore fills.
                if (fromPackages.Count > 0)
                    return Fail("nothing to stub: every assembly referenced by HintPath comes from a restored NuGet packages folder " +
                                $"({string.Join(", ", fromPackages.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Take(4))}" +
                                $"{(fromPackages.Count > 4 ? ", ..." : "")}), which a CI restore fills too.");

                var inTargets = ConsumerProjects.ReferencesInTargets(projects);
                if (inTargets.Count > 0)
                    return Fail("the references are added inside a target, which runs during the build - after the evaluation " +
                                "MinRef reads, so it sees none of them:\n" +
                                string.Concat(inTargets.GroupBy(r => r.Target).Select(g =>
                                    $"         target {g.Key} in {string.Join(", ", g.Select(r => Path.GetFileName(r.Project)).Take(3))}" +
                                    (g.Count() > 3 ? $" and {g.Count() - 3} more" : "") + "\n")) +
                                "       Declare them outside the target, in a top-level ItemGroup (a property can still compute the path), and rerun init.");

                return Fail("no project here references an assembly by HintPath, so there is nothing to stub. " +
                            "(Already switched? The real assemblies must be on disk for init to see them.)");
            }

            var shared = consumers.GroupBy(c => c.TargetPath, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
            if (shared != null)
                return Fail($"{string.Join(" and ", shared.Select(c => c.Framework))} of {Path.GetFileName(shared.First().Project)} " +
                            $"both build to {shared.Key}. Multi-targeting needs AppendTargetFrameworkToOutputPath left on.");

            // The real build: the baseline the stubs must reproduce, and what they are generated from.
            foreach (var project in consumers.Select(c => c.Project).Distinct())
                if (!MSBuild.Build(project, "Release")) return 1;

            var unbuilt = consumers.FirstOrDefault(c => !File.Exists(c.TargetPath));
            if (unbuilt != null) return Fail($"{unbuilt.Project} built, but {unbuilt.TargetPath} is not there");

            var merged = ConsumerProjects.RemoveMerged(consumers);
            if (merged.Count > 0)
                Console.WriteLine($"merged into a build output (ILRepack/ILMerge), so kept real and committed: {string.Join(", ", merged)}");

            var debug = ScratchDirectory();
            try
            {
                BuildDebug(consumers, debug, restore: true);

                var code = Generate(consumers, stubs, options);
                if (code != 0) return code;

                // Wire the projects up.
                var wired = WireUp(root, stubs, consumers);
                if (wired != 0) return wired;

                // Every real assembly stops being committed - except those the build also ships.
                var shipped = new HashSet<string>(consumers.SelectMany(c => c.Shipped), StringComparer.OrdinalIgnoreCase);
                var files = consumers.SelectMany(c => c.References).Select(r => r.File).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var untracked = RepositoryFiles.IgnoredPaths(root, files.Where(f => !shipped.Contains(f))).ToList();
                RepositoryFiles.SetGitignoreBlock(Path.Combine(root, ".gitignore"), untracked);

                // Prove it.
                if (!ProveStubBuild(consumers, OptionValue(options, "--keep"))) return 1;

                PrintNextSteps(untracked, files.Where(shipped.Contains).Select(f => RepositoryFiles.Relative(root, f)).ToList());
                WarnCopyLocal(consumers, shipped);
                WarnSubmodules(root, inSubmodules, files.Where(f => !shipped.Contains(f) && RepositoryFiles.IsInside(f, root)));
                return 0;
            }
            finally
            {
                DeleteQuietly(debug);
            }
        }

        private static int WireUp(string root, string stubs, List<Consumer> consumers)
        {
            var props = Path.Combine(stubs, Program.PropsFile);
            var projects = consumers.Select(c => c.Project).Distinct().ToList();

            var targets = MSBuild.InParallel(projects, project =>
                ImportInto(root, project, consumers.Where(c => c.Project == project).SelectMany(c => c.References)));
            foreach (var into in targets)
                if (RepositoryFiles.AddImport(into, props))
                    Console.WriteLine($"imported {Program.PropsFile} into {Path.GetRelativePath(root, into)}");

            // A probe built from a property defined after the import (in Directory.Build.targets, say)
            // would read as missing here too, and this machine would quietly build against the stubs.
            var real = MSBuild.InParallel(projects, project => MSBuild.GetProperty(project, "MinRefUseReal"));
            for (var i = 0; i < projects.Count; i++)
                if (real[i] != "true")
                    return Fail($"{projects[i]} does not see its real assemblies through {Program.PropsFile}. " +
                                "Is a HintPath property defined after the import (Directory.Build.targets)?");

            // And the other way round: in stub mode no reference may still name a real file. One the props
            // never reached compiled the forced stub build against the real DLL, and it verified.
            var strays = MSBuild.InParallel(consumers, RealReferencesInStubMode);
            for (var i = 0; i < consumers.Count; i++)
            {
                var consumer = consumers[i];
                var stray = strays[i];
                if (stray != null)
                    return Fail($"{consumer.Project} still references {stray} when building against the stubs: " +
                                $"{Program.PropsFile} is imported before that reference is defined, in a file imported after " +
                                "the project and outside the repository (a Directory.Build.targets above it?). Move the " +
                                $"reference into the repository, or import {Program.PropsFile} at the end of that file.");
            }

            return 0;
        }

        /// <summary>
        /// Where the import goes: the project - or, when one of its references is defined after the project
        /// body (Directory.Build.targets, or a file that imports), the end of that file. Imported in the
        /// project, MinRef.props ran before the reference existed, and its Update changed nothing.
        /// </summary>
        private static string ImportInto(string root, string project, IEnumerable<StubbedReference> references) =>
            ConsumerProjects.DefinedAfterBody(root, project,
                new HashSet<string>(references.Select(r => r.Identity), StringComparer.OrdinalIgnoreCase)) ?? project;

        /// <summary>A real file a stub-mode evaluation still references, or null.</summary>
        private static string RealReferencesInStubMode(Consumer consumer)
        {
            var real = new HashSet<string>(consumer.References.Where(r => !r.Unused).Select(r => Path.GetFullPath(r.File)), StringComparer.OrdinalIgnoreCase);
            var args = new List<string> { "msbuild", consumer.Project, "-p:Configuration=Release", "-p:MinRefUseReal=false", "-getItem:Reference" };
            if (consumer.MultiTargeted) args.Add("-p:TargetFramework=" + consumer.Framework);

            var result = MSBuild.Dotnet(args);
            if (result.Code != 0) throw new InvalidOperationException($"could not evaluate {consumer.Project}:\n{result.Output}");

            var directory = Path.GetDirectoryName(consumer.Project);
            foreach (var item in MSBuild.Items(System.Text.Json.JsonDocument.Parse(result.Stdout).RootElement, "Reference"))
            {
                var hint = MSBuild.Metadata(item, "HintPath");
                var paths = new[] { hint.Length > 0 ? Path.GetFullPath(Path.Combine(directory, hint)) : null, MSBuild.Metadata(item, "FullPath") };
                var found = paths.FirstOrDefault(p => !string.IsNullOrEmpty(p) && real.Contains(p));
                if (found != null) return found;
            }
            return null;
        }

        /// <summary>A real build into a fresh scratch directory; its output, or null when it does not build.</summary>
        private static string RebuildInScratch(Consumer consumer, string configuration, string[] framework, string scratch, int index, string real)
        {
            var again = Path.Combine(scratch, index + "-real");
            return MSBuild.Build(consumer.Project, configuration, new[] { "-o", again }.Concat(framework).ToArray())
                ? Path.Combine(again, Path.GetFileName(real))
                : null;
        }

        /// <summary>
        /// Builds each project against the stubs alone, as CI will - in Release and, where it was read, in
        /// Debug - and verifies each build against its real one.
        /// </summary>
        private static bool ProveStubBuild(List<Consumer> consumers, string keep)
        {
            var scratch = ScratchDirectory();
            var failed = false;

            var builds = consumers.Select(c => (Consumer: c, Configuration: "Release", Real: c.TargetPath, InScratch: false))
                .Concat(consumers.Where(c => c.DebugTargetPath != null)
                    .Select(c => (Consumer: c, Configuration: "Debug", Real: c.DebugTargetPath, InScratch: c.DebugInScratch)))
                .ToList();

            try
            {
                for (var i = 0; i < builds.Count; i++)
                {
                    var (consumer, configuration, real, inScratch) = builds[i];
                    var output = Path.Combine(scratch, i.ToString());
                    var framework = consumer.MultiTargeted ? new[] { "-f", consumer.Framework } : new string[0];

                    // In place, where the project's own steps expect it (XUnity's ILRepack works in
                    // bin\$(Configuration)\$(TargetFramework)): the real output is set aside to compare against,
                    // and rebuilt afterwards - a stub build copies nothing to the output and must not stay there.
                    var expected = real;
                    if (!inScratch)
                    {
                        Directory.CreateDirectory(output);
                        expected = Path.Combine(output, Path.GetFileName(real));
                        File.Copy(real, expected, true);
                    }

                    var extra = new List<string> { "-p:MinRefUseReal=false" }.Concat(framework).ToList();
                    if (inScratch) extra.AddRange(new[] { "-o", output });

                    var built = MSBuild.Build(consumer.Project, configuration, out var log, extra.ToArray());
                    var actual = inScratch ? Path.Combine(output, Path.GetFileName(real)) : real;

                    var matched = false;
                    if (built)
                    {
                        Console.WriteLine();
                        matched = Verifier.Run(new VerifyOptions { Expected = expected, Actual = actual }) == 0;

                        // Kept for a second look: the in-place rebuild below overwrites it.
                        if (!matched && !inScratch)
                        {
                            var copy = Path.Combine(output, "stub-" + Path.GetFileName(real));
                            File.Copy(actual, copy, true);
                            actual = copy;
                        }
                    }

                    var rebuilt = inScratch || MSBuild.Build(consumer.Project, configuration, framework);
                    if (!rebuilt)
                        Console.Error.WriteLine($"warning: could not rebuild {Path.GetFileName(consumer.Project)} {configuration} against the real assemblies");

                    // The baseline was built before init edited the repository. A build that stamps the working
                    // tree's state into its output differs from one made after the edits for that alone
                    // (GitInfo's IsDirty in EndlessHostRoles): compare with a real build made after them too.
                    if (built && !matched)
                    {
                        var fresh = !inScratch ? (rebuilt ? real : null) : RebuildInScratch(consumer, configuration, framework, scratch, i, real);
                        if (fresh != null)
                        {
                            Console.WriteLine("The real build above predates init's edits; against one made after them:");
                            matched = Verifier.Run(new VerifyOptions { Expected = fresh, Actual = actual }) == 0;
                        }
                    }
                    failed |= built && !matched;

                    if (!built)
                    {
                        SuggestKeep(log, consumers, keep);
                        return false;
                    }
                }
            }
            finally
            {
                DeleteQuietly(scratch);
            }

            Console.WriteLine();
            if (failed)
            {
                Console.Error.WriteLine("error: the stub build differs from the real one (above). Not safe to push yet.");
                Console.Error.WriteLine("       A member reached by a computed name may need --keep; then rerun init.");
            }
            return !failed;
        }

        /// <summary>
        /// A stub build that fails over a name the compiled code never showed - an enum used only as a
        /// number - is fixed by a --keep line. The compiler names what is missing; KeepSuggestions finds
        /// it in the real assemblies, so the line can be copied rather than looked up.
        /// </summary>
        private static void SuggestKeep(string buildOutput, List<Consumer> consumers, string keep)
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
            Console.Error.WriteLine(keep != null
                ? $"       Add them to {keep} and rerun init."
                : "       Put them in a file, minref.keep say, and rerun: dotnet minref init --keep minref.keep");
        }

        /// <summary>
        /// The one difference a stub build has from the real one besides the stubs themselves: the real build
        /// copies a reference into its output unless Private is false, a stub build copies nothing. Fine for
        /// what a host provides at run time (a game, KeePass) - a loss for a library the release bundles. Only
        /// the user knows which, so it is said here rather than guessed.
        /// </summary>
        private static void WarnCopyLocal(List<Consumer> consumers, HashSet<string> shipped)
        {
            var copied = consumers.SelectMany(c => c.References.Where(r => c.CopyLocal.Contains(r.File) && !shipped.Contains(r.File)))
                .Select(r => r.Assembly)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(a => a, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (copied.Count == 0) return;

            Console.Error.WriteLine();
            Console.Error.WriteLine("warning: the real build copies these into its output (their Private is not false); a build against");
            Console.Error.WriteLine("         the stubs - CI - will not:");
            Console.Error.WriteLine("           " + string.Join(", ", copied));
            Console.Error.WriteLine("         Provided at run time (by a game or host)? Set Private=false on them and this goes away.");
            Console.Error.WriteLine("         Shipped with your release? Keep them out of the stubs, and committed:");
            Console.Error.WriteLine("           dotnet minref init " + string.Join(" ", copied.Select(a => "--exclude " + a)));
        }

        /// <summary>
        /// Projects in git submodules were left alone. Harmless - unless they compile against an assembly this
        /// init stops committing: CI checks the submodule out unchanged, and it no longer finds it.
        /// </summary>
        private static void WarnSubmodules(string root, List<Consumer> inSubmodules, IEnumerable<string> untracked)
        {
            if (inSubmodules.Count == 0) return;

            var removed = new HashSet<string>(untracked.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
            var projects = inSubmodules.Select(c => Path.GetRelativePath(root, c.Project)).Distinct().ToList();
            var needed = inSubmodules.SelectMany(c => c.References).Where(r => removed.Contains(Path.GetFullPath(r.File)))
                .Select(r => r.Assembly).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToList();

            Console.WriteLine();
            Console.WriteLine("Left as they are - in git submodules, so another repository's files: " + string.Join(", ", projects));
            if (needed.Count == 0) return;

            Console.Error.WriteLine("warning: they compile against assemblies init stops committing here, so CI - which checks them out");
            Console.Error.WriteLine("         unchanged - cannot build them:");
            Console.Error.WriteLine("           " + string.Join(", ", needed));
            Console.Error.WriteLine("         Keep those committed, or change the submodule in its own repository:");
            Console.Error.WriteLine("           dotnet minref init " + string.Join(" ", needed.Select(a => "--exclude " + a)));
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

        // ----- regenerate -----

        /// <summary>
        /// Re-reads the projects init recorded and regenerates from their latest outputs. Runs after every
        /// local Release build, so a project that has not been built yet is a reason to wait, not to fail.
        /// </summary>
        public static int Regenerate(List<string> saved, string stubs)
        {
            if (RegenerateStamp.IsCurrent(stubs))
            {
                Console.WriteLine("stubs are up to date");
                return 0;
            }

            var projects = Values(saved, ProjectOption).Select(Path.GetFullPath).ToList();
            var options = Without(saved, ProjectOption);
            var tool = UseMSBuild(options);
            if (tool != null)
            {
                Console.WriteLine("skipped: " + tool);   // inside a build: a reason to wait, not to fail it
                return 0;
            }

            var consumers = ConsumerProjects.Discover(projects, stubs, Targets(options), Excluded(options), out _);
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

            ConsumerProjects.RemoveMerged(consumers);

            // Inside the Release build that triggered this, which has already restored.
            var debug = ScratchDirectory();
            try
            {
                BuildDebug(consumers, debug, restore: false);
                return Generate(consumers, stubs, options);
            }
            finally
            {
                DeleteQuietly(debug);
            }
        }

        // ----- shared -----

        /// <summary>
        /// The Debug build is read as well. [Conditional("DEBUG")] calls - Debug.Assert, Debug.Print - leave
        /// nothing in a Release build, arguments included, yet the compiler still binds those arguments:
        /// stubs read from Release alone failed to compile them (The Building Coder's Debug.Print calls).
        /// The same goes for #if DEBUG code in a CI Debug build. Into a scratch directory: mods often build
        /// both configurations straight into the mod folder, where Debug would overwrite the Release
        /// output MinRef reads (HugsLib, LC-API). Best effort: a project that does not build in Debug
        /// still gets stubs for Release.
        /// </summary>
        private static void BuildDebug(List<Consumer> consumers, string scratch, bool restore)
        {
            var properties = MSBuild.InParallel(consumers, c =>
                MSBuild.GetProperties(c.Project, new[] { "TargetPath", "DebugType" }, "Debug", c.MultiTargeted ? c.Framework : null));

            for (var i = 0; i < consumers.Count; i++)
            {
                var consumer = consumers[i];

                // In place, where the project expects it: a redirected output broke builds that spell their
                // own path out (XUnity's ILRepack works in bin\$(Configuration)\$(TargetFramework)). Into a
                // scratch directory only when Debug would overwrite the Release output MinRef reads (HugsLib
                // builds both into the mod folder).
                var inPlace = properties[i]["TargetPath"];
                var shared = inPlace.Length == 0 || string.Equals(inPlace, consumer.TargetPath, StringComparison.OrdinalIgnoreCase);
                var output = Path.Combine(scratch, i.ToString());

                var args = new List<string> { "build", consumer.Project, "-c", "Debug", "-nologo", "-v", "q" };
                if (shared) args.AddRange(new[] { "-o", output });

                // A portable PDB holds the using directives (CollectImports), so one replaces a Windows PDB.
                // Never added where there is none: with no debug information at all the compiler emits other
                // Debug IL, and the build read would not be the project's (HugsLib's switch expressions).
                var debugType = properties[i]["DebugType"];
                if (debugType.Equals("full", StringComparison.OrdinalIgnoreCase) || debugType.Equals("pdbonly", StringComparison.OrdinalIgnoreCase))
                    args.Add("-p:DebugType=portable");
                if (consumer.MultiTargeted) args.AddRange(new[] { "-f", consumer.Framework });
                if (!restore) args.Add("--no-restore");

                var built = shared ? Path.Combine(output, Path.GetFileName(consumer.TargetPath)) : inPlace;
                if (MSBuild.Dotnet(args).Code == 0 && File.Exists(built))
                {
                    consumer.DebugTargetPath = built;
                    consumer.DebugInScratch = shared;
                    continue;
                }

                Console.Error.WriteLine($"warning: {Path.GetFileName(consumer.Project)} does not build in Debug; the stubs cover its Release build only");
            }
        }

        private static string ScratchDirectory() => Path.Combine(Path.GetTempPath(), "minref-" + Guid.NewGuid().ToString("N"));

        private static void DeleteQuietly(string directory)
        {
            try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>
        /// Libraries the consumers compile against that are not stubbed yet reference a target themselves - a
        /// NuGet package built against the game, another project's output, an --exclude'd DLL. The compiler
        /// reads their signatures while binding the consumer and loads the target types those name - to rule
        /// out an overload, say - though the consumer's IL never mentions them. Read as consumers too: Artisan
        /// failed with CS7069 for FFXIVClientStructs types only ECommons (a package) names.
        /// </summary>
        private static IEnumerable<string> CompiledAgainstTargets(List<Consumer> consumers, List<StubbedReference> references)
        {
            var stubbed = new HashSet<string>(references.Select(r => Path.GetFullPath(r.File)), StringComparer.OrdinalIgnoreCase);
            var targets = new HashSet<string>(references.Select(r => r.Assembly), StringComparer.OrdinalIgnoreCase);
            var outputs = new HashSet<string>(consumers.SelectMany(c => new[] { c.TargetPath, c.DebugTargetPath }).Where(p => p != null),
                                              StringComparer.OrdinalIgnoreCase);

            foreach (var file in consumers.SelectMany(c => c.Compiled).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (stubbed.Contains(file) || outputs.Contains(file) || !File.Exists(file)) continue;

                bool referencesTarget;
                try { referencesTarget = ReferenceResolver.Read(file).MainModule.AssemblyReferences.Any(a => targets.Contains(a.Name)); }
                catch (BadImageFormatException) { continue; }
                if (referencesTarget) yield return file;
            }
        }

        /// <summary>Generates the stubs, then the props and the saved options that depend on what was generated.</summary>
        private static int Generate(List<Consumer> consumers, string stubs, List<string> options)
        {
            MSBuild.InParallel(consumers, c => { ConsumerProjects.ResolveSearchDirectories(c); return c; });

            var references = consumers.SelectMany(c => c.References).ToList();
            var referenceDirectories = references.Select(r => Path.GetDirectoryName(r.File)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            // generate: the real assemblies, where else to resolve from, what to trim, and the consumers.
            var generate = new List<string>(Without(Without(options, "--exclude"), "--msbuild")) { "--out", stubs };

            foreach (var directory in referenceDirectories)
                generate.AddRange(new[] { "--refs", directory });

            foreach (var directory in consumers.SelectMany(c => c.SearchDirectories).Distinct(StringComparer.OrdinalIgnoreCase).Except(referenceDirectories))
                generate.AddRange(new[] { "--search", directory });

            if (Targets(options).Count == 0)
                foreach (var assembly in references.Select(r => r.Assembly).Distinct(StringComparer.OrdinalIgnoreCase))
                    generate.AddRange(new[] { "--target", assembly });

            generate.AddRange(consumers.SelectMany(c => new[] { c.TargetPath, c.DebugTargetPath })
                .Where(p => p != null && File.Exists(p))
                .Distinct(StringComparer.OrdinalIgnoreCase));
            generate.AddRange(CompiledAgainstTargets(consumers, references));

            var code = Program.Generate(generate, saveArgs: false);
            if (code != 0) return code;

            // The props: one entry per reference per project and framework; PropsWriter merges those that
            // agree. Each points at the stub written for its version - versioned or not, whichever exists.
            var entries = references
                .GroupBy(r => r.Identity + "|" + r.Project + "|" + r.Framework, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(r => r.Identity, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Project, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Framework, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var entry in entries)
            {
                // Whichever of StubPath's three forms generate wrote, by its listing.
                var name = new Mono.Cecil.AssemblyNameReference(entry.Assembly, entry.Version);
                var file = Path.GetFileName(entry.File);
                entry.Stub = new[] { Program.StubPath(name, file, true, false), Program.StubPath(name, file, false, true), Program.StubPath(name, file, false, false) }
                    .FirstOrDefault(stub => File.Exists(Path.ChangeExtension(Path.Combine(stubs, stub), Program.ListingExtension)));
            }
            RepositoryFiles.WriteIfChanged(Path.Combine(stubs, Program.PropsFile), PropsWriter.Write(entries));

            // How to regenerate: the options, and the projects to re-ask - never this machine's paths.
            var saved = Rebase(options, stubs);
            foreach (var project in consumers.Select(c => c.Project).Distinct())
                saved.AddRange(new[] { ProjectOption, RepositoryFiles.Relative(stubs, project) });
            RepositoryFiles.WriteIfChanged(Path.Combine(stubs, Program.ArgsFile), saved);

            // Last, once every stub file is written: the stamp records them too.
            RegenerateStamp.Record(stubs, consumers.Select(c => c.TargetPath)
                .Concat(references.Select(r => r.File))
                .Concat(Values(options, "--keep")));

            return 0;
        }

        // ----- arguments -----

        private static HashSet<string> Targets(List<string> options) =>
            new HashSet<string>(Values(options, "--target"), StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// --msbuild: build with MSBuild.exe (a path, or "vs" to find Visual Studio's each run - a path is
        /// this machine's, and minref.args is committed). Saved for regenerate, never passed on to generate.
        /// Returns why it cannot be used, or null.
        /// </summary>
        private static string UseMSBuild(List<string> options)
        {
            var value = OptionValue(options, "--msbuild");
            if (value == null) return null;

            MSBuild.Executable = MSBuild.Locate(value);
            return MSBuild.Executable == null
                ? (value == "vs" ? "--msbuild vs: no Visual Studio with MSBuild found (vswhere)" : $"--msbuild: {value} not found")
                : null;
        }

        /// <summary>--exclude: init's own option, saved for regenerate, never passed on to generate.</summary>
        private static HashSet<string> Excluded(List<string> options) =>
            new HashSet<string>(Values(options, "--exclude"), StringComparer.OrdinalIgnoreCase);

        /// <summary>The path-valued options, re-expressed relative to <paramref name="directory"/> for regenerate.</summary>
        private static List<string> Rebase(List<string> options, string directory)
        {
            var result = new List<string>(options);
            for (var i = 0; i + 1 < result.Count; i++)
                if (result[i] == "--keep")
                    result[i + 1] = RepositoryFiles.Relative(directory, result[i + 1]);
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

        private static int Fail(string message)
        {
            Console.Error.WriteLine($"error: {message}");
            return 2;
        }
    }
}
