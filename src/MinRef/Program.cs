using Mono.Cecil;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace MinRef
{
    internal static class Program
    {
        /// <summary>The options of the last generate, saved beside the stubs. Not .rsp: the stock VS gitignore drops those.</summary>
        public const string ArgsFile = "minref.args";

        public const string PropsFile = "MinRef.props";

        /// <summary>Written beside every trimmed assembly; also how MinRef recognises its own output.</summary>
        public const string ListingExtension = ".api.txt";

        private const string Usage = @"MinRef - usage-trimmed reference assemblies for exactly the API surface you use.

Usage:
  minref init [options]
  minref regenerate [<stubs dir>]
  minref generate --refs <dir> --out <dir> [options] <assembly.dll> [assembly.dll ...]
  minref verify <expected.dll> <actual.dll> [--target <name>]...

Init is the one-time switch for projects that reference assemblies by HintPath - from a
folder in the repository, a game install, anywhere. Run it in the repository root: it builds
the projects, writes a trimmed copy of every assembly they reference that way to Stubs/, adds
one import of Stubs/MinRef.props to each project, gitignores reference folders inside the
repository, and proves the switch by building against the stubs alone and verifying. After
that, a build uses the real assemblies when they are on disk and the stubs when they are not,
and every local Release build refreshes the stubs. Regenerate refreshes them by hand. Init
takes --out (default Stubs), --project <csproj> (repeatable; only these projects),
--exclude <assembly> (repeatable; never stubbed - a library your release ships, say),
--msbuild vs|<path> (build with Visual Studio's MSBuild.exe, for projects dotnet cannot build)
and the --target, --keep and --no-nameof-scan options below.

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
                    case "init": return Initializer.Run(rest);
                    case "regenerate": return Regenerate(rest);
                    case "generate": return Generate(rest);
                    case "verify": return Verify(rest);
                    default: return Fail($"unknown command '{args[0]}'");
                }
            }
            catch (Exception ex)
            {
                // MINREF_TRACE=1 for the whole stack: an internal failure is a bug report, not a usage error.
                var trace = Environment.GetEnvironmentVariable("MINREF_TRACE") == "1";
                Console.Error.WriteLine($"error: {(trace ? ex.ToString() : ex.Message)}");
                return 2;
            }
        }

        private static int Verify(List<string> args)
        {
            var options = VerifyOptions.Parse(args, out var error);
            return options == null ? Fail(error) : Verifier.Run(options);
        }

        private static int Regenerate(List<string> args)
        {
            if (args.Count > 1) return Fail("regenerate takes at most one directory");

            var directory = args.Count == 1 ? args[0] : "Stubs";
            var file = Path.Combine(directory, ArgsFile);
            if (!File.Exists(file)) return Fail($"{file} not found - run init or generate first");

            // The saved paths are relative to the stubs directory.
            Environment.CurrentDirectory = Path.GetFullPath(directory);
            var saved = File.ReadAllLines(ArgsFile).Where(l => l.Length > 0).ToList();

            // A parallel build (Visual Studio's default) ends every project with its own regenerate of the
            // same stubs. Run side by side, they did all the work twice and built each project in Debug
            // twice, into one obj\Debug. One at a time instead: the next finds the stubs current, or
            // regenerates from the newest outputs.
            using (var mutex = new Mutex(false, "MinRef-" + RegenerateStamp.Key(Environment.CurrentDirectory)))
            {
                try
                {
                    if (!mutex.WaitOne(TimeSpan.FromMinutes(5)))
                    {
                        Console.Error.WriteLine("warning: another regenerate of these stubs has run for 5 minutes; skipped");
                        return 0;
                    }
                }
                catch (AbandonedMutexException) { }   // its holder died mid-run; the mutex is ours now

                try
                {
                    // Stubs made by init name the projects, not the assemblies: those are re-read on every run.
                    return saved.Contains(Initializer.ProjectOption)
                        ? Initializer.Regenerate(saved, Environment.CurrentDirectory)
                        : Generate(saved);
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
        }

        /// <param name="saveArgs">False when the caller records its own way to regenerate (init).</param>
        public static int Generate(List<string> args, bool saveArgs = true)
        {
            var options = GenerateOptions.Parse(args, out var error);
            if (options == null) return Fail(error);

            // Every assembly in --refs, by the name inside the file.
            var resolver = new ReferenceResolver(options.ReferencesDirectories, options.SearchDirectories);
            var searched = string.Join(", ", options.ReferencesDirectories);
            if (resolver.Assemblies.Count == 0) return Fail($"no assemblies found in {searched}");

            var missing = options.Targets.FirstOrDefault(t => !resolver.Assemblies.ContainsKey(t));
            if (missing != null) return Fail($"--target {missing}: no assembly of that name in {searched}");

            var targets = new HashSet<string>(
                options.Targets.Count > 0 ? options.Targets : resolver.Assemblies.Keys, StringComparer.OrdinalIgnoreCase);

            // What the consumers need.
            var collector = new SurfaceCollector(options, targets, resolver.Assemblies);
            var surface = collector.Collect(new ReaderParameters { AssemblyResolver = resolver });
            if (surface.Types.Count == 0)
            {
                // Not a usage error: the usage text after it buried the message.
                Console.Error.WriteLine("error: the given assemblies use nothing from the target assemblies");
                return 2;
            }

            Console.WriteLine($"{surface.Types.Count} types, {surface.Members.Count} members kept");

            // One trimmed assembly, and its listing, per assembly that contributes anything.
            Directory.CreateDirectory(options.OutputDirectory);

            // The assemblies kept types live in - and the facades whose forwarders lead to them.
            var facades = targets.Where(resolver.Assemblies.ContainsKey).SelectMany(t => resolver.Assemblies[t])
                .Where(a => a.MainModule.ExportedTypes.Any(e => AssemblyTrimmer.ForwardsToKept(e, surface)));
            var stubbed = surface.Types.Select(t => t.Module.Assembly).Concat(facades).Distinct()
                .OrderBy(a => a.Name.Name, StringComparer.Ordinal).ThenBy(a => a.Name.Version)
                .ToList();

            var fileNames = stubbed.GroupBy(a => Path.GetFileName(a.MainModule.FileName), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(a => a.Name.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count(), StringComparer.OrdinalIgnoreCase);

            var written = new List<string>();
            foreach (var assembly in stubbed)
            {
                var file = Path.GetFileName(assembly.MainModule.FileName);
                var stub = StubPath(assembly.Name, file, resolver.Assemblies[assembly.Name.Name].Count > 1, fileNames[file] > 1);
                WriteStub(assembly, surface, options.OutputDirectory, stub);
                written.Add(Path.ChangeExtension(stub, ListingExtension));
            }

            RemoveStaleStubs(options.OutputDirectory, written);

            if (saveArgs)
                RepositoryFiles.WriteIfChanged(Path.Combine(options.OutputDirectory, ArgsFile), options.ToArgs(options.OutputDirectory));

            return 0;
        }

        /// <summary>
        /// Where the stub goes, relative to the stubs directory: under the original's file name, which
        /// publicizers match by (Krafs.Publicizer's `Publicize Include="FeatureLib"` missed a stub named
        /// FeatureLib.1.0.0.0.dll; SPT's hollowed.dll holds Assembly-CSharp). Several versions of one
        /// assembly - a project per SDK release - get a folder each, Name.Version/; so do two assemblies
        /// that share a file name.
        /// </summary>
        public static string StubPath(AssemblyNameReference assembly, string fileName, bool versioned, bool sharedFileName) =>
            versioned ? $"{assembly.Name}.{assembly.Version}/{fileName}"
          : sharedFileName ? $"{assembly.Name}/{fileName}"
          : fileName;

        /// <param name="stub">The stub's path relative to <paramref name="output"/> (see StubPath).</param>
        private static void WriteStub(AssemblyDefinition assembly, Surface surface, string output, string stub)
        {
            var types = surface.Types.Count(t => t.Module.Assembly == assembly);
            var members = surface.Members.Count(m => m.DeclaringType.Module.Assembly == assembly);

            var path = Path.Combine(output, stub);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            try { AssemblyTrimmer.Write(assembly, surface, path); }
            catch (Exception ex) when (!(ex is IOException))
            {
                // Cecil's own messages ("Stream was not readable") do not say which of many assemblies.
                throw new InvalidOperationException($"writing {stub} (from {assembly.MainModule.FileName}): {ex.Message}", ex);
            }
            RepositoryFiles.WriteIfChanged(Path.ChangeExtension(path, ListingExtension), AssemblyTrimmer.Listing(assembly));

            var size = new FileInfo(path).Length / 1024.0;
            Console.WriteLine($"  {stub,-32} {types,5} types {members,6} members {size,8:F1} KB");
        }

        /// <summary>
        /// An assembly this run no longer needs. Only MinRef's own pairs are removed - a DLL with its
        /// listing beside it - so nothing else in the directory is ever touched.
        /// </summary>
        /// <param name="current">The listings written, relative to <paramref name="output"/>.</param>
        private static void RemoveStaleStubs(string output, IEnumerable<string> current)
        {
            var keep = new HashSet<string>(current.Select(c => c.Replace('\\', '/')), StringComparer.OrdinalIgnoreCase);

            foreach (var listing in Directory.GetFiles(output, "*" + ListingExtension, SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(output, listing).Replace('\\', '/');
                if (keep.Contains(relative)) continue;

                File.Delete(listing);
                var stem = listing.Substring(0, listing.Length - ListingExtension.Length);
                foreach (var extension in new[] { ".dll", ".exe" })
                    File.Delete(stem + extension);

                var folder = Path.GetDirectoryName(listing);
                if (!string.Equals(Path.GetFullPath(folder), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase) &&
                    !Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(folder);

                Console.WriteLine($"  {relative.Substring(0, relative.Length - ListingExtension.Length),-32} removed (no longer used)");
            }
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
