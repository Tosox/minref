using Mono.Cecil;
using Mono.Cecil.Cil;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace MinRef
{
    /// <summary>
    /// Compares two builds of one consumer - against the real assemblies and against the stubs. They
    /// should record the same references, and that alone is not enough: a stub can be referenced
    /// identically and still change what the consumer compiles to. An inlined constant or default
    /// value, a lost [CallerMemberName], an overload that now binds differently - each shows only in the
    /// method bodies or the attribute blobs. So those are compared too, instruction for instruction.
    /// </summary>
    internal static class Verifier
    {
        public static int Run(VerifyOptions options)
        {
            var expected = Normalized(Read(options.Expected, options.Targets));
            var actual = Normalized(Read(options.Actual, options.Targets));

            var scope = options.Targets.Count > 0
                ? "into " + string.Join(", ", options.Targets.OrderBy(t => t, StringComparer.Ordinal))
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
                return 1;
            }

            Console.WriteLine($"OK: {expected.Assemblies.Count} assembly, {expected.Types.Count} type " +
                              $"and {expected.Members.Count} member references are identical, " +
                              $"and so are {expected.Bodies.Count} method bodies");
            return 0;
        }

        private static int Compare(string label, SortedSet<string> expected, SortedSet<string> actual)
        {
            var missing = expected.Except(actual).ToList();
            var extra = actual.Except(expected).ToList();

            if (missing.Count == 0 && extra.Count == 0)
            {
                Console.WriteLine($"  {label,-20} {expected.Count,5}  match");
                return 0;
            }

            Console.WriteLine($"  {label,-20} {expected.Count,5}  MISMATCH");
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

            const string label = "method bodies";
            if (differing.Count == 0)
            {
                Console.WriteLine($"  {label,-20} {expected.Count,5}  match");
                return 0;
            }

            Console.WriteLine($"  {label,-20} {expected.Count,5}  MISMATCH");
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

        private sealed class Snapshot
        {
            public SortedSet<string> Assemblies = new SortedSet<string>(StringComparer.Ordinal);
            public SortedSet<string> Types = new SortedSet<string>(StringComparer.Ordinal);
            public SortedSet<string> Members = new SortedSet<string>(StringComparer.Ordinal);
            public SortedSet<string> Attributes = new SortedSet<string>(StringComparer.Ordinal);
            public SortedDictionary<string, string> Bodies = new SortedDictionary<string, string>(StringComparer.Ordinal);
            public SortedSet<string> Baml = new SortedSet<string>(StringComparer.Ordinal);
        }

        /// <summary>
        /// A merge tool renames the helper types it would otherwise duplicate with a fresh GUID each build -
        /// ILRepack's `&lt;c4480d1e-...&gt;&lt;PrivateImplementationDetails&gt;` - so two real builds already differ
        /// there (XUnity's Plugin.Core). Only such random GUIDs are blanked; nothing a stub could change.
        /// </summary>
        private static Snapshot Normalized(Snapshot snapshot)
        {
            string N(string text) => RandomGuid.Replace(text, "<guid>");

            var result = new Snapshot();
            foreach (var s in snapshot.Assemblies) result.Assemblies.Add(N(s));
            foreach (var s in snapshot.Types) result.Types.Add(N(s));
            foreach (var s in snapshot.Members) result.Members.Add(N(s));
            foreach (var s in snapshot.Attributes) result.Attributes.Add(N(s));
            foreach (var s in snapshot.Baml) result.Baml.Add(s);
            foreach (var body in snapshot.Bodies) result.Bodies[N(body.Key)] = N(body.Value);
            return result;
        }

        private static readonly System.Text.RegularExpressions.Regex RandomGuid =
            new System.Text.RegularExpressions.Regex("<[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}>");

        private static Snapshot Read(string path, HashSet<string> targets)
        {
            var result = new Snapshot();

            // No resolver: this reads metadata only and must work without any dependency on disk.
            using (var module = ModuleDefinition.ReadModule(path))
            {
                foreach (var reference in module.AssemblyReferences)
                {
                    if (!Wanted(reference.Name, targets)) continue;
                    // The public key token too: a stub without it would bind to an unsigned assembly of the same name.
                    var token = reference.PublicKeyToken?.Length > 0 ? BitConverter.ToString(reference.PublicKeyToken).Replace("-", "").ToLowerInvariant() : "null";
                    result.Assemblies.Add($"{reference.Name} {reference.Version} {token}");
                }

                foreach (var type in module.GetTypeReferences())
                {
                    var assembly = type.ScopeAssembly();
                    if (!Wanted(assembly, targets)) continue;
                    result.Types.Add($"{assembly}:{type.FullName}");
                }

                foreach (var member in module.GetMemberReferences())
                {
                    if (member.DeclaringType == null) continue;
                    var assembly = member.DeclaringType.ScopeAssembly();
                    if (!Wanted(assembly, targets)) continue;
                    result.Members.Add($"{assembly}:{member.FullName}");
                }

                // The consumer's own code is compared whole: none of it may change.
                var referenced = new HashSet<string>(module.AssemblyReferences.Select(r => r.Name), StringComparer.OrdinalIgnoreCase);
                foreach (var (owner, attribute) in Attributes(module))
                {
                    if (IsInertAccessCheck(attribute, referenced)) continue;
                    result.Attributes.Add($"{owner} [{attribute.Constructor.FullName}] {Convert.ToBase64String(attribute.GetBlob())}");
                }

                foreach (var method in module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody))
                    result.Bodies[method.FullName] = Body(method.Body);

                // WPF markup compiled against the stubs: a property resolved elsewhere shows only here.
                foreach (var (name, bytes) in MinRef.Baml.Streams(module))
                    result.Baml.Add($"{name} {Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(bytes))}");
            }

            return result;
        }

        /// <summary>
        /// A publicizer writes [IgnoresAccessChecksTo] for every publicized reference, used or not; against
        /// stubs only the used ones exist to publicize. For an assembly the module does not reference, the
        /// attribute does nothing at run time - so only those are left out of the comparison.
        /// </summary>
        private static bool IsInertAccessCheck(CustomAttribute attribute, HashSet<string> referenced) =>
            attribute.AttributeType.Name == "IgnoresAccessChecksToAttribute" &&
            attribute.ConstructorArguments.Count == 1 && attribute.ConstructorArguments[0].Value is string target &&
            !referenced.Contains(target);

        private static bool Wanted(string assembly, HashSet<string> targets) =>
            assembly != null && (targets.Count == 0 || targets.Contains(assembly));

        // ----- bodies and attributes -----

        /// <summary>Locals and instructions, operands by name - tokens differ between builds, names must not.</summary>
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

        private static string Operand(object operand)
        {
            switch (operand)
            {
                case null: return "";
                case Instruction target: return $"IL_{target.Offset:x4}";
                case Instruction[] targets: return string.Join(",", targets.Select(t => $"IL_{t.Offset:x4}"));
                case string s: return "\"" + s.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\"", "\\\"") + "\"";
                case MemberReference member: return member.FullName;
                case VariableDefinition variable: return "V_" + variable.Index;
                case ParameterDefinition parameter: return "A_" + parameter.Index;
                case CallSite site: return site.FullName;
                case IFormattable number: return number.ToString(null, CultureInfo.InvariantCulture);
                default: return operand.ToString();
            }
        }

        private static IEnumerable<(string Owner, CustomAttribute Attribute)> Attributes(ModuleDefinition module)
        {
            var providers = new List<(string, ICustomAttributeProvider)> { ("assembly", module.Assembly), ("module", module) };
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

            return providers.Where(p => p.Item2.HasCustomAttributes)
                .SelectMany(p => p.Item2.CustomAttributes.Select(a => (p.Item1, a)));
        }
    }
}
