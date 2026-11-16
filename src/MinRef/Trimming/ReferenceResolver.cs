using Mono.Cecil;

namespace MinRef.Trimming;

/// <summary>
/// Resolves by the assembly name inside each file, not the file name: a renamed copy still resolves.
/// Several versions of one name are kept apart, and a reference resolves to its own version - one
/// repository can build against two releases of an SDK.
/// </summary>
internal sealed class ReferenceResolver : DefaultAssemblyResolver
{
    private readonly Dictionary<string, AssemblyDefinition?> _searched = new(StringComparer.Ordinal);

    /// <summary>Every assembly in the references directories, by assembly name; one entry per version.</summary>
    public Dictionary<string, List<AssemblyDefinition>> Assemblies { get; } = new(StringComparer.OrdinalIgnoreCase);

    public ReferenceResolver(IReadOnlyCollection<string> directories, IEnumerable<string> searchOnly)
    {
        foreach (var directory in directories.Concat(searchOnly).Where(Directory.Exists)) AddSearchDirectory(directory);

        // .exe too: a plugin compiles against its host program.
        foreach (var path in directories.SelectMany(d => Directory.GetFiles(d, "*.dll").Concat(Directory.GetFiles(d, "*.exe"))))
        {
            AssemblyDefinition assembly;
            try { assembly = Read(path, this); }
            catch (BadImageFormatException) { continue; }   // native DLLs sit beside managed ones

            var name = assembly.Name.Name;
            if (!Assemblies.TryGetValue(name, out var versions)) Assemblies[name] = versions = [];

            if (versions.Any(v => v.Name.Version == assembly.Name.Version))
            {
                Console.Error.WriteLine($"warning: {Path.GetFileName(path)} is a second copy of {name} {assembly.Name.Version}, ignored");
                continue;
            }

            versions.Add(assembly);
            RegisterAssembly(assembly);
        }
    }

    /// <summary>The version the reference names; failing that, the newest.</summary>
    public override AssemblyDefinition Resolve(AssemblyNameReference name)
    {
        if (Assemblies.TryGetValue(name.Name, out var versions))
            return versions.FirstOrDefault(v => v.Name.Version == name.Version)
                ?? versions.OrderByDescending(v => v.Name.Version).First();

        // Cecil caches only what it finds. Misses are cached here: each one probes every directory and throws.
        if (_searched.TryGetValue(name.FullName, out var known))
            return known ?? throw new AssemblyResolutionException(name);

        try
        {
            return _searched[name.FullName] = base.Resolve(name, new ReaderParameters { AssemblyResolver = this, InMemory = true });
        }
        catch (AssemblyResolutionException)
        {
            _searched[name.FullName] = null;
            throw;
        }
    }

    /// <summary>
    /// Reads into memory and closes the file: a reference can be another project's build output,
    /// which a later build must be able to overwrite.
    /// </summary>
    public static AssemblyDefinition Read(string path, IAssemblyResolver? resolver = null) =>
        AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
}
