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
                try { assembly = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = this }); }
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
            if (!Assemblies.TryGetValue(name.Name, out var versions)) return base.Resolve(name);

            return versions.FirstOrDefault(v => v.Name.Version == name.Version)
                ?? versions.OrderByDescending(v => v.Name.Version).First();
        }
    }
}
