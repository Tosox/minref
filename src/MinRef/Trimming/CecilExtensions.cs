using Mono.Cecil;

namespace MinRef.Trimming;

internal static class CecilExtensions
{
    /// <summary>
    /// The assembly a reference points into, read from metadata alone - no resolver, so it works
    /// with nothing else on disk. Null for scopes that name no assembly.
    /// </summary>
    public static string? ScopeAssembly(this TypeReference type)
    {
        while (type.IsNested) type = type.DeclaringType;

        return type.Scope switch
        {
            AssemblyNameReference reference => reference.Name,
            ModuleDefinition module => module.Assembly.Name.Name,
            _ => null,
        };
    }

    /// <summary>
    /// Every named type a signature type is built from: arrays, by-refs and pointers peeled off,
    /// generic instances split into their arguments, function pointers into their parameters, and
    /// the modifier types of modreq/modopt (an `init` setter's modreq names IsExternalInit).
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

                // A TypeSpecification with no element type: it has to end the walk here.
                case FunctionPointerType function:
                    foreach (var named in function.ReturnType.NamedTypes()) yield return named;
                    foreach (var named in function.Parameters.SelectMany(p => p.ParameterType.NamedTypes())) yield return named;
                    yield break;
            }

            type = specification.ElementType;
        }

        if (type != null && type is not GenericParameter) yield return type;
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

    /// <summary>The module's global type, which metadata requires and no source declares.</summary>
    public static bool IsModuleType(this TypeDefinition type) => type.Name == "<Module>";

    /// <summary>In the namespace or one below it - either makes the namespace exist for a compiler.</summary>
    public static bool IsInNamespace(this TypeDefinition type, string name) =>
        type.Namespace == name || type.Namespace.StartsWith(name + ".", StringComparison.Ordinal);

    /// <summary>
    /// The cheapest top-level type to keep so that a namespace exists: a public one when there is
    /// one, with the fewest members. Null when the namespace holds no type.
    /// </summary>
    public static TypeDefinition? SmallestIn(this IEnumerable<TypeDefinition> types, string @namespace) =>
        types.Where(t => !t.IsNested && !t.IsModuleType() && t.IsInNamespace(@namespace))
            .OrderBy(t => t.IsPublic ? 0 : 1)
            .ThenBy(t => t.Methods.Count + t.Fields.Count + t.Properties.Count + t.Events.Count + t.NestedTypes.Count)
            .FirstOrDefault();

    /// <summary>Lower-case hex; empty for an unsigned assembly.</summary>
    public static string PublicKeyTokenHex(this AssemblyNameReference assembly) =>
        Convert.ToHexString(assembly.PublicKeyToken ?? []).ToLowerInvariant();
}
