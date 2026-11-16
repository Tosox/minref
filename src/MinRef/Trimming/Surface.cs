using Mono.Cecil;

namespace MinRef.Trimming;

/// <summary>
/// What the consumers need from the target assemblies: the types and members to keep. Properties
/// and events are not listed - they stay whenever one of their accessors does.
/// </summary>
internal sealed class Surface(HashSet<string> targets)
{
    public HashSet<TypeDefinition> Types { get; } = [];

    public HashSet<IMemberDefinition> Members { get; } = [];

    /// <summary>The names of the assemblies being trimmed.</summary>
    public HashSet<string> Targets => targets;
}
