using Mono.Cecil;
using MinRef.Projects;
using MinRef.Trimming;

namespace MinRef.Commands;

/// <summary>
/// The generate step: reads the consumers' compiled assemblies and writes, for every target assembly
/// they use, a trimmed copy and a listing of what it keeps.
/// </summary>
internal static class Generator
{
    /// <summary>The options of the last run, saved beside the stubs. Not .rsp: the stock Visual Studio gitignore drops those.</summary>
    public const string ArgsFile = "minref.args";

    /// <summary>Written beside every trimmed assembly; also how MinRef recognises its own output.</summary>
    public const string ListingExtension = ".api.txt";

    /// <param name="saveArgs">False when the caller records its own way to regenerate (init).</param>
    public static int Run(GenerateOptions options, bool saveArgs = true)
    {
        var resolver = new ReferenceResolver(options.ReferencesDirectories, options.SearchDirectories);
        var searched = string.Join(", ", options.ReferencesDirectories);
        if (resolver.Assemblies.Count == 0) throw new UsageException($"no assemblies found in {searched}");

        if (options.Targets.FirstOrDefault(t => !resolver.Assemblies.ContainsKey(t)) is string missing)
            throw new UsageException($"--target {missing}: no assembly of that name in {searched}");

        var targets = new HashSet<string>(
            options.Targets.Count > 0 ? options.Targets : resolver.Assemblies.Keys, StringComparer.OrdinalIgnoreCase);

        var surface = new SurfaceCollector(options, targets, resolver).Collect();
        if (surface.Types.Count == 0) return Program.Fail("the given assemblies use nothing from the target assemblies");

        Console.WriteLine($"{surface.Types.Count} types, {surface.Members.Count} members kept");
        Directory.CreateDirectory(options.OutputDirectory);

        // Stubbed: the assemblies kept types live in, and the facades whose forwarders lead to them.
        var facades = targets.Where(resolver.Assemblies.ContainsKey).SelectMany(t => resolver.Assemblies[t])
            .Where(a => a.MainModule.ExportedTypes.Any(e => AssemblyTrimmer.ForwardsToKept(e, surface)));
        var stubbed = surface.Types.Select(t => t.Module.Assembly).Concat(facades).Distinct()
            .OrderBy(a => a.Name.Name, StringComparer.Ordinal).ThenBy(a => a.Name.Version)
            .ToList();

        var namesPerFile = stubbed.GroupBy(FileName, StringComparer.OrdinalIgnoreCase).ToDictionary(
            g => g.Key,
            g => g.Select(a => a.Name.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            StringComparer.OrdinalIgnoreCase);

        List<string> listings = [];
        foreach (var assembly in stubbed)
        {
            var file = FileName(assembly);
            var versioned = resolver.Assemblies[assembly.Name.Name].Count > 1;
            var stub = StubPath(assembly.Name.Name, assembly.Name.Version, file, versioned, namesPerFile[file] > 1);

            WriteStub(assembly, surface, options.OutputDirectory, stub);
            listings.Add(Path.ChangeExtension(stub, ListingExtension));
        }

        RemoveStaleStubs(options.OutputDirectory, listings);

        if (saveArgs)
            RepositoryFiles.WriteIfChanged(Path.Combine(options.OutputDirectory, ArgsFile), options.ToArgs());

        return ExitCode.Ok;
    }

    /// <summary>
    /// Where a stub goes, relative to the stubs directory. It keeps the original's file name, which
    /// publicizers match by. Several versions of one assembly get a folder each, and so do two
    /// assemblies that share a file name.
    /// </summary>
    public static string StubPath(string assembly, Version version, string fileName, bool versioned, bool sharedFileName) =>
        versioned ? $"{assembly}.{version}/{fileName}"
      : sharedFileName ? $"{assembly}/{fileName}"
      : fileName;

    /// <summary>The stub written for an assembly, in whichever of <see cref="StubPath"/>'s forms; null when there is none.</summary>
    public static string? FindStub(string stubs, string assembly, Version version, string fileName) =>
        new[]
        {
            StubPath(assembly, version, fileName, versioned: true, sharedFileName: false),
            StubPath(assembly, version, fileName, versioned: false, sharedFileName: true),
            StubPath(assembly, version, fileName, versioned: false, sharedFileName: false),
        }
        .FirstOrDefault(stub => File.Exists(Path.ChangeExtension(Path.Combine(stubs, stub), ListingExtension)));

    private static string FileName(AssemblyDefinition assembly) => Path.GetFileName(assembly.MainModule.FileName);

    private static void WriteStub(AssemblyDefinition assembly, Surface surface, string output, string stub)
    {
        var types = surface.Types.Count(t => t.Module.Assembly == assembly);
        var members = surface.Members.Count(m => m.DeclaringType.Module.Assembly == assembly);

        var path = Path.Combine(output, stub);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            AssemblyTrimmer.Write(assembly, surface, path);
        }
        catch (Exception ex) when (ex is not IOException)
        {
            // Cecil's own messages do not say which of many assemblies failed.
            throw new InvalidOperationException($"writing {stub} (from {assembly.MainModule.FileName}): {ex.Message}", ex);
        }
        RepositoryFiles.WriteIfChanged(Path.ChangeExtension(path, ListingExtension), AssemblyTrimmer.Listing(assembly));

        var size = new FileInfo(path).Length / 1024.0;
        Console.WriteLine($"  {stub,-32} {types,5} types {members,6} members {size,8:F1} KB");
    }

    /// <summary>
    /// Deletes stubs this run no longer wrote. Only MinRef's own pairs - an assembly with its listing
    /// beside it - so nothing else in the directory is touched.
    /// </summary>
    /// <param name="current">The listings just written, relative to <paramref name="output"/>.</param>
    private static void RemoveStaleStubs(string output, IEnumerable<string> current)
    {
        var keep = new HashSet<string>(current.Select(c => c.Replace('\\', '/')), StringComparer.OrdinalIgnoreCase);

        foreach (var listing in Directory.GetFiles(output, "*" + ListingExtension, SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(output, listing).Replace('\\', '/');
            if (keep.Contains(relative)) continue;

            File.Delete(listing);
            var stem = listing[..^ListingExtension.Length];
            File.Delete(stem + ".dll");
            File.Delete(stem + ".exe");

            var folder = Path.GetDirectoryName(listing)!;
            if (!string.Equals(Path.GetFullPath(folder), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase) &&
                !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);

            Console.WriteLine($"  {relative[..^ListingExtension.Length],-32} removed (no longer used)");
        }
    }
}
