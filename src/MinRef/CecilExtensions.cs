using Mono.Cecil;
using System.Collections.Generic;
using System.Linq;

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
        /// Every named type a signature type is built from: arrays, by-refs and pointers peeled off,
        /// generic instances split into their arguments, function pointers into their parameters - and
        /// the modifier types of modreq/modopt, which a trimmed assembly must keep too (an `init`
        /// setter's modreq names IsExternalInit, often the library's own internal copy).
        /// Generic parameters name no type and are skipped.
        /// </summary>
        public static IEnumerable<TypeReference> NamedTypes(this TypeReference type)
        {
            while (type is TypeSpecification specification)
            {
                switch (type)
                {
                    case GenericInstanceType instance:
                        foreach (var named in instance.GenericArguments.SelectMany(NamedTypes)) yield return named;
                        break;

                    case IModifierType modified:
                        foreach (var named in modified.ModifierType.NamedTypes()) yield return named;
                        break;

                    // A TypeSpecification too, with no element type: handled after the loop, it was never
                    // reached - FFXIVClientStructs' virtual tables kept fields of delegate*<hkTypeInfoRegistry*>
                    // without the type, and Cecil refused to write the stub.
                    case FunctionPointerType function:
                        foreach (var named in function.ReturnType.NamedTypes()) yield return named;
                        foreach (var named in function.Parameters.SelectMany(p => p.ParameterType.NamedTypes())) yield return named;
                        yield break;
                }

                type = specification.ElementType;
            }

            if (type != null && !(type is GenericParameter)) yield return type;
        }

        /// <summary>Everything in a type that can carry custom attributes, the type itself included.</summary>
        public static IEnumerable<ICustomAttributeProvider> AttributeProviders(this TypeDefinition type)
        {
            yield return type;

            foreach (var provider in GenericProviders(type.GenericParameters)) yield return provider;
            foreach (var implementation in type.Interfaces) yield return implementation;
            foreach (var field in type.Fields) yield return field;
            foreach (var property in type.Properties) yield return property;
            foreach (var @event in type.Events) yield return @event;

            foreach (var method in type.Methods)
                foreach (var provider in method.AttributeProviders())
                    yield return provider;
        }

        /// <summary>A method, its return, its parameters and its generic parameters with their constraints.</summary>
        public static IEnumerable<ICustomAttributeProvider> AttributeProviders(this MethodDefinition method)
        {
            yield return method;
            yield return method.MethodReturnType;

            foreach (var parameter in method.Parameters) yield return parameter;
            foreach (var provider in GenericProviders(method.GenericParameters)) yield return provider;
        }

        private static IEnumerable<ICustomAttributeProvider> GenericProviders(IEnumerable<GenericParameter> parameters)
        {
            foreach (var parameter in parameters)
            {
                yield return parameter;
                foreach (var constraint in parameter.Constraints) yield return constraint;
            }
        }
    }
}
