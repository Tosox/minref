using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MinRef.Trimming;

namespace MinRef.Commands;

/// <summary>
/// Compares two builds of one consumer - against the real assemblies and against the stubs. The
/// same references are not enough: a stub can be referenced identically and still change what the
/// consumer compiles to (an inlined constant or default value, a lost [CallerMemberName], another
/// overload). Those show only in method bodies and attribute blobs, so both are compared too.
/// </summary>
internal static class Verifier
{
    /// <summary>
    /// Merge tools (ILRepack) rename helper types with a fresh GUID each build, so two real builds
    /// already differ there. Only such GUIDs are blanked - nothing a stub could change.
    /// </summary>
    private static readonly Regex RandomGuid =
        new("<[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}>");

    private sealed class Snapshot
    {
        public SortedSet<string> Assemblies { get; } = new(StringComparer.Ordinal);
        public SortedSet<string> Types { get; } = new(StringComparer.Ordinal);
        public SortedSet<string> Members { get; } = new(StringComparer.Ordinal);
        public SortedSet<string> Attributes { get; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, string> Bodies { get; } = new(StringComparer.Ordinal);
        public SortedSet<string> Baml { get; } = new(StringComparer.Ordinal);
    }

    public static int Run(VerifyOptions options)
    {
        var expected = Read(options.Expected, options.Targets);
        var actual = Read(options.Actual, options.Targets);

        var scope = options.Targets.Count > 0
            ? "into " + string.Join(", ", options.Targets.Order(StringComparer.Ordinal))
            : "into every referenced assembly";

        Console.WriteLine($"expected  {options.Expected}");
        Console.WriteLine($"actual    {options.Actual}");
        Console.WriteLine($"comparing {scope}");
        Console.WriteLine();

        var failures = 0;
        failures += Compare("assembly references", expected.Assemblies, actual.Assemblies);
        failures += Compare("type references", expected.Types, actual.Types);
        failures += Compare("member references", expected.Members, actual.Members);
        failures += Compare("attributes", expected.Attributes, actual.Attributes);
        failures += CompareBodies(expected.Bodies, actual.Bodies);
        if (expected.Baml.Count + actual.Baml.Count > 0) failures += Compare("xaml (baml)", expected.Baml, actual.Baml);

        if (failures > 0)
        {
            Console.Error.WriteLine($"FAILED: {failures} set(s) differ");
            return ExitCode.Failed;
        }

        Console.WriteLine($"OK: {expected.Assemblies.Count} assembly, {expected.Types.Count} type " +
                          $"and {expected.Members.Count} member references are identical, " +
                          $"and so are {expected.Bodies.Count} method bodies");
        return ExitCode.Ok;
    }

    private static int Compare(string label, SortedSet<string> expected, SortedSet<string> actual)
    {
        var missing = expected.Except(actual).ToList();
        var extra = actual.Except(expected).ToList();

        var same = missing.Count == 0 && extra.Count == 0;
        PrintResult(label, expected.Count, same);
        if (same) return 0;

        foreach (var m in missing.Take(25)) Console.WriteLine($"      only in expected: {m}");
        if (missing.Count > 25) Console.WriteLine($"      ... and {missing.Count - 25} more");
        foreach (var e in extra.Take(25)) Console.WriteLine($"      only in actual:   {e}");
        if (extra.Count > 25) Console.WriteLine($"      ... and {extra.Count - 25} more");
        return 1;
    }

    private static int CompareBodies(SortedDictionary<string, string> expected, SortedDictionary<string, string> actual)
    {
        var differing = expected.Keys.Union(actual.Keys)
            .Where(k => !expected.TryGetValue(k, out var a) || !actual.TryGetValue(k, out var b) || a != b)
            .ToList();

        PrintResult("method bodies", expected.Count, differing.Count == 0);
        if (differing.Count == 0) return 0;

        foreach (var method in differing.Take(10))
        {
            Console.WriteLine($"      {method}");
            if (!expected.TryGetValue(method, out var e)) { Console.WriteLine("        only in actual"); continue; }
            if (!actual.TryGetValue(method, out var a)) { Console.WriteLine("        only in expected"); continue; }

            var left = e.Split('\n');
            var right = a.Split('\n');
            var line = Enumerable.Range(0, Math.Max(left.Length, right.Length))
                .First(i => i >= left.Length || i >= right.Length || left[i] != right[i]);
            Console.WriteLine($"        expected: {(line < left.Length ? left[line] : "(end)")}");
            Console.WriteLine($"        actual:   {(line < right.Length ? right[line] : "(end)")}");
        }
        if (differing.Count > 10) Console.WriteLine($"      ... and {differing.Count - 10} more");
        return 1;
    }

    private static void PrintResult(string label, int count, bool same) =>
        Console.WriteLine($"  {label,-20} {count,5}  {(same ? "match" : "MISMATCH")}");

    private static Snapshot Read(string path, HashSet<string> targets)
    {
        static string Normalized(string text) => RandomGuid.Replace(text, "<guid>");

        var result = new Snapshot();

        // No resolver: this reads metadata only and must work without any dependency on disk.
        using var module = ModuleDefinition.ReadModule(path);

        foreach (var reference in module.AssemblyReferences.Where(r => Wanted(r.Name, targets)))
        {
            // The public key token too: a stub without it would bind to an unsigned assembly of the same name.
            var token = reference.PublicKeyTokenHex();
            result.Assemblies.Add(Normalized($"{reference.Name} {reference.Version} {(token.Length > 0 ? token : "null")}"));
        }

        foreach (var type in module.GetTypeReferences())
        {
            var assembly = type.ScopeAssembly();
            if (Wanted(assembly, targets)) result.Types.Add(Normalized($"{assembly}:{type.FullName}"));
        }

        foreach (var member in module.GetMemberReferences().Where(m => m.DeclaringType != null))
        {
            var assembly = member.DeclaringType.ScopeAssembly();
            if (Wanted(assembly, targets)) result.Members.Add(Normalized($"{assembly}:{member.FullName}"));
        }

        // The consumer's own code is compared whole: none of it may change.
        var referenced = new HashSet<string>(module.AssemblyReferences.Select(r => r.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var (owner, attribute) in Attributes(module))
            if (!IsInertAccessCheck(attribute, referenced))
                result.Attributes.Add(Normalized($"{owner} [{attribute.Constructor.FullName}] {Convert.ToBase64String(attribute.GetBlob())}"));

        foreach (var method in module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody))
            result.Bodies[Normalized(method.FullName)] = Normalized(Body(method.Body));

        // WPF markup compiled against the stubs: a property resolved elsewhere shows only here.
        foreach (var (name, bytes) in Baml.Streams(module))
            result.Baml.Add($"{name} {Convert.ToBase64String(SHA256.HashData(bytes))}");

        return result;
    }

    /// <summary>
    /// A publicizer writes [IgnoresAccessChecksTo] for every publicized reference, used or not;
    /// against stubs only the used ones exist. Naming an assembly the module does not reference,
    /// the attribute does nothing at run time - only those are left out of the comparison.
    /// </summary>
    private static bool IsInertAccessCheck(CustomAttribute attribute, HashSet<string> referenced) =>
        attribute.AttributeType.Name == "IgnoresAccessChecksToAttribute" &&
        attribute.ConstructorArguments.Count == 1 && attribute.ConstructorArguments[0].Value is string target &&
        !referenced.Contains(target);

    private static bool Wanted(string? assembly, HashSet<string> targets) =>
        assembly != null && (targets.Count == 0 || targets.Contains(assembly));

    /// <summary>Locals and instructions, operands by name: tokens differ between builds, names must not.</summary>
    private static string Body(MethodBody body)
    {
        var sb = new StringBuilder();
        sb.Append("locals ").Append(string.Join(", ", body.Variables.Select(v => v.VariableType.FullName))).Append('\n');
        foreach (var handler in body.ExceptionHandlers)
            sb.Append($"handler {handler.HandlerType} {handler.TryStart?.Offset} {handler.HandlerStart?.Offset} {handler.CatchType?.FullName}\n");
        foreach (var instruction in body.Instructions)
            sb.Append($"IL_{instruction.Offset:x4}: {instruction.OpCode.Name} {Operand(instruction.Operand)}\n");
        return sb.ToString();
    }

    private static string Operand(object? operand) => operand switch
    {
        null => "",
        Instruction target => $"IL_{target.Offset:x4}",
        Instruction[] targets => string.Join(",", targets.Select(t => $"IL_{t.Offset:x4}")),
        string s => "\"" + s.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\"", "\\\"") + "\"",
        MemberReference member => member.FullName,
        VariableDefinition variable => "V_" + variable.Index,
        ParameterDefinition parameter => "A_" + parameter.Index,
        CallSite site => site.FullName,
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => operand.ToString() ?? "",
    };

    private static IEnumerable<(string Owner, CustomAttribute Attribute)> Attributes(ModuleDefinition module)
    {
        List<(string Owner, ICustomAttributeProvider Provider)> providers = [("assembly", module.Assembly), ("module", module)];
        foreach (var type in module.GetTypes())
        {
            providers.Add((type.FullName, type));
            providers.AddRange(type.GenericParameters.Select(g => ($"{type.FullName}<{g.Name}>", (ICustomAttributeProvider)g)));
            providers.AddRange(type.Fields.Select(f => (f.FullName, (ICustomAttributeProvider)f)));
            providers.AddRange(type.Properties.Select(p => (p.FullName, (ICustomAttributeProvider)p)));
            providers.AddRange(type.Events.Select(e => (e.FullName, (ICustomAttributeProvider)e)));
            foreach (var method in type.Methods)
            {
                providers.Add((method.FullName, method));
                providers.Add((method.FullName + " return", method.MethodReturnType));
                providers.AddRange(method.Parameters.Select(p => ($"{method.FullName} {p.Name}", (ICustomAttributeProvider)p)));
                providers.AddRange(method.GenericParameters.Select(g => ($"{method.FullName}<{g.Name}>", (ICustomAttributeProvider)g)));
            }
        }

        return providers.Where(p => p.Provider.HasCustomAttributes)
            .SelectMany(p => p.Provider.CustomAttributes.Select(a => (p.Owner, a)));
    }
}
