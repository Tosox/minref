using Mono.Cecil;
using Mono.Cecil.Cil;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MinRef
{
    internal sealed class SurfaceCollector
    {
        private readonly GenerateOptions _options;
        private readonly HashSet<string> _targets;
        private readonly Surface _surface = new Surface();

        private readonly Queue<TypeDefinition> _typeQueue = new Queue<TypeDefinition>();
        private readonly Queue<IMemberDefinition> _memberQueue = new Queue<IMemberDefinition>();

        /// <summary>
        /// Target types a consumer inherits from or implements. An override or an interface
        /// implementation emits no member reference, so these have to be expanded whole. Miss one and
        /// the stub silently compiles code that overrides and implements nothing at all.
        /// </summary>
        private readonly HashSet<TypeDefinition> _inherited = new HashSet<TypeDefinition>();

        private readonly IReadOnlyDictionary<string, AssemblyDefinition> _assemblies;

        public SurfaceCollector(GenerateOptions options, HashSet<string> targets,
                                IReadOnlyDictionary<string, AssemblyDefinition> assemblies)
        {
            _options = options;
            _targets = targets;
            _assemblies = assemblies;
        }

        public Surface Collect(ReaderParameters readParams)
        {
            foreach (var path in _options.Consumers)
            {
                using (var module = ModuleDefinition.ReadModule(path, readParams))
                {
                    CollectInheritance(module);
                    CollectReferences(module);
                    if (_options.ScanNameof) CollectNameofTargets(module);
                }
            }

            if (_options.KeepFile != null) ApplyKeepFile();

            Close();
            IndexAccessors();
            BuildDependencyGraph();
            return _surface;
        }

        // ----- seeds -----

        private void CollectInheritance(ModuleDefinition module)
        {
            foreach (var td in module.GetTypes())
            {
                if (Resolve(td.BaseType) is TypeDefinition b) _inherited.Add(b);
                foreach (var i in td.Interfaces)
                    if (Resolve(i.InterfaceType) is TypeDefinition id) _inherited.Add(id);
            }
        }

        private void CollectReferences(ModuleDefinition module)
        {
            foreach (var tr in module.GetTypeReferences()) AddType(tr);

            foreach (var mr in module.GetMemberReferences())
            {
                if (Resolve(mr.DeclaringType) == null) continue;
                try { AddMember(mr.Resolve() as IMemberDefinition); }
                catch (AssemblyResolutionException) { }
            }
        }

        /// <summary>
        /// nameof leaves nothing behind but a string, so members named only that way are invisible to a
        /// reference scan - and for a patching consumer those are exactly the members it exists to touch.
        /// Recover them from the typeof/nameof pair such a call compiles down to. Pairing every target
        /// type in a method body with every string literal in it over-includes rather than under-includes,
        /// which is the right way round: a surplus member costs three lines, a missing one costs a bug.
        /// </summary>
        private void CollectNameofTargets(ModuleDefinition module)
        {
            foreach (var method in module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody))
            {
                var types = new List<TypeDefinition>();
                var names = new List<string>();
                foreach (var instruction in method.Body.Instructions)
                {
                    if (instruction.OpCode.Code == Code.Ldtoken &&
                        instruction.Operand is TypeReference tr &&
                        Resolve(tr) is TypeDefinition td) types.Add(td);
                    else if (instruction.OpCode.Code == Code.Ldstr &&
                             instruction.Operand is string s) names.Add(s);
                }

                foreach (var td in types)
                    foreach (var name in names)
                        AddNamedMembers(td, name);
            }
        }

        private void AddNamedMembers(TypeDefinition type, string name)
        {
            foreach (var m in type.Methods.Where(x => x.Name == name)) AddMember(m);
            foreach (var f in type.Fields.Where(x => x.Name == name)) AddMember(f);
            foreach (var p in type.Properties.Where(x => x.Name == name))
            {
                AddMember(p.GetMethod);
                AddMember(p.SetMethod);
            }
        }

        /// <summary>
        /// Lines of "Namespace.Type" or "Namespace.Type::Member". Nested types take either separator.
        /// This is the escape hatch for members reached by a name no scan can predict.
        /// </summary>
        private void ApplyKeepFile()
        {
            var assemblies = _targets.Select(t => _assemblies[t]).ToList();

            foreach (var raw in File.ReadAllLines(_options.KeepFile))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;

                var split = line.Split(new[] { "::" }, 2, StringSplitOptions.None);
                var typeName = split[0].Trim().Replace('+', '/');
                var memberName = split.Length > 1 ? split[1].Trim() : null;

                var type = assemblies
                    .Select(a => a.MainModule.GetType(typeName))
                    .FirstOrDefault(t => t != null);

                if (type == null)
                {
                    Console.Error.WriteLine($"warning: keep entry not found: {line}");
                    continue;
                }

                if (memberName == null) AddType(type);
                else AddNamedMembers(type, memberName);
            }
        }

        // ----- closure -----

        /// <summary>Worklist to a fixed point: every type and member added may drag in more of either.</summary>
        private void Close()
        {
            while (_typeQueue.Count > 0 || _memberQueue.Count > 0)
            {
                while (_typeQueue.Count > 0) ExpandType(_typeQueue.Dequeue());
                while (_memberQueue.Count > 0) ExpandMember(_memberQueue.Dequeue());
            }
        }

        private void ExpandType(TypeDefinition td)
        {
            if (td.IsNested) AddType(td.DeclaringType);
            AddType(td.BaseType);   // kept only if it is a target too
            foreach (var i in td.Interfaces) AddType(i.InterfaceType);
            AddConstraints(td.GenericParameters);

            // Enum values are inlined into the caller, so a renumbered stub compiles fine
            // and then behaves differently. Carry the real values.
            if (td.IsEnum)
                foreach (var f in td.Fields) AddMember(f);

            // A const is inlined the same way and leaves no reference behind, so a used one is invisible
            // to every scan. Carry them all; each costs one line.
            foreach (var f in td.Fields)
                if (f.HasConstant && (f.IsPublic || f.IsFamily || f.IsFamilyOrAssembly)) AddMember(f);

            if (_inherited.Contains(td))
                foreach (var m in td.Methods)
                    if (m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly) AddMember(m);

            var inheritedAbstracts = BaseChain(td).SelectMany(b => b.Methods)
                .Where(m => m.IsAbstract && _surface.Members.Contains(m)).ToList();
            foreach (var m in inheritedAbstracts) AddImplementation(td, m);
        }

        private void ExpandMember(IMemberDefinition member)
        {
            switch (member)
            {
                case MethodDefinition md:
                    AddType(md.ReturnType);
                    foreach (var p in md.Parameters) AddType(p.ParameterType);
                    AddConstraints(md.GenericParameters);
                    AddMember(Overridden(md));
                    if (md.IsAbstract && !md.DeclaringType.IsInterface)
                        foreach (var td in _surface.Types.ToList()) AddImplementation(td, md);
                    break;
                case FieldDefinition fd:
                    AddType(fd.FieldType);
                    break;
            }
        }

        private void AddConstraints(IEnumerable<GenericParameter> parameters)
        {
            foreach (var gp in parameters)
                foreach (var c in gp.Constraints) AddType(c.ConstraintType);
        }

        // An override in a stub needs the declaration it overrides (else CS0115), and a concrete stub
        // class needs an override of every abstract member its stub bases declare (else CS0534). Both
        // directions are checked as members and types arrive, so the worklist order does not matter.

        /// <summary>The virtual declaration an override overrides, if it is in a target base type.</summary>
        private MethodDefinition Overridden(MethodDefinition m) =>
            !m.IsVirtual || m.IsNewSlot
                ? null
                : BaseChain(m.DeclaringType).SelectMany(b => b.Methods).FirstOrDefault(b => b.IsVirtual && SameShape(m, b));

        /// <summary>Adds the most derived override of an abstract method that a concrete type inherits.</summary>
        private void AddImplementation(TypeDefinition type, MethodDefinition abstractMethod)
        {
            if (type.IsAbstract || type.IsInterface || !BaseChain(type).Contains(abstractMethod.DeclaringType)) return;

            var implementation = new[] { type }.Concat(BaseChain(type))
                .TakeWhile(t => t != abstractMethod.DeclaringType)
                .SelectMany(t => t.Methods)
                .FirstOrDefault(m => m.IsVirtual && !m.IsNewSlot && SameShape(m, abstractMethod));
            AddMember(implementation);
        }

        /// <summary>Base types up to the first one outside the target assemblies.</summary>
        private IEnumerable<TypeDefinition> BaseChain(TypeDefinition t)
        {
            for (var b = Resolve(t.BaseType); b != null; b = Resolve(b.BaseType)) yield return b;
        }

        /// <summary>
        /// Name, arity and parameter types - except where the base's parameter is generic, since a
        /// generic base's type arguments are not substituted. Close enough to tell overloads apart.
        /// </summary>
        private static bool SameShape(MethodDefinition a, MethodDefinition b) =>
            a.Name == b.Name &&
            a.GenericParameters.Count == b.GenericParameters.Count &&
            a.Parameters.Count == b.Parameters.Count &&
            a.Parameters.Zip(b.Parameters, (x, y) =>
                y.ParameterType.ContainsGenericParameter || x.ParameterType.FullName == y.ParameterType.FullName).All(same => same);

        private void IndexAccessors()
        {
            foreach (var td in _surface.Types)
            {
                foreach (var p in td.Properties)
                {
                    if (p.GetMethod != null) _surface.PropertyOf[p.GetMethod] = p;
                    if (p.SetMethod != null) _surface.PropertyOf[p.SetMethod] = p;
                }

                foreach (var e in td.Events)
                {
                    if (e.AddMethod != null) _surface.EventOf[e.AddMethod] = e;
                    if (e.RemoveMethod != null) _surface.EventOf[e.RemoveMethod] = e;
                }
            }
        }

        private void BuildDependencyGraph()
        {
            foreach (var t in _surface.Types)
            {
                if (t.BaseType != null) Depend(t, t.BaseType);
                foreach (var i in t.Interfaces) Depend(t, i.InterfaceType);
            }

            foreach (var m in _surface.Members)
            {
                if (m is MethodDefinition md)
                {
                    Depend(md.DeclaringType, md.ReturnType);
                    foreach (var p in md.Parameters) Depend(md.DeclaringType, p.ParameterType);
                }
                else if (m is FieldDefinition fd) Depend(fd.DeclaringType, fd.FieldType);
            }
        }

        private void Depend(TypeDefinition from, TypeReference to)
        {
            var a = from.AssemblyName();
            foreach (var td in to.NamedTypes().Select(Resolve).Where(td => td != null))
            {
                var b = td.AssemblyName();
                if (a == b) continue;

                if (!_surface.AssemblyDependencies.TryGetValue(a, out var set))
                    _surface.AssemblyDependencies[a] = set = new SortedSet<string>(StringComparer.Ordinal);
                set.Add(b);
            }
        }

        // ----- helpers -----

        /// <summary>Adds every target type a signature type names. Null and non-target types are ignored.</summary>
        private void AddType(TypeReference tr)
        {
            if (tr == null) return;
            foreach (var td in tr.NamedTypes().Select(Resolve))
                if (td != null && _surface.Types.Add(td)) _typeQueue.Enqueue(td);
        }

        private void AddMember(IMemberDefinition m)
        {
            if (m == null || !IsTarget(m.DeclaringType)) return;
            if (!_surface.Members.Add(m)) return;
            _memberQueue.Enqueue(m);
            AddType(m.DeclaringType);
        }

        private bool IsTarget(TypeDefinition td) =>
            td != null && _targets.Contains(td.AssemblyName());

        /// <summary>
        /// Resolves a reference only when it points into an assembly we stub. Everything else - the BCL,
        /// the engine, whatever the consumer gets from packages - is deliberately left unresolved, so a
        /// missing dependency never turns into a crash.
        /// </summary>
        public TypeDefinition Resolve(TypeReference t)
        {
            if (t == null || !(t.ScopeAssembly() is string assembly) || !_targets.Contains(assembly)) return null;
            try
            {
                var td = t.Resolve();
                return IsTarget(td) ? td : null;
            }
            catch (AssemblyResolutionException) { return null; }
        }
    }
}
