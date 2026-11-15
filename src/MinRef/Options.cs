using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MinRef
{
    internal sealed class GenerateOptions
    {
        /// <summary>Directories holding the real assemblies: where signatures are read from, and what may be stubbed.</summary>
        public List<string> ReferencesDirectories = new List<string>();

        /// <summary>
        /// Directories only to resolve from, never to stub: what the consumers get from packages and the
        /// framework. Reading an attribute's enum argument, for one, needs that enum's assembly.
        /// </summary>
        public List<string> SearchDirectories = new List<string>();

        /// <summary>
        /// The assemblies the stub projects will compile against besides the stubs (framework, packages).
        /// Given these, members MinRef adds on speculation are kept only if they would compile.
        /// </summary>
        public List<string> CompileReferences = new List<string>();
        public string OutputDirectory;
        public List<string> Consumers = new List<string>();

        /// <summary>Assemblies to generate stubs for. Empty means every assembly in the references directory.</summary>
        public HashSet<string> Targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Extra members to keep that no scan can see, for example ones reached by a computed name.</summary>
        public string KeepFile;

        /// <summary>
        /// Base types outside the stubbed set that are kept anyway, because they change what a type may do.
        /// The Unity two were each found by a consumer breaking: MonoBehaviour carries UnityEngine.Object's
        /// == overload, and StateMachineBehaviour is the constraint on Animator.GetBehaviours&lt;T&gt;.
        /// A kept base that never appears costs nothing.
        /// </summary>
        public static readonly string[] DefaultKeptBases =
        {
            "System.Attribute",
            "System.Exception",
            "System.EventArgs",
            "UnityEngine.MonoBehaviour",
            "UnityEngine.StateMachineBehaviour"
        };

        public HashSet<string> KeptBases = new HashSet<string>(DefaultKeptBases, StringComparer.Ordinal);

        public string TargetFramework = "netstandard2.1";

        /// <summary>Extra package sources for the generated projects - the consumers' own project-level ones.</summary>
        public List<string> RestoreSources = new List<string>();

        /// <summary>Package references every generated project gets, as id -> version.</summary>
        public List<KeyValuePair<string, string>> Packages = new List<KeyValuePair<string, string>>();

        public bool WriteProjects = true;

        /// <summary>
        /// Recover members named only through nameof by pairing typeof and string literals in the same
        /// method body. On by default: it can over-include, never under-include, and the members it finds
        /// are usually the ones a patching consumer cares most about.
        /// </summary>
        public bool ScanNameof = true;

        public static GenerateOptions Parse(IReadOnlyList<string> args, out string error)
        {
            var o = new GenerateOptions();
            error = null;

            try
            {
                for (var i = 0; i < args.Count; i++)
                {
                    var a = args[i];
                    string Next()
                    {
                        if (i + 1 >= args.Count) throw new ArgumentException($"{a} needs a value");
                        return args[++i];
                    }

                    switch (a)
                    {
                        case "--refs": o.ReferencesDirectories.Add(Next()); break;
                        case "--search": o.SearchDirectories.Add(Next()); break;
                        case "--compile-reference": o.CompileReferences.Add(Next()); break;
                        case "--restore-source": o.RestoreSources.Add(Next()); break;
                        case "--out": o.OutputDirectory = Next(); break;
                        case "--target": o.Targets.Add(Next()); break;
                        case "--keep": o.KeepFile = Next(); break;
                        case "--keep-base": o.KeptBases.Add(Next()); break;
                        case "--tfm": o.TargetFramework = Next(); break;
                        case "--package": o.Packages.Add(ParsePackage(Next())); break;
                        case "--no-project": o.WriteProjects = false; break;
                        case "--no-nameof-scan": o.ScanNameof = false; break;
                        default:
                            if (a.StartsWith("-")) throw new ArgumentException($"unknown option '{a}'");
                            o.Consumers.Add(a);
                            break;
                    }
                }
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return null;
            }

            if (o.ReferencesDirectories.Count == 0) error = "--refs is required";
            else if (o.ReferencesDirectories.FirstOrDefault(d => !Directory.Exists(d)) is string absent) error = $"--refs directory not found: {absent}";
            else if (string.IsNullOrEmpty(o.OutputDirectory)) error = "--out is required";
            else if (o.Consumers.Count == 0) error = "at least one consumer assembly is required";
            else if (o.Consumers.FirstOrDefault(c => !File.Exists(c)) is string missing) error = $"assembly not found: {missing}";
            else if (o.KeepFile != null && !File.Exists(o.KeepFile)) error = $"--keep file not found: {o.KeepFile}";

            return error == null ? o : null;
        }

        /// <summary>
        /// These options as arguments again, with paths relative to <paramref name="baseDirectory"/> and
        /// forward slashes, so `regenerate` can replay them from there on any machine.
        /// </summary>
        public List<string> ToArgs(string baseDirectory)
        {
            string Relative(string path) =>
                Path.GetRelativePath(Path.GetFullPath(baseDirectory), Path.GetFullPath(path)).Replace('\\', '/');

            var args = new List<string> { "--out", ".", "--tfm", TargetFramework };
            foreach (var directory in ReferencesDirectories) args.AddRange(new[] { "--refs", Relative(directory) });
            foreach (var directory in SearchDirectories) args.AddRange(new[] { "--search", Relative(directory) });
            foreach (var file in CompileReferences) args.AddRange(new[] { "--compile-reference", Relative(file) });
            foreach (var target in Targets) args.AddRange(new[] { "--target", target });
            if (KeepFile != null) args.AddRange(new[] { "--keep", Relative(KeepFile) });
            foreach (var kept in KeptBases.Except(DefaultKeptBases)) args.AddRange(new[] { "--keep-base", kept });
            foreach (var package in Packages) args.AddRange(new[] { "--package", package.Key + ":" + package.Value });
            foreach (var source in RestoreSources) args.AddRange(new[] { "--restore-source", source });
            if (!ScanNameof) args.Add("--no-nameof-scan");
            args.AddRange(Consumers.Select(Relative));
            return args;
        }

        /// <summary>Splits on the last colon, so an id can never swallow the version.</summary>
        private static KeyValuePair<string, string> ParsePackage(string spec)
        {
            var at = spec.LastIndexOf(':');
            if (at <= 0) throw new ArgumentException($"--package expects Id:Version, got '{spec}'");
            return new KeyValuePair<string, string>(spec.Substring(0, at), spec.Substring(at + 1));
        }
    }

    internal sealed class VerifyOptions
    {
        public string Expected;
        public string Actual;

        /// <summary>Assemblies to compare references into. Empty means all of them.</summary>
        public HashSet<string> Targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static VerifyOptions Parse(IReadOnlyList<string> args, out string error)
        {
            var o = new VerifyOptions();
            var positional = new List<string>();
            error = null;

            for (var i = 0; i < args.Count; i++)
            {
                if (args[i] == "--target")
                {
                    if (i + 1 >= args.Count) { error = "--target needs a value"; return null; }
                    o.Targets.Add(args[++i]);
                }
                else if (args[i].StartsWith("-"))
                {
                    error = $"unknown option '{args[i]}'";
                    return null;
                }
                else positional.Add(args[i]);
            }

            if (positional.Count != 2) { error = "verify takes exactly two assemblies"; return null; }
            o.Expected = positional[0];
            o.Actual = positional[1];

            if (!File.Exists(o.Expected)) error = $"assembly not found: {o.Expected}";
            else if (!File.Exists(o.Actual)) error = $"assembly not found: {o.Actual}";

            return error == null ? o : null;
        }
    }
}
