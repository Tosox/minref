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
        /// A type from a generic type's own signatures, with that type's parameters replaced by the
        /// arguments of <paramref name="context"/>: IList&lt;T&gt;'s T this[int] read through IList&lt;Thing&gt;
        /// is Thing this[int]. Method-level parameters are left alone. Null context: unchanged.
        /// </summary>
        public static TypeReference Substitute(this TypeReference type, GenericInstanceType context)
        {
            if (context == null) return type;
            switch (type)
            {
                case GenericParameter gp when gp.Type == GenericParameterType.Type && gp.Position < context.GenericArguments.Count:
                    return context.GenericArguments[gp.Position];
                case GenericInstanceType instance:
                    var copy = new GenericInstanceType(instance.ElementType);
                    foreach (var argument in instance.GenericArguments) copy.GenericArguments.Add(argument.Substitute(context));
                    return copy;
                case ArrayType array:
                    return new ArrayType(array.ElementType.Substitute(context), array.Rank);
                case ByReferenceType byRef:
                    return new ByReferenceType(byRef.ElementType.Substitute(context));
                default:
                    return type;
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
