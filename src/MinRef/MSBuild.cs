using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;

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
            Console.WriteLine($"building {Path.GetFileName(project)} {configuration}{(extra.Length > 0 ? " against the stubs" : "")}");

            var result = Dotnet(new[] { "build", project, "-c", configuration, "-nologo", "-v", "q" }.Concat(extra));
            output = result.Output;
            if (result.Code == 0) return true;

            Console.Error.WriteLine(result.Output);
            Console.Error.WriteLine($"error: build failed: {project}");
            return false;
        }

        public static string GetProperty(string project, string name, string configuration = "Release")
        {
            // Two properties, because MSBuild prints a lone one as bare text rather than JSON.
            var result = Dotnet(new[] { "msbuild", project, "-p:Configuration=" + configuration, "-getProperty:" + name, "-getProperty:MSBuildProjectName" });
            if (result.Code != 0) throw new InvalidOperationException($"could not evaluate {project}:\n{result.Output}");

            return Property(JsonDocument.Parse(result.Stdout).RootElement, name);
        }

        /// <returns>
        /// Output is everything, for messages. Stdout alone is what -getProperty/-getItem print as JSON:
        /// MSBuild writes warnings to stderr even then (NU1510 in GeometryExtensions), and read together
        /// with the JSON they made it unparseable.
        /// </returns>
        public static (int Code, string Output, string Stdout) Dotnet(IEnumerable<string> args)
        {
            var info = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);

            // Regenerate runs inside a build; a nested build that triggered MinRef.props' regenerate again
            // would recurse without end (it did: ResolveReferences builds project references). The global
            // property reaches every project a nested build touches.
            if (info.ArgumentList[0] == "build" || info.ArgumentList[0] == "msbuild")
            {
                info.ArgumentList.Add("-p:MinRefAutoRegenerate=false");

                var solution = info.ArgumentList.Count > 1 ? Solution(info.ArgumentList[1]) : null;
                if (solution != null)
                {
                    var directory = Path.GetDirectoryName(solution) + Path.DirectorySeparatorChar;
                    info.ArgumentList.Add("-p:SolutionDir=" + directory);
                    info.ArgumentList.Add("-p:SolutionPath=" + solution);
                    info.ArgumentList.Add("-p:SolutionName=" + Path.GetFileNameWithoutExtension(solution));
                    info.ArgumentList.Add("-p:SolutionFileName=" + Path.GetFileName(solution));
                    info.ArgumentList.Add("-p:SolutionExt=" + Path.GetExtension(solution));
                }
            }

            using (var process = Process.Start(info))
            {
                var error = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                return (process.ExitCode, output + error.Result, output);
            }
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

        private static readonly Dictionary<string, string> Solutions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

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
