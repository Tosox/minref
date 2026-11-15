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

        /// <summary>Full names of every type the stub projects compile against besides the stubs; null when unknown.</summary>
        private readonly HashSet<string> _available;

        public SurfaceCollector(GenerateOptions options, HashSet<string> targets,
                                IReadOnlyDictionary<string, AssemblyDefinition> assemblies)
        {
            _options = options;
            _targets = targets;
            _assemblies = assemblies;
            _available = options.CompileReferences.Count == 0 ? null : AvailableTypes(options.CompileReferences);
        }

        private static HashSet<string> AvailableTypes(IEnumerable<string> files)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in files.Where(File.Exists))
            {
                try
                {
                    using (var module = ModuleDefinition.ReadModule(file))
                    {
                        foreach (var type in module.GetTypes()) names.Add(type.FullName);
                        foreach (var exported in module.ExportedTypes) names.Add(exported.FullName);   // facades forward
                    }
                }
                catch (BadImageFormatException) { }
            }
            return names;
        }

        public Surface Collect(ReaderParameters readParams)
        {
            foreach (var path in _options.Consumers)
            {
                using (var module = ModuleDefinition.ReadModule(path, readParams))
                {
                    CollectInheritance(module);
                    CollectReferences(module);
                    CollectNamedAttributeArguments(module);
                    if (_options.ScanNameof) CollectNameofTargets(module);
                }
            }

            if (_options.KeepFile != null) ApplyKeepFile();
            CollectConstantHolders();

            Close();
            IndexAccessors();
            BuildDependencyGraph();
            return _surface;
        }

        // ----- seeds -----

        /// <summary>
        /// The whole target base chain, not just the direct base: an override of a method declared two
        /// levels up (Thing : Entity, overriding Entity.Tick) needs that declaration as much as any.
        /// </summary>
        private void CollectInheritance(ModuleDefinition module)
        {
            foreach (var td in module.GetTypes())
            {
                foreach (var i in td.Interfaces)
                    if (Resolve(i.InterfaceType) is TypeDefinition id) _inherited.Add(id);

                for (var b = Resolve(td.BaseType); b != null && _inherited.Add(b); b = Resolve(b.BaseType))
                    foreach (var i in b.Interfaces)
                        if (Resolve(i.InterfaceType) is TypeDefinition id) _inherited.Add(id);
            }
        }

        private void CollectReferences(ModuleDefinition module)
        {
            foreach (var tr in module.GetTypeReferences()) AddType(tr);

            foreach (var mr in module.GetMemberReferences())
            {
                if (Resolve(mr.DeclaringType) == null) continue;
                try
                {
                    var member = mr.Resolve() as IMemberDefinition;
                    if (member != null) _surface.Referenced.Add(member);
                    AddMember(member);
                }
                catch (AssemblyResolutionException) { }
            }
        }

        /// <summary>
        /// [ServerRpc(RequireOwnership = false)] names the property in the attribute blob and emits no
        /// member reference, so a stub attribute without it does not compile. These are real uses.
        /// </summary>
        private void CollectNamedAttributeArguments(ModuleDefinition module)
        {
            foreach (var attribute in AllAttributes(module))
            {
                if (!(Resolve(attribute.AttributeType) is TypeDefinition type)) continue;
                try
                {
                    var names = attribute.Properties.Select(p => p.Name).Concat(attribute.Fields.Select(f => f.Name));
                    foreach (var name in names)
                        foreach (var member in NamedMembersUpTheChain(type, name))
                        {
                            _surface.Referenced.Add(member);
                            AddMember(member);
                        }
                }
                catch (AssemblyResolutionException) { }   // an enum argument whose type is nowhere on disk
            }
        }

        /// <summary>A property or field by name, on the attribute or a base it inherits it from; setters for properties.</summary>
        private IEnumerable<IMemberDefinition> NamedMembersUpTheChain(TypeDefinition type, string name)
        {
            foreach (var t in new[] { type }.Concat(BaseChain(type)))
            {
                var property = t.Properties.FirstOrDefault(p => p.Name == name);
                if (property != null) return new IMemberDefinition[] { property.SetMethod, property.GetMethod }.Where(m => m != null);
                var field = t.Fields.FirstOrDefault(f => f.Name == name);
                if (field != null) return new[] { field };
            }
            return Enumerable.Empty<IMemberDefinition>();
        }

        private static IEnumerable<CustomAttribute> AllAttributes(ModuleDefinition module)
        {
            var providers = new List<ICustomAttributeProvider> { module.Assembly, module };
            foreach (var type in module.GetTypes())
            {
                providers.Add(type);
                providers.AddRange(type.GenericParameters);
                providers.AddRange(type.Fields);
                providers.AddRange(type.Properties);
                providers.AddRange(type.Events);
                foreach (var method in type.Methods)
                {
                    providers.Add(method);
                    providers.Add(method.MethodReturnType);
                    providers.AddRange(method.Parameters);
                    providers.AddRange(method.GenericParameters);
                }
            }
            return providers.Where(p => p.HasCustomAttributes).SelectMany(p => p.CustomAttributes);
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

            foreach (var type in module.GetTypes()) CollectAttributeNameofTargets(type);
        }

        /// <summary>
        /// The same pairing for attribute arguments, where nameof is just as invisible:
        /// [HarmonyPatch(typeof(X), nameof(X.Y))]. Harmony also splits the pair across attributes - typeof
        /// on the class, the name on it or on a method - so a type and all its members' attributes are
        /// paired as one.
        /// </summary>
        private void CollectAttributeNameofTargets(TypeDefinition type)
        {
            var attributes = type.CustomAttributes
                .Concat(type.Methods.SelectMany(m => m.CustomAttributes))
                .Concat(type.Fields.SelectMany(f => f.CustomAttributes))
                .Concat(type.Properties.SelectMany(p => p.CustomAttributes));

            var types = new List<TypeDefinition>();
            var names = new List<string>();
            foreach (var attribute in attributes)
            {
                try
                {
                    foreach (var argument in attribute.ConstructorArguments
                                 .Concat(attribute.Properties.Select(p => p.Argument))
                                 .Concat(attribute.Fields.Select(f => f.Argument)))
                        CollectArgument(argument.Value, types, names);
                }
                catch (AssemblyResolutionException) { }   // an enum argument whose type is nowhere on disk
            }

            foreach (var td in types)
                foreach (var name in names)
                    AddNamedMembers(td, name);
        }

        private void CollectArgument(object value, List<TypeDefinition> types, List<string> names)
        {
            switch (value)
            {
                case TypeReference tr when Resolve(tr) is TypeDefinition td: types.Add(td); break;
                case string s: names.Add(s); break;
                case CustomAttributeArgument boxed: CollectArgument(boxed.Value, types, names); break;
                case CustomAttributeArgument[] array:
                    foreach (var element in array) CollectArgument(element.Value, types, names);
                    break;
            }
        }

        private void AddNamedMembers(TypeDefinition type, string name)
        {
            foreach (var m in type.Methods.Where(x => x.Name == name)) AddSurplus(m);
            foreach (var f in type.Fields.Where(x => x.Name == name)) AddSurplus(f);
            foreach (var p in type.Properties.Where(x => x.Name == name))
            {
                AddSurplus(p.GetMethod);
                AddSurplus(p.SetMethod);
            }
        }

        /// <summary>
        /// A const is inlined, so a type used only for one (TreeOpenMasks.ThingFilter) leaves no reference
        /// at all - not even to the type. Public static classes declaring public consts are carried whole,
        /// since nothing could tell which a consumer read. Static only: a static class drags in no base
        /// hierarchy, where sweeping every const-holding type quadrupled a game assembly's stubs.
        /// shortcut: a const on a non-static type nothing else references is still missed (loud: the
        /// consumer stops compiling); --keep covers it.
        /// </summary>
        private void CollectConstantHolders()
        {
            foreach (var assembly in _targets.Where(_assemblies.ContainsKey).Select(t => _assemblies[t]))
                foreach (var type in assembly.MainModule.GetTypes())
                    if (type.IsAbstract && type.IsSealed && IsVisible(type) && type.Fields.Any(f => IsConstant(f) && f.IsPublic))
                        AddType(type);
        }

        /// <summary>A metadata constant, or a decimal one - which is a static readonly field with [DecimalConstant].</summary>
        private static bool IsConstant(FieldDefinition f) => f.HasConstant || CSharpSyntax.DecimalConstant(f) != null;

        private static bool IsVisible(TypeDefinition type) =>
            type.IsNested ? type.IsNestedPublic && IsVisible(type.DeclaringType) : type.IsPublic;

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
            AddAttributeTypes(td);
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
                if (IsConstant(f) && (f.IsPublic || f.IsFamily || f.IsFamilyOrAssembly)) AddMember(f);

            if (_inherited.Contains(td))
                foreach (var m in td.Methods)
                    if (m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly) AddSurplus(m);

            AddOverridesIn(td);

            var inheritedAbstracts = BaseChain(td).SelectMany(b => b.Methods)
                .Where(m => m.IsAbstract && _surface.Members.Contains(m)).ToList();
            foreach (var m in inheritedAbstracts) AddImplementation(td, m);
        }

        private void ExpandMember(IMemberDefinition member)
        {
            switch (member)
            {
                case MethodDefinition md:
                    AddAttributeTypes(md);
                    AddAttributeTypes(md.MethodReturnType);
                    foreach (var p in md.Parameters) AddAttributeTypes(p);
                    foreach (var property in md.DeclaringType.Properties.Where(p => p.GetMethod == md || p.SetMethod == md))
                        AddAttributeTypes(property);
                    AddType(md.ReturnType);
                    foreach (var p in md.Parameters) AddType(p.ParameterType);
                    AddConstraints(md.GenericParameters);
                    AddMember(Overridden(md));
                    if (md.IsVirtual)
                        foreach (var td in _surface.Types.Where(t => BaseChain(t).Contains(md.DeclaringType)).ToList())
                            AddOverridesIn(td);
                    if (md.IsSpecialName && CSharpSyntax.PairedOperators.TryGetValue(md.Name, out var partner))
                        foreach (var other in md.DeclaringType.Methods.Where(o => o.Name == partner && SameShape(o, md, ignoreName: true)))
                            AddMember(other);
                    if (md.IsAbstract && !md.DeclaringType.IsInterface)
                        foreach (var td in _surface.Types.ToList()) AddImplementation(td, md);
                    break;
                case FieldDefinition fd:
                    AddAttributeTypes(fd);
                    AddType(fd.FieldType);
                    break;
            }
        }

        /// <summary>
        /// The attributes the stubs keep (CSharpSyntax.KeptAttributes) may be the library's own internal
        /// polyfills - a netstandard library compiled with new C# defines InterpolatedStringHandler and
        /// CollectionBuilder itself. Nothing references them, so they join the surface here, constructor
        /// and named members included, or the stub silently drops the attribute.
        /// </summary>
        private void AddAttributeTypes(ICustomAttributeProvider provider)
        {
            if (provider == null || !provider.HasCustomAttributes) return;
            foreach (var attribute in provider.CustomAttributes)
            {
                if (!CSharpSyntax.KeptAttributes.Contains(attribute.AttributeType.FullName)) continue;
                if (!(Resolve(attribute.AttributeType) is TypeDefinition type)) continue;
                AddType(type);
                try
                {
                    AddMember(attribute.Constructor.Resolve());
                    foreach (var name in attribute.Properties.Select(p => p.Name).Concat(attribute.Fields.Select(f => f.Name)))
                        foreach (var member in NamedMembersUpTheChain(type, name)) AddMember(member);
                }
                catch (AssemblyResolutionException) { }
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

        /// <summary>
        /// C# takes default values and parameter names from the most derived override the receiver's type
        /// can see: leaf.Describe() compiles Leaf's default, not Base's - and the call still references
        /// Base.Describe, so nothing else would bring Leaf's override in.
        /// </summary>
        private void AddOverridesIn(TypeDefinition type)
        {
            foreach (var m in type.Methods.Where(IsOverride).ToList())
                if (Overridden(m) is MethodDefinition overridden && _surface.Members.Contains(overridden))
                    AddSurplus(m);
        }

        /// <summary>An override - including a covariant-return one, which metadata makes a new slot.</summary>
        private static bool IsOverride(MethodDefinition m) =>
            m.IsVirtual && (!m.IsNewSlot || m.CustomAttributes.Any(a =>
                a.AttributeType.FullName == "System.Runtime.CompilerServices.PreserveBaseOverridesAttribute"));

        /// <summary>The virtual declaration an override overrides, if it is in a target base type.</summary>
        /// <summary>For the writer: the declaration an override overrides, within the stubbed assemblies.</summary>
        public MethodDefinition OverriddenDeclaration(MethodDefinition m) => Overridden(m);

        private MethodDefinition Overridden(MethodDefinition m) =>
            !IsOverride(m)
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
        private static bool SameShape(MethodDefinition a, MethodDefinition b, bool ignoreName = false) =>
            (ignoreName || a.Name == b.Name) &&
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

        /// <summary>
        /// A member added on speculation - a whole inherited type, a nameof guess - rather than because
        /// the consumer references it. Its value is that it costs nothing, which stops being true when its
        /// signature names a type the stubs cannot compile against (Unity's Span overloads on net472).
        /// The consumer never uses such a member: it could not have compiled if it did.
        /// </summary>
        private void AddSurplus(IMemberDefinition m)
        {
            if (m != null && IsCompilable(m)) AddMember(m);
        }

        public bool IsCompilable(IMemberDefinition member)
        {
            if (_available == null) return true;

            IEnumerable<TypeReference> signature;
            switch (member)
            {
                case MethodDefinition md:
                    signature = new[] { md.ReturnType }.Concat(md.Parameters.Select(p => p.ParameterType))
                        .Concat(md.GenericParameters.SelectMany(g => g.Constraints).Select(c => c.ConstraintType));
                    break;
                case FieldDefinition fd:
                    signature = new[] { fd.FieldType };
                    break;
                default:
                    return true;
            }

            return signature.SelectMany(t => t.NamedTypes())
                .All(t => Resolve(t) != null || _available.Contains(t.FullName));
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
        /// <summary>
        /// Any type, target or not, for reading the shape of something the stubs only name - a framework
        /// interface a stub type keeps. Null if it is nowhere on disk, or if the stubs could not compile
        /// against it.
        /// </summary>
        /// <summary>Whether the stub projects' compile references are known - required before keeping anything foreign.</summary>
        public bool KnowsAvailability => _available != null;

        /// <summary>Whether the stub projects can see a type by name; false when that is unknown.</summary>
        public bool IsAvailable(string fullName) => _available != null && _available.Contains(fullName);

        public TypeDefinition ResolveForeign(TypeReference t)
        {
            var element = t.GetElementType();
            if (_available != null && !_available.Contains(element.FullName)) return null;
            try { return element.Resolve(); }
            catch (AssemblyResolutionException) { return null; }
        }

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
