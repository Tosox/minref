using Mono.Cecil;
using System;
using System.Collections.Generic;
using System.IO;

namespace MinRef
{
    /// <summary>
    /// Resolves the references directory by the assembly name inside each file, not the file name.
    /// SPT ships Assembly-CSharp as hollowed.dll, and a by-file-name lookup silently stubbed nothing
    /// for it: the assembly was neither a target nor resolvable.
    /// </summary>
    internal sealed class ReferenceResolver : DefaultAssemblyResolver
    {
        /// <summary>Every assembly in the references directory, by assembly name.</summary>
        public readonly Dictionary<string, AssemblyDefinition> Assemblies =
            new Dictionary<string, AssemblyDefinition>(StringComparer.OrdinalIgnoreCase);

        public ReferenceResolver(string directory)
        {
            AddSearchDirectory(directory);

            foreach (var path in Directory.GetFiles(directory, "*.dll"))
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
