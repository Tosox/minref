using Mono.Cecil;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MinRef
{
    /// <summary>
    /// Resolves the references directories by the assembly name inside each file, not the file name.
    /// A stripped or renamed copy (Assembly-CSharp shipped as hollowed.dll, say) was otherwise
    /// silently stubbed as nothing: the assembly was neither a target nor resolvable.
    ///
    /// Several versions of one name are kept apart, and a reference resolves to its own version: one
    /// repository often builds against two releases of an SDK, a project per release (GeometryExtensions:
    /// AutoCAD 2024 and 2025). Keyed by name alone, the second version was dropped and both projects got
    /// the first one's stub.
    /// </summary>
    internal sealed class ReferenceResolver : DefaultAssemblyResolver
    {
        /// <summary>Every assembly in the references directories, by assembly name; one entry per version.</summary>
        public readonly Dictionary<string, List<AssemblyDefinition>> Assemblies =
            new Dictionary<string, List<AssemblyDefinition>>(StringComparer.OrdinalIgnoreCase);

        public ReferenceResolver(IEnumerable<string> directories, IEnumerable<string> searchOnly)
        {
            foreach (var directory in directories.Concat(searchOnly).Where(Directory.Exists)) AddSearchDirectory(directory);

            // .exe too: a plugin compiles against its host program (KeePass.exe).
            foreach (var path in directories.SelectMany(d => Directory.GetFiles(d, "*.dll").Concat(Directory.GetFiles(d, "*.exe"))))
            {
                AssemblyDefinition assembly;
                try { assembly = Read(path, this); }
                catch (BadImageFormatException) { continue; }   // native DLLs sit beside managed ones

                var name = assembly.Name.Name;
                if (!Assemblies.TryGetValue(name, out var versions)) Assemblies[name] = versions = new List<AssemblyDefinition>();

                if (versions.Any(v => v.Name.Version == assembly.Name.Version))
                {
                    Console.Error.WriteLine($"warning: {Path.GetFileName(path)} is a second copy of {name} {assembly.Name.Version}, ignored");
                    continue;
                }

                versions.Add(assembly);
                RegisterAssembly(assembly);
            }
        }

        /// <summary>Every version of every name.</summary>
        public IEnumerable<AssemblyDefinition> All => Assemblies.Values.SelectMany(v => v);

        /// <summary>The version the reference names; failing that the newest, as the one version was before.</summary>
        public override AssemblyDefinition Resolve(AssemblyNameReference name)
        {
            if (Assemblies.TryGetValue(name.Name, out var versions))
                return versions.FirstOrDefault(v => v.Name.Version == name.Version)
                    ?? versions.OrderByDescending(v => v.Name.Version).First();

            // Failures remembered too - Cecil caches only what it finds. A large consumer resolves the definition
            // of every generic it calls (CheckConstraints), many in assemblies on no search path (Unity modules):
            // each miss probed every directory again and threw, and EndlessHostRoles spent minutes on it.
            if (_searched.TryGetValue(name.FullName, out var known))
                return known ?? throw new AssemblyResolutionException(name);

            try { return _searched[name.FullName] = base.Resolve(name, new ReaderParameters { AssemblyResolver = this, InMemory = true }); }
            catch (AssemblyResolutionException) { _searched[name.FullName] = null; throw; }
        }

        private readonly Dictionary<string, AssemblyDefinition> _searched = new Dictionary<string, AssemblyDefinition>(StringComparer.Ordinal);

        /// <summary>
        /// Into memory, the file closed at once. Held open, a reference that is also a consumer's output
        /// (the ADN Revit labs reference Lab 1's bin\Debug\IntroCs.dll) locked it, and init's Debug proof
        /// could not rebuild it (MSB3027, locked by MinRef itself).
        /// </summary>
        public static AssemblyDefinition Read(string path, IAssemblyResolver resolver = null) =>
            AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
    }
}
