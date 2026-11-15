using Mono.Cecil;
using System;
using System.Collections.Generic;
using System.Linq;

namespace MinRef
{
    /// <summary>
    /// Compares what two assemblies reference. Built against stubs and built against the real
    /// assemblies, a consumer should record byte for byte the same references - that equality is the
    /// whole claim the stubs make, and it is worth asserting on every build rather than assuming.
    /// </summary>
    internal static class Verifier
    {
        public static int Run(VerifyOptions options)
        {
            var expected = Read(options.Expected, options.Targets);
            var actual = Read(options.Actual, options.Targets);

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

            if (failures > 0)
            {
                Console.Error.WriteLine($"FAILED: {failures} reference set(s) differ");
                return 1;
            }

            Console.WriteLine($"OK: {expected.Assemblies.Count} assembly, {expected.Types.Count} type " +
                              $"and {expected.Members.Count} member references are identical");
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

        private sealed class References
        {
            public SortedSet<string> Assemblies = new SortedSet<string>(StringComparer.Ordinal);
            public SortedSet<string> Types = new SortedSet<string>(StringComparer.Ordinal);
            public SortedSet<string> Members = new SortedSet<string>(StringComparer.Ordinal);
        }

        private static References Read(string path, HashSet<string> targets)
        {
            var result = new References();

            // No resolver: this reads metadata only and must work without any dependency on disk.
            using (var module = ModuleDefinition.ReadModule(path))
            {
                foreach (var reference in module.AssemblyReferences)
                {
                    if (!Wanted(reference.Name, targets)) continue;
                    result.Assemblies.Add($"{reference.Name} {reference.Version}");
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
            }

            return result;
        }

        private static bool Wanted(string assembly, HashSet<string> targets) =>
            assembly != null && (targets.Count == 0 || targets.Contains(assembly));
    }
}
