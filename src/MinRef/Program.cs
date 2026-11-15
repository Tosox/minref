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
  minref generate --refs <dir> --out <dir> [options] <assembly.dll> [assembly.dll ...]
  minref verify <expected.dll> <actual.dll> [--target <name>]...

Generate reads your COMPILED assemblies to find what they use, then writes stub sources for
the assemblies they use it from. It needs the real assemblies present, so the loop is: build
against them once, regenerate, commit the stubs. Everyone else builds from the stubs alone.

Options for generate:
  --refs <dir>        Directory holding the real assemblies. Required.
  --out <dir>         Where to write the generated projects. Required.
  --target <name>     Assembly to stub, by assembly name (Assembly-CSharp, even when the
                      file is hollowed.dll). Repeatable. Defaults to every assembly in --refs.
  --keep <file>       Extra members to keep, one per line, as Namespace.Type or
                      Namespace.Type::Member. For members reached by a computed name.
  --keep-base <name>  Full name of a base type outside the stubbed set to preserve.
                      Defaults to System.Attribute, System.Exception, System.EventArgs.
  --tfm <moniker>     Target framework for the generated projects. Default netstandard2.1.
  --package <id:ver>  PackageReference to add to every generated project. Repeatable.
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

        private static int Generate(List<string> args)
        {
            var options = GenerateOptions.Parse(args, out var error);
            if (options == null) return Fail(error);

            var resolver = new ReferenceResolver(options.ReferencesDirectory);
            var readParams = new ReaderParameters { AssemblyResolver = resolver };

            if (resolver.Assemblies.Count == 0) return Fail($"no assemblies found in {options.ReferencesDirectory}");
            var missing = options.Targets.FirstOrDefault(t => !resolver.Assemblies.ContainsKey(t));
            if (missing != null) return Fail($"--target {missing}: no assembly of that name in {options.ReferencesDirectory}");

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

            foreach (var group in surface.Types
                         .GroupBy(t => t.AssemblyName())
                         .OrderBy(g => g.Key, StringComparer.Ordinal))
                WriteAssembly(options, surface, stubs, projects, group);

            return 0;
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
