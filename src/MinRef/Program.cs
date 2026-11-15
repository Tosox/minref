using Mono.Cecil;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MinRef
{
    internal static class Program
    {
        private const string Usage = @"MinRef - minimal, compilable reference assemblies for exactly the API surface you use.

Usage:
  minref init [generate options]
  minref regenerate [<stubs dir>]
  minref generate --refs <dir> --out <dir> [options] <assembly.dll> [assembly.dll ...]
  minref verify <expected.dll> <actual.dll> [--target <name>]...

Init is the one-time switch for projects that reference assemblies by HintPath - from a
folder in the repository, a game install, anywhere. Run it in the repository root: it builds
the projects, writes stubs for every assembly they reference that way to Stubs/, adds one
import of Stubs/MinRef.props to each project, gitignores reference folders inside the
repository, and proves the switch by building against the stubs alone and verifying. After
that, a build uses the real assemblies when they are on disk and the stubs when they are not,
and every local Release build refreshes the stubs. Regenerate refreshes them by hand. Init
also takes --out (default Stubs), --project <csproj> (repeatable; only these projects) and the
generate options below - though it works out frameworks, packages and sources itself.

Generate is the underlying step: it reads your COMPILED assemblies to find what they use and
writes stub sources and projects for the assemblies they use it from.

Options for generate:
  --refs <dir>        Directory holding real assemblies. Required; repeatable.
  --out <dir>         Where to write the generated projects. Required.
  --search <dir>      Directory to resolve assemblies from without stubbing them (packages,
                      the framework). Repeatable.
  --target <name>     Assembly to stub, by the name inside the file, which can differ from
                      the file name. Repeatable. Defaults to every assembly in --refs.
  --keep <file>       Extra members to keep, one per line, as Namespace.Type or
                      Namespace.Type::Member. For members reached by a computed name.
  --keep-base <name>  Full name of a base type outside the stubbed set to preserve.
                      Defaults to System.Attribute, System.Exception, System.EventArgs,
                      UnityEngine.MonoBehaviour, UnityEngine.StateMachineBehaviour.
  --tfm <moniker>     Target framework for the generated projects; a;b to multi-target.
                      Default netstandard2.1.
  --package <id:ver>  PackageReference to add to every generated project. Repeatable.
  --restore-source <url>  Package source for every generated project. Repeatable.
  --compile-reference <dll>  An assembly the stub projects compile against (framework,
                      packages). Given these, speculative members that would not compile are
                      left out, and framework bases and interfaces are kept. Repeatable.
  --no-project        Write only the .cs files, no .csproj.
  --no-nameof-scan    Do not recover members named through nameof.

Options for verify:
  --target <name>     Restrict the comparison to this assembly. Repeatable.

Exit codes: 0 success, 1 verification failed, 2 bad usage.";

        private static int Main(string[] args)
        {
            if (args.Length == 0 || args[0] == "-h" || args[0] == "--help")
            {
                Console.WriteLine(Usage);
                return args.Length == 0 ? 2 : 0;
            }

            var rest = args.Skip(1).ToList();

            try
            {
                switch (args[0])
                {
                    case "init":
                        return Initializer.Run(rest);
                    case "regenerate":
                        return Regenerate(rest);
                    case "generate":
                        return Generate(rest);
                    case "verify":
                        return Verify(rest);
                    default:
                        return Fail($"unknown command '{args[0]}'");
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"error: {ex.Message}");
                return 2;
            }
        }

        private static int Verify(List<string> args)
        {
            var options = VerifyOptions.Parse(args, out var error);
            return options == null ? Fail(error) : Verifier.Run(options);
        }

        /// <summary>The options of the last generate, saved beside the stubs. Not .rsp: the stock VS gitignore drops those.</summary>
        public const string ArgsFile = "minref.args";

        public const string PropsFile = "MinRef.props";

        private static int Regenerate(List<string> args)
        {
            if (args.Count > 1) return Fail("regenerate takes at most one directory");
            var directory = args.Count == 1 ? args[0] : "Stubs";
            var file = Path.Combine(directory, ArgsFile);
            if (!File.Exists(file)) return Fail($"{file} not found - run init or generate first");

            // The saved paths are relative to the stubs directory.
            Environment.CurrentDirectory = Path.GetFullPath(directory);
            var saved = File.ReadAllLines(ArgsFile).Where(l => l.Length > 0).ToList();

            // Stubs made by init name the projects, not the assemblies: those are re-read on every run.
            return saved.Contains(Initializer.ProjectOption)
                ? Initializer.Regenerate(saved, Environment.CurrentDirectory)
                : Generate(saved);
        }

        /// <param name="saveArgs">False when the caller records its own way to regenerate (init).</param>
        public static int Generate(List<string> args, bool saveArgs = true)
        {
            var options = GenerateOptions.Parse(args, out var error);
            if (options == null) return Fail(error);

            var resolver = new ReferenceResolver(options.ReferencesDirectories, options.SearchDirectories);
            var searched = string.Join(", ", options.ReferencesDirectories);
            var readParams = new ReaderParameters { AssemblyResolver = resolver };

            if (resolver.Assemblies.Count == 0) return Fail($"no assemblies found in {searched}");
            var missing = options.Targets.FirstOrDefault(t => !resolver.Assemblies.ContainsKey(t));
            if (missing != null) return Fail($"--target {missing}: no assembly of that name in {searched}");

            // The references directory does double duty: it decides what counts as stubbable, and it is
            // where every signature, enum value and base type is read from.
            var targets = new HashSet<string>(
                options.Targets.Count > 0 ? options.Targets : resolver.Assemblies.Keys, StringComparer.OrdinalIgnoreCase);

            var collector = new SurfaceCollector(options, targets, resolver.Assemblies);
            var surface = collector.Collect(readParams);

            if (surface.Types.Count == 0)
                return Fail("the given assemblies reference nothing from the target assemblies");

            Console.WriteLine($"{surface.Types.Count} types, {surface.Members.Count} members in closure");

            Directory.CreateDirectory(options.OutputDirectory);
            var stubs = new StubWriter(surface, collector, options);
            var projects = new ProjectWriter(options);

            var groups = surface.Types
                .GroupBy(t => t.AssemblyName())
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToList();
            foreach (var group in groups) WriteAssembly(options, surface, stubs, projects, group);
            RemoveStaleStubs(options.OutputDirectory, groups.Select(g => g.Key));

            if (options.WriteProjects)
                foreach (var file in ProjectWriter.IsolationFiles)
                    File.WriteAllText(Path.Combine(options.OutputDirectory, file), ProjectWriter.Isolation);

            if (options.WriteProjects && saveArgs)
                File.WriteAllLines(Path.Combine(options.OutputDirectory, ArgsFile), options.ToArgs(options.OutputDirectory));

            return 0;
        }

        /// <summary>
        /// A stub this run no longer needs would still be built - MinRef.props references Stubs/*/*.csproj.
        /// Only directories whose project MinRef itself wrote are removed.
        /// </summary>
        private static void RemoveStaleStubs(string output, IEnumerable<string> current)
        {
            var keep = new HashSet<string>(current, StringComparer.OrdinalIgnoreCase);
            foreach (var directory in Directory.GetDirectories(output))
            {
                var name = Path.GetFileName(directory);
                var project = Path.Combine(directory, name + ".csproj");
                if (keep.Contains(name) || !File.Exists(project)) continue;
                var first = File.ReadLines(project).FirstOrDefault();
                if (first == null || !first.StartsWith(ProjectWriter.Banner, StringComparison.Ordinal)) continue;

                Directory.Delete(directory, true);
                Console.WriteLine($"  {name,-28} removed (no longer used)");
            }
        }

        /// <summary>Writes one assembly's stub source and project into its own directory and prints a summary line.</summary>
        private static void WriteAssembly(GenerateOptions options, Surface surface, StubWriter stubs, ProjectWriter projects,
                                          IGrouping<string, TypeDefinition> types)
        {
            var name = types.Key;
            var directory = Path.Combine(options.OutputDirectory, name);
            Directory.CreateDirectory(directory);

            var sourcePath = Path.Combine(directory, name + ".cs");
            File.WriteAllText(sourcePath, stubs.Write(name, types));

            var dependencies = surface.AssemblyDependencies.TryGetValue(name, out var set)
                ? (IEnumerable<string>)set
                : Array.Empty<string>();

            if (options.WriteProjects)
            {
                var version = types.First().Module.Assembly.Name.Version.ToString();
                File.WriteAllText(Path.Combine(directory, name + ".csproj"), projects.Write(name, version, dependencies));
            }

            var size = new FileInfo(sourcePath).Length / 1024.0;
            var arrow = dependencies.Any() ? "  -> " + string.Join(", ", dependencies) : "";
            Console.WriteLine($"  {name,-28} {types.Count(),4} types  {size,6:F1} KB{arrow}");
        }

        private static int Fail(string message)
        {
            Console.Error.WriteLine($"error: {message}");
            Console.Error.WriteLine();
            Console.Error.WriteLine(Usage);
            return 2;
        }
    }
}
