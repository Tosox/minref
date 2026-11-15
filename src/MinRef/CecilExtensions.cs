using Mono.Cecil;
using System.Collections.Generic;

namespace MinRef
{
    internal static class CecilExtensions
    {
        public static string AssemblyName(this TypeDefinition type) => type.Module.Assembly.Name.Name;

        /// <summary>
        /// The assembly a reference points into, read from metadata alone - no resolver, so it works
        /// with nothing else on disk. Null for scopes that name no assembly.
        /// </summary>
        public static string ScopeAssembly(this TypeReference type)
        {
            while (type.IsNested) type = type.DeclaringType;
            switch (type.Scope)
            {
                case AssemblyNameReference an: return an.Name;
                case ModuleDefinition md: return md.Assembly.Name.Name;
                default: return null;
            }
        }

        /// <summary>
        /// The named types a signature type is built from: arrays, by-refs and pointers peeled off,
        /// generic instances split into their arguments and then their definition. Generic parameters
        /// name no type and are skipped.
        /// </summary>
        public static IEnumerable<TypeReference> NamedTypes(this TypeReference type)
        {
            while (type is TypeSpecification spec)
            {
                if (type is GenericInstanceType instance)
                    foreach (var argument in instance.GenericArguments)
                        foreach (var named in argument.NamedTypes())
                            yield return named;
                type = spec.ElementType;
            }

            if (!(type is GenericParameter)) yield return type;
        }
    }
}
