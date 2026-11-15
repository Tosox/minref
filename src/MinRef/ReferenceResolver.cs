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
    /// </summary>
    internal sealed class ReferenceResolver : DefaultAssemblyResolver
    {
        /// <summary>Every assembly in the references directory, by assembly name.</summary>
        public readonly Dictionary<string, AssemblyDefinition> Assemblies =
            new Dictionary<string, AssemblyDefinition>(StringComparer.OrdinalIgnoreCase);

        public ReferenceResolver(IEnumerable<string> directories, IEnumerable<string> searchOnly)
        {
            foreach (var directory in directories.Concat(searchOnly).Where(Directory.Exists)) AddSearchDirectory(directory);

            foreach (var path in directories.SelectMany(d => Directory.GetFiles(d, "*.dll")))
            {
                AssemblyDefinition assembly;
                try { assembly = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = this }); }
                catch (BadImageFormatException) { continue; }   // native DLLs sit beside managed ones

                var name = assembly.Name.Name;
                if (Assemblies.ContainsKey(name))
                {
                    Console.Error.WriteLine($"warning: {Path.GetFileName(path)} is a second copy of {name}, ignored");
                    continue;
                }

                Assemblies[name] = assembly;
                RegisterAssembly(assembly);
            }
        }
    }
}
