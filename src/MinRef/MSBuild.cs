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
        public static bool Build(string project, string configuration, params string[] extra)
        {
            Console.WriteLine($"building {Path.GetFileName(project)} {configuration}{(extra.Length > 0 ? " against the stubs" : "")}");

            var result = Dotnet(new[] { "build", project, "-c", configuration, "-nologo", "-v", "q" }.Concat(extra));
            if (result.Code == 0) return true;

            Console.Error.WriteLine(result.Output);
            Console.Error.WriteLine($"error: build failed: {project}");
            return false;
        }

        public static string GetProperty(string project, string name)
        {
            // Two properties, because MSBuild prints a lone one as bare text rather than JSON.
            var result = Dotnet(new[] { "msbuild", project, "-p:Configuration=Release", "-getProperty:" + name, "-getProperty:MSBuildProjectName" });
            if (result.Code != 0) throw new InvalidOperationException($"could not evaluate {project}:\n{result.Output}");

            return Property(JsonDocument.Parse(result.Output).RootElement, name);
        }

        public static (int Code, string Output) Dotnet(IEnumerable<string> args)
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
                info.ArgumentList.Add("-p:MinRefAutoRegenerate=false");

            using (var process = Process.Start(info))
            {
                var error = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                return (process.ExitCode, output + error.Result);
            }
        }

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
