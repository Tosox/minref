using Mono.Cecil;
using System.Collections.Generic;

namespace MinRef
{
    /// <summary>
    /// What the consumers need from the target assemblies: the types and members to keep. Everything
    /// else is trimmed away. Properties and events are not listed - they stay whenever one of their
    /// accessors does.
    /// </summary>
    internal sealed class Surface
    {
        public readonly HashSet<TypeDefinition> Types = new HashSet<TypeDefinition>();

        public readonly HashSet<IMemberDefinition> Members = new HashSet<IMemberDefinition>();

        /// <summary>The names of the assemblies being trimmed: anything outside them is never touched.</summary>
        public HashSet<string> Targets = new HashSet<string>();

        public bool Contains(IMemberDefinition member) =>
            member is TypeDefinition type ? Types.Contains(type) : Members.Contains(member);
    }
}
