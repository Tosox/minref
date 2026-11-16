using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Tasks;

namespace MinRef
{
    /// <summary>Running dotnet, and reading what `dotnet msbuild -getProperty/-getItem` prints.</summary>
    internal static class MSBuild
    {
        public static bool Build(string project, string configuration, params string[] extra) =>
            Build(project, configuration, out _, extra);

        /// <param name="output">What the build printed - the compiler errors, when it failed.</param>
        public static bool Build(string project, string configuration, out string output, params string[] extra)
        {
            var stubs = extra.Contains("-p:MinRefUseReal=false");
            Console.WriteLine($"building {Path.GetFileName(project)} {configuration}{(stubs ? " against the stubs" : "")}");

            var result = Dotnet(new[] { "build", project, "-c", configuration, "-nologo", "-v", "q" }.Concat(extra));
            output = result.Output;
            if (result.Code == 0) return true;

            Console.Error.WriteLine(result.Output);
            Console.Error.WriteLine($"error: build failed: {project}");
            return false;
        }

        public static string GetProperty(string project, string name, string configuration = "Release", string framework = null) =>
            GetProperties(project, new[] { name }, configuration, framework)[name];

        /// <summary>Several properties from one evaluation: each costs half a second, most of it start-up.</summary>
        public static Dictionary<string, string> GetProperties(string project, IEnumerable<string> names, string configuration = "Release",
                                                               string framework = null)
        {
            // MSBuildProjectName too, because MSBuild prints a lone property as bare text rather than JSON.
            var wanted = names.ToList();
            var args = new List<string> { "msbuild", project, "-p:Configuration=" + configuration, "-getProperty:MSBuildProjectName" };
            args.AddRange(wanted.Select(n => "-getProperty:" + n));
            if (framework != null) args.Add("-p:TargetFramework=" + framework);

            var result = Dotnet(args);
            if (result.Code != 0) throw new InvalidOperationException($"could not evaluate {project}:\n{result.Output}");

            var json = JsonDocument.Parse(result.Stdout).RootElement;
            return wanted.ToDictionary(n => n, n => Property(json, n));
        }

        /// <summary>
        /// Evaluations side by side, results in order. They only read, and run in their own processes: one
        /// after another they were 77% of a regenerate (35 of 42 MSBuild calls in the Revit samples). Builds
        /// stay one at a time - they share outputs and project references.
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
                // The first failure as itself: "One or more errors occurred" said nothing.
                ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw();
            }
            return results.ToList();
        }

        /// <returns>
        /// Output is everything, for messages. Stdout alone is what -getProperty/-getItem print as JSON:
        /// MSBuild writes warnings to stderr even then (NU1510 in GeometryExtensions), and read together
        /// with the JSON they made it unparseable.
        /// </returns>
        public static (int Code, string Output, string Stdout) Dotnet(IEnumerable<string> args)
        {
            var list = args.ToList();

            // Regenerate runs inside a build; a nested build that triggered MinRef.props' regenerate again
            // would recurse without end (it did: ResolveReferences builds project references). The global
            // property reaches every project a nested build touches.
            var isBuild = list[0] == "build" || list[0] == "msbuild";
            if (isBuild)
            {
                list.Add("-p:MinRefAutoRegenerate=false");

                var solution = list.Count > 1 ? Solution(list[1]) : null;
                if (solution != null)
                {
                    var directory = Path.GetDirectoryName(solution) + Path.DirectorySeparatorChar;
                    list.Add("-p:SolutionDir=" + directory);
                    list.Add("-p:SolutionPath=" + solution);
                    list.Add("-p:SolutionName=" + Path.GetFileNameWithoutExtension(solution));
                    list.Add("-p:SolutionFileName=" + Path.GetFileName(solution));
                    list.Add("-p:SolutionExt=" + Path.GetExtension(solution));
                }
            }

            var useExe = isBuild && Executable != null;
            var info = new ProcessStartInfo(useExe ? Executable : "dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var arg in useExe ? ForMSBuildExe(list) : list) info.ArgumentList.Add(arg);

            using (var process = Process.Start(info))
            {
                var error = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                return (process.ExitCode, output + error.Result, output);
            }
        }

        // ----- MSBuild.exe -----

        /// <summary>
        /// MSBuild.exe instead of the dotnet CLI (init --msbuild), for projects only Visual Studio's MSBuild
        /// builds: binary .resx resources in old-style WinForms projects (MSB3822 under dotnet - keepassrpc,
        /// keechallenge), T4 templates (KeePassRDP). Null: dotnet.
        /// </summary>
        public static string Executable;

        /// <summary>The --msbuild value: a path, or "vs" for the newest Visual Studio's, found by vswhere.</summary>
        public static string Locate(string value)
        {
            if (!value.Equals("vs", StringComparison.OrdinalIgnoreCase))
                return File.Exists(value) ? Path.GetFullPath(value) : null;

            var vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                                       "Microsoft Visual Studio", "Installer", "vswhere.exe");
            if (!File.Exists(vswhere)) return null;

            var info = new ProcessStartInfo(vswhere) { RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var arg in new[] { "-latest", "-products", "*", "-requires", "Microsoft.Component.MSBuild", "-find", @"MSBuild\**\Bin\MSBuild.exe" })
                info.ArgumentList.Add(arg);

            using (var process = Process.Start(info))
            {
                var found = process.StandardOutput.ReadToEnd().Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                process.WaitForExit();
                return found != null && File.Exists(found) ? found : null;
            }
        }

        /// <summary>`dotnet build` / `dotnet msbuild` arguments, as MSBuild.exe takes them.</summary>
        private static List<string> ForMSBuildExe(List<string> args)
        {
            var result = new List<string>();
            var restore = args[0] == "build";

            for (var i = 1; i < args.Count; i++)
            {
                switch (args[i])
                {
                    case "-c": result.Add("-p:Configuration=" + args[++i]); break;
                    case "-f": result.Add("-p:TargetFramework=" + args[++i]); break;
                    case "-o": result.Add("-p:OutDir=" + args[++i].TrimEnd('\\', '/') + Path.DirectorySeparatorChar); break;
                    case "-v": result.Add("-v:" + args[++i]); break;
                    case "--no-restore": restore = false; break;
                    default: result.Add(args[i]); break;
                }
            }

            if (restore) result.Add("-restore");
            return result;
        }

        // ----- the solution -----

        /// <summary>
        /// The nearest solution that lists the project, or null. A solution build - Visual Studio's, or
        /// `dotnet build X.sln` - sets $(SolutionDir), and projects import through it (the Revit SDK
        /// samples: `$(SolutionDir)VSProps\...`). MinRef builds each project on its own, where it was empty
        /// and the import failed, so every call gets the properties the solution would have set.
        /// </summary>
        private static string Solution(string project)
        {
            if (!project.EndsWith("proj", StringComparison.OrdinalIgnoreCase) || !File.Exists(project)) return null;

            var full = Path.GetFullPath(project);
            if (Solutions.TryGetValue(full, out var cached)) return cached;

            string found = null;
            for (var directory = Path.GetDirectoryName(full); directory != null && found == null; directory = Path.GetDirectoryName(directory))
            {
                // Both formats quote the path: "rel\X.csproj" in .sln, Path="rel\X.csproj" in .slnx.
                var listed = "\"" + Path.GetRelativePath(directory, full).Replace('/', '\\') + "\"";
                found = Directory.EnumerateFiles(directory)
                    .Where(f => f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault(f => File.ReadAllText(f).Replace('/', '\\').Contains(listed, StringComparison.OrdinalIgnoreCase));
            }

            return Solutions[full] = found;
        }

        private static readonly ConcurrentDictionary<string, string> Solutions = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // ----- the JSON -----

        public static IEnumerable<JsonElement> Items(JsonElement json, string type) =>
            json.TryGetProperty("Items", out var items) && items.TryGetProperty(type, out var list)
                ? list.EnumerateArray()
                : Enumerable.Empty<JsonElement>();

        public static string Property(JsonElement json, string name) =>
            json.GetProperty("Properties").TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";

        public static string Metadata(JsonElement item, string name) =>
            item.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";
    }
}
