using System.Text.RegularExpressions;
using Mono.Cecil;

namespace MinRef.Trimming;

/// <summary>
/// Turns a failed stub build into the --keep lines that fix it. Some uses leave nothing in the
/// compiled consumer for any scan to find - an enum used only as a number, `(int)Flags.Middle`,
/// compiles to the number alone - so the stub lacks the name and the compiler says so. The compiler
/// names what is missing; this finds it in the real assemblies.
/// </summary>
internal static class KeepSuggestions
{
    // Error codes are the same in every SDK language; the messages are not, so names are taken
    // from between any of the quotes the translations use.
    private const string Quoted = "[‘'\"„“«]([^‘’'\"„“”«»]+)[’'\"“”»]";

    /// <summary>An unqualified name that does not exist: CS0103, CS0246, BC30451 and BC30002.</summary>
    private static readonly Regex MissingName = new(@"error (CS0103|CS0246|BC30451|BC30002):[^\r\n]*?" + Quoted);

    /// <summary>CS0234: 'Name' does not exist in the namespace 'Namespace' - a type, or a namespace in it.</summary>
    private static readonly Regex MissingInNamespace = new(@"error CS0234:[^\r\n]*?" + Quoted + "[^\r\n]*?" + Quoted);

    /// <summary>A member a type lacks: CS0117, CS1061 ('Type' ... 'Member'), BC30456 ('Member' ... 'Type').</summary>
    private static readonly Regex MissingMember = new(@"error (CS0117|CS1061|BC30456):[^\r\n]*?" + Quoted + "[^\r\n]*?" + Quoted);

    /// <summary>Keep lines for what the build output says is missing, found in <paramref name="assemblies"/>.</summary>
    public static List<string> From(string buildOutput, IEnumerable<string> assemblies)
    {
        List<TypeDefinition> types = [];
        foreach (var file in assemblies.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try { types.AddRange(ReferenceResolver.Read(file).MainModule.GetTypes()); }
            catch (BadImageFormatException) { }
        }

        var lines = new SortedSet<string>(StringComparer.Ordinal);
        var missingNames = MissingName.Matches(buildOutput);

        foreach (Match match in missingNames)
            foreach (var type in types.Where(t => SimpleName(t.Name) == match.Groups[2].Value))
                lines.Add(type.FullName);

        // CS0234 names it qualified: N.X is a type or a namespace, never any X elsewhere.
        var qualified = MissingInNamespace.Matches(buildOutput).Select(m => m.Groups[2].Value + "." + m.Groups[1].Value).ToList();
        foreach (var type in types.Where(t => qualified.Contains(t.FullName))) lines.Add(type.FullName);

        // A namespace only a using directive names exists once any type in or below it does.
        // CS0246 reports a top-level one.
        var namespaces = qualified.Where(q => !types.Any(t => t.FullName == q))
            .Concat(missingNames.Where(m => m.Groups[1].Value == "CS0246").Select(m => m.Groups[2].Value));
        foreach (var name in namespaces.Distinct())
            if (types.SmallestIn(name) is { } smallest) lines.Add(smallest.FullName);

        foreach (Match match in MissingMember.Matches(buildOutput))
        {
            var vb = match.Groups[1].Value.StartsWith("BC");
            var typeName = SimpleName(match.Groups[vb ? 3 : 2].Value);
            var member = match.Groups[vb ? 2 : 3].Value;

            foreach (var type in types.Where(t => SimpleName(t.Name) == typeName))
            {
                // A nested type is kept as a type of its own - the keep file's nested separator is '/'.
                if (type.NestedTypes.Any(n => n.Name == member)) lines.Add($"{type.FullName}/{member}");
                else if (HasMember(type, member)) lines.Add($"{type.FullName}::{member}");
            }
        }

        return [.. lines];
    }

    /// <summary>`Ns.Outer.Pipe`, `List&lt;int&gt;`, `Box`1` - the bare name the compiler and Cecil agree on.</summary>
    private static string SimpleName(string name)
    {
        name = name.Split('<', '`', '(')[0];
        return name[(name.LastIndexOfAny(['.', '/']) + 1)..];
    }

    private static bool HasMember(TypeDefinition type, string name) =>
        type.Methods.Any(m => m.Name == name) || type.Properties.Any(p => p.Name == name) ||
        type.Fields.Any(f => f.Name == name) || type.Events.Any(e => e.Name == name);
}
