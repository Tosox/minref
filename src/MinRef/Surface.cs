using Mono.Cecil;
using System;
using System.Collections.Generic;

namespace MinRef
{
    /// <summary>
    /// The API surface a set of consumer assemblies needs from a set of target assemblies:
    /// the types and members they reference, closed over everything those signatures drag in.
    /// </summary>
    internal sealed class Surface
    {
        public HashSet<TypeDefinition> Types = new HashSet<TypeDefinition>();
        public HashSet<IMemberDefinition> Members = new HashSet<IMemberDefinition>();

        /// <summary>The members a consumer references itself, as opposed to ones the closure added.</summary>
        public HashSet<IMemberDefinition> Referenced = new HashSet<IMemberDefinition>();

        /// <summary>Accessor method -> the property it belongs to, so properties are emitted as properties.</summary>
        public Dictionary<MethodDefinition, PropertyDefinition> PropertyOf = new Dictionary<MethodDefinition, PropertyDefinition>();

        /// <summary>Accessor method -> the event it belongs to, so += and -= still bind against the stub.</summary>
        public Dictionary<MethodDefinition, EventDefinition> EventOf = new Dictionary<MethodDefinition, EventDefinition>();

        /// <summary>Which stub assembly's signatures mention which other stub assembly.</summary>
        public Dictionary<string, SortedSet<string>> AssemblyDependencies = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
    }
}
