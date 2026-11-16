using Mono.Cecil;
using Mono.Cecil.Cil;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MinRef
{
    /// <summary>
    /// Works out which types and members of the target assemblies the consumers need - so the trimmer
    /// knows what to keep. Seeds come from the consumers (what they reference, derive from, name), then
    /// a worklist closes over everything those drag in.
    ///
    /// Over-including is always the safe direction: a surplus member costs a few bytes, a missing one
    /// costs a compile error - or worse, a consumer that compiles differently.
    /// </summary>
    internal sealed class SurfaceCollector
    {
        private readonly GenerateOptions _options;
        private readonly HashSet<string> _targets;
        private readonly IReadOnlyDictionary<string, List<AssemblyDefinition>> _assemblies;

        private readonly Surface _surface = new Surface();
        private readonly Queue<TypeDefinition> _typeQueue = new Queue<TypeDefinition>();
        private readonly Queue<IMemberDefinition> _memberQueue = new Queue<IMemberDefinition>();

        /// <summary>
        /// Target types a consumer derives from or implements - and their whole base chain. An override
        /// or an interface implementation emits no member reference, so these are kept whole. Miss one
        /// and the consumer compiles an override against nothing.
        /// </summary>
        private readonly HashSet<TypeDefinition> _inherited = new HashSet<TypeDefinition>();

        /// <summary>Per consumer: the namespaces its using directives import, and the assemblies it references.</summary>
        private readonly List<(HashSet<string> Namespaces, HashSet<string> Referenced)> _imports =
            new List<(HashSet<string> Namespaces, HashSet<string> Referenced)>();

        public SurfaceCollector(GenerateOptions options, HashSet<string> targets,
                                IReadOnlyDictionary<string, List<AssemblyDefinition>> assemblies)
        {
            _options = options;
            _targets = targets;
            _surface.Targets = targets;
            _assemblies = assemblies;
        }

        public Surface Collect(ReaderParameters readParams)
        {
            foreach (var path in _options.Consumers)
            {
                using (var module = ReadConsumer(path, readParams))
                {
                    CollectInheritance(module);
                    CollectReferences(module);
                    CollectConstrainedArguments(module);
                    CollectXamlUses(module);
                    CollectImports(module);
                    CollectNamedAttributeArguments(module);

                    if (_options.ScanNameof) CollectNameofTargets(module);
                }
            }

            if (_options.KeepFile != null) ApplyKeepFile();
            CollectConstantHolders();
            Close();

            // Last among the seeds: an imported namespace is only empty once nothing else is kept in it.
            KeepImportedNamespaces();
            Close();

            // The assemblies' own attributes ([InternalsVisibleTo], [TargetFramework]...) go into the
            // trimmed copy as well, and they may name the assembly's own attribute types.
            foreach (var assembly in _surface.Types.Select(t => t.Module.Assembly).Distinct().ToList())
            {
                AddAttributeTypes(assembly);
                AddAttributeTypes(assembly.MainModule);
            }
            Close();

            return _surface;
        }

        /// <summary>
        /// With its portable PDB when there is one: using directives are recorded only there (see
        /// CollectImports). Symbols are a bonus - a missing, mismatched or Windows-format PDB reads without.
        /// Both are read into memory: a consumer's output can be another's reference, and init rebuilds it
        /// (ReferenceResolver.Read).
        /// </summary>
        private static ModuleDefinition ReadConsumer(string path, ReaderParameters parameters)
        {
            try
            {
                var pdb = Path.ChangeExtension(path, ".pdb");
                return ModuleDefinition.ReadModule(path, new ReaderParameters
                {
                    AssemblyResolver = parameters.AssemblyResolver,
                    InMemory = true,
                    ReadSymbols = true,
                    SymbolStream = File.Exists(pdb) ? new MemoryStream(File.ReadAllBytes(pdb)) : null,
                    SymbolReaderProvider = new DefaultSymbolReaderProvider(throwIfNoSymbol: false),
                });
            }
            catch (Exception e) when (!(e is AssemblyResolutionException))
            {
                return ModuleDefinition.ReadModule(path, new ReaderParameters { AssemblyResolver = parameters.AssemblyResolver, InMemory = true });
            }
        }

        // ----- seeds: what the consumers use -----

        private void CollectInheritance(ModuleDefinition module)
        {
            foreach (var type in module.GetTypes())
            {
                foreach (var implementation in type.Interfaces)
                    if (Resolve(implementation.InterfaceType) is TypeDefinition iface) _inherited.Add(iface);

                // The whole chain: overriding Entity.Tick through Thing : Entity needs Entity's declaration.
                for (var b = Resolve(type.BaseType); b != null && _inherited.Add(b); b = Resolve(b.BaseType))
                    foreach (var implementation in b.Interfaces)
                        if (Resolve(implementation.InterfaceType) is TypeDefinition iface) _inherited.Add(iface);
            }
        }

        private void CollectReferences(ModuleDefinition module)
        {
            foreach (var type in module.GetTypeReferences()) AddType(type);

            foreach (var member in module.GetMemberReferences())
            {
                if (Resolve(member.DeclaringType) == null) continue;

                try { AddMember(member.Resolve() as IMemberDefinition); }
                catch (AssemblyResolutionException) { }
            }
        }

        /// <summary>
        /// `Create&lt;Derived&gt;()` with `where T : new()` needs Derived's public parameterless constructor,
        /// yet the compiled call names only the type argument - the constructor leaves no reference. (The
        /// F# consumer found it; the C# one also wrote `new Derived()` elsewhere, which hid it.) The
        /// compiler checks constraints wherever a constructed generic appears, so every one the consumer
        /// mentions - in bodies and in signatures - is matched against its parameters.
        /// </summary>
        private void CollectConstrainedArguments(ModuleDefinition module)
        {
            foreach (var type in module.GetTypes())
            {
                CheckConstraints(type.BaseType);
                foreach (var implementation in type.Interfaces) CheckConstraints(implementation.InterfaceType);
                foreach (var field in type.Fields) CheckConstraints(field.FieldType);
                foreach (var property in type.Properties) CheckConstraints(property.PropertyType);
                foreach (var @event in type.Events) CheckConstraints(@event.EventType);

                foreach (var method in type.Methods)
                {
                    CheckConstraints(method.ReturnType);
                    foreach (var parameter in method.Parameters) CheckConstraints(parameter.ParameterType);
                    if (!method.HasBody) continue;

                    foreach (var variable in method.Body.Variables) CheckConstraints(variable.VariableType);
                    foreach (var instruction in method.Body.Instructions)
                    {
                        switch (instruction.Operand)
                        {
                            case MethodReference called: CheckConstraints(called); break;
                            case FieldReference field: CheckConstraints(field.DeclaringType); break;
                            case TypeReference named: CheckConstraints(named); break;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// What WPF markup uses, read from the compiled BAML (see Baml): it is not in the IL. A type named
        /// there keeps its parameterless constructor - XAML creates its elements - and each member named on
        /// it keeps, through the base chain: the property or event itself, an attached property's Get/Set,
        /// and the XProperty / XEvent fields behind them.
        /// </summary>
        private void CollectXamlUses(ModuleDefinition module)
        {
            foreach (var use in Baml.Uses(module))
            {
                var name = use.Key.Replace('+', '/');
                foreach (var type in TargetAssemblies().Select(a => a.MainModule.GetType(name)).Where(t => t != null))
                {
                    AddType(type);
                    foreach (var constructor in type.Methods.Where(m => m.IsConstructor && !m.IsStatic && !m.HasParameters))
                        AddMember(constructor);

                    foreach (var owner in new[] { type }.Concat(BaseChain(type)))
                        foreach (var member in use.Value)
                            foreach (var candidate in new[] { member, "Get" + member, "Set" + member, member + "Property", member + "Event" })
                                AddNamedMembers(owner, candidate);
                }
            }
        }

        /// <summary>
        /// `using HarmonyLib.Tools;` must name a namespace that exists, used or not, and an unused one leaves
        /// nothing in the IL - NeoModLoader failed against its stubs with CS0234. The portable PDB records
        /// every using directive as an import scope: namespaces are noted for KeepImportedNamespaces, types
        /// (`using static`, `using X = ...`) are kept outright.
        /// </summary>
        private void CollectImports(ModuleDefinition module)
        {
            if (!module.HasSymbols) return;

            var namespaces = new HashSet<string>(StringComparer.Ordinal);
            var seen = new HashSet<ImportDebugInformation>();

            foreach (var method in module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody))
            {
                for (var import = method.DebugInformation.Scope?.Import; import != null && seen.Add(import); import = import.Parent)
                {
                    foreach (var target in import.Targets)
                    {
                        if (target.Type != null && Resolve(target.Type) is TypeDefinition type) AddType(type);
                        else if (!string.IsNullOrEmpty(target.Namespace)) namespaces.Add(target.Namespace);
                    }
                }
            }

            _imports.Add((namespaces, new HashSet<string>(module.AssemblyReferences.Select(VersionKey), StringComparer.OrdinalIgnoreCase)));
        }

        /// <summary>
        /// An imported target namespace nothing else is kept in keeps its smallest visible type, so that it
        /// exists. In the versions the consumer was compiled against, when it references any of them.
        /// </summary>
        private void KeepImportedNamespaces()
        {
            foreach (var (namespaces, referenced) in _imports)
            {
                foreach (var name in namespaces)
                {
                    // Internal types count too: a namespace exists for the compiler if any type is in it or
                    // below it (BepInEx.IL2CPP only holds the internal BepInEx.IL2CPP.RuntimeFixes.RedirectStdErrFix).
                    var holders = TargetAssemblies().Where(a => a.MainModule.Types.Any(t => t.Name != "<Module>" && InNamespace(t, name))).ToList();
                    if (holders.Count == 0) continue;   // the framework's, or the consumer's own

                    var compiled = holders.Where(a => referenced.Contains(VersionKey(a.Name))).ToList();
                    if (compiled.Count == 0) compiled = holders;

                    if (_surface.Types.Any(t => !t.IsNested && InNamespace(t, name) && compiled.Contains(t.Module.Assembly))) continue;

                    // A visible one when there is one, the smallest.
                    AddType(compiled.SelectMany(a => a.MainModule.Types)
                        .Where(t => t.Name != "<Module>" && InNamespace(t, name))
                        .OrderBy(t => IsVisible(t) ? 0 : 1)
                        .ThenBy(t => t.Methods.Count + t.Fields.Count + t.Properties.Count + t.Events.Count + t.NestedTypes.Count)
                        .First());
                }
            }
        }

        private static bool InNamespace(TypeDefinition type, string name) =>
            type.Namespace == name || type.Namespace.StartsWith(name + ".", StringComparison.Ordinal);

        private static string VersionKey(AssemblyNameReference name) => $"{name.Name} {name.Version}";

        private void CheckConstraints(MethodReference method)
        {
            CheckConstraints(method.DeclaringType);
            if (!(method is GenericInstanceMethod instance)) return;

            foreach (var argument in instance.GenericArguments) CheckConstraints(argument);
            KeepConstructed(instance.GenericArguments, TryResolve(() => instance.ElementMethod.Resolve())?.GenericParameters);
        }

        private void CheckConstraints(TypeReference type)
        {
            for (; type is TypeSpecification specification; type = specification.ElementType)
            {
                if (!(type is GenericInstanceType instance)) continue;

                foreach (var argument in instance.GenericArguments) CheckConstraints(argument);
                KeepConstructed(instance.GenericArguments, TryResolve(() => instance.ElementType.Resolve())?.GenericParameters);
            }
        }

        /// <summary>A target type filling a `new()` parameter keeps the constructor that satisfies it.</summary>
        private void KeepConstructed(IList<TypeReference> arguments, IList<GenericParameter> parameters)
        {
            if (parameters == null) return;

            for (var i = 0; i < arguments.Count && i < parameters.Count; i++)
            {
                if (!parameters[i].HasDefaultConstructorConstraint || !(Resolve(arguments[i]) is TypeDefinition target)) continue;

                foreach (var constructor in target.Methods.Where(m => m.IsConstructor && !m.IsStatic && !m.HasParameters))
                    AddMember(constructor);
            }
        }

        /// <summary>
        /// The generic's own definition, for its constraints: it may live anywhere - Activator.CreateInstance
        /// is in the BCL - so it is read, never kept, and one that cannot be found is skipped.
        /// </summary>
        private static T TryResolve<T>(Func<T> resolve) where T : class
        {
            try { return resolve(); }
            catch (AssemblyResolutionException) { return null; }
        }

        /// <summary>
        /// [ServerRpc(RequireOwnership = false)] names RequireOwnership in the attribute blob and emits
        /// no member reference - yet the consumer cannot compile without it.
        /// </summary>
        private void CollectNamedAttributeArguments(ModuleDefinition module)
        {
            foreach (var attribute in ConsumerAttributes(module))
            {
                if (!(Resolve(attribute.AttributeType) is TypeDefinition type)) continue;

                try
                {
                    var names = attribute.Properties.Select(p => p.Name).Concat(attribute.Fields.Select(f => f.Name));
                    foreach (var name in names)
                        foreach (var member in NamedMembersUpTheChain(type, name))
                            AddMember(member);
                }
                catch (AssemblyResolutionException) { }   // an enum argument whose type is nowhere on disk
            }
        }

        /// <summary>
        /// nameof leaves nothing behind but a string, so members named only that way are invisible to a
        /// reference scan - and for a patching consumer those are exactly the members it exists to touch.
        /// typeof(X) + nameof(X.Y) compiles to an ldtoken and an ldstr in the same method body, or to
        /// attribute arguments ([HarmonyPatch(typeof(X), nameof(X.Y))]). Every target type is paired with
        /// every string from the same place: over-including, which is the right way round.
        /// </summary>
        private void CollectNameofTargets(ModuleDefinition module)
        {
            foreach (var method in module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody))
            {
                var types = new List<TypeDefinition>();
                var names = new List<string>();

                foreach (var instruction in method.Body.Instructions)
                {
                    if (instruction.OpCode.Code == Code.Ldtoken && instruction.Operand is TypeReference reference &&
                        Resolve(reference) is TypeDefinition type)
                        types.Add(type);

                    else if (instruction.OpCode.Code == Code.Ldstr && instruction.Operand is string text)
                        names.Add(text);

                    // Or as a generic argument, no typeof at all: EndlessHostRoles'
                    // GetStateMachineMoveNext<AirshipExileController>(nameof(AirshipExileController.WrapUpAndSpawn)).
                    else if (instruction.Operand is MethodReference called)
                        types.AddRange(GenericArguments(called).SelectMany(a => a.NamedTypes()).Select(Resolve).Where(t => t != null));
                }

                Pair(types, names);
            }

            // Harmony splits the pair across attributes - typeof on the class, the name on a method - so a
            // type and all its members' attributes count as one place.
            foreach (var type in module.GetTypes())
            {
                var types = new List<TypeDefinition>();
                var names = new List<string>();

                foreach (var attribute in type.AttributeProviders().Where(p => p.HasCustomAttributes).SelectMany(p => p.CustomAttributes))
                {
                    try
                    {
                        foreach (var argument in attribute.ConstructorArguments
                                     .Concat(attribute.Properties.Select(p => p.Argument))
                                     .Concat(attribute.Fields.Select(f => f.Argument)))
                            CollectArgument(argument.Value, types, names);
                    }
                    catch (AssemblyResolutionException) { }
                }

                Pair(types, names);
            }
        }

        /// <summary>The type arguments a call supplies: the method's own, and its declaring type's (Helper&lt;X&gt;.Find).</summary>
        private static IEnumerable<TypeReference> GenericArguments(MethodReference method) =>
            (method is GenericInstanceMethod instance ? instance.GenericArguments : Enumerable.Empty<TypeReference>())
                .Concat(method.DeclaringType is GenericInstanceType declaring ? declaring.GenericArguments : Enumerable.Empty<TypeReference>());

        private void CollectArgument(object value, List<TypeDefinition> types, List<string> names)
        {
            switch (value)
            {
                case TypeReference reference when Resolve(reference) is TypeDefinition type:
                    types.Add(type);
                    break;

                case string text:
                    names.Add(text);
                    break;

                case CustomAttributeArgument boxed:
                    CollectArgument(boxed.Value, types, names);
                    break;

                case CustomAttributeArgument[] array:
                    foreach (var element in array) CollectArgument(element.Value, types, names);
                    break;
            }
        }

        private void Pair(List<TypeDefinition> types, List<string> names)
        {
            foreach (var type in types)
                foreach (var name in names)
                    AddNamedMembers(type, name);
        }

        /// <summary>
        /// A const is inlined, so a type used only for one (TreeOpenMasks.ThingFilter) leaves no trace in
        /// the consumer at all. Public static classes declaring public consts are kept with them.
        /// shortcut: a const on a non-static type nothing else references is still missed (loud: the
        /// consumer stops compiling); --keep covers it.
        /// </summary>
        private void CollectConstantHolders()
        {
            foreach (var assembly in TargetAssemblies())
                foreach (var type in assembly.MainModule.GetTypes())
                    if (type.IsAbstract && type.IsSealed && IsVisible(type) && type.Fields.Any(f => IsConstant(f) && f.IsPublic))
                        AddType(type);
        }

        /// <summary>
        /// Lines of "Namespace.Type" or "Namespace.Type::Member" (nested types take either separator):
        /// the escape hatch for members reached by a name no scan can predict.
        /// </summary>
        private void ApplyKeepFile()
        {
            var assemblies = TargetAssemblies().ToList();

            foreach (var raw in File.ReadAllLines(_options.KeepFile))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;

                var split = line.Split(new[] { "::" }, 2, StringSplitOptions.None);
                var typeName = split[0].Trim().Replace('+', '/');
                var memberName = split.Length > 1 ? split[1].Trim() : null;

                // In every version that has it: the keep file names a type, not a release.
                var types = assemblies.Select(a => a.MainModule.GetType(typeName)).Where(t => t != null).ToList();
                if (types.Count == 0)
                {
                    Console.Error.WriteLine($"warning: keep entry not found: {line}");
                    continue;
                }

                foreach (var type in types)
                {
                    if (memberName == null) AddType(type);
                    else AddNamedMembers(type, memberName);
                }
            }
        }

        // ----- closure: what the kept items drag in -----

        /// <summary>Worklist to a fixed point: every type and member added may drag in more of either.</summary>
        private void Close()
        {
            while (_typeQueue.Count > 0 || _memberQueue.Count > 0)
            {
                while (_typeQueue.Count > 0) ExpandType(_typeQueue.Dequeue());
                while (_memberQueue.Count > 0) ExpandMember(_memberQueue.Dequeue());
            }
        }

        private void ExpandType(TypeDefinition type)
        {
            // What the type's own metadata row points at.
            if (type.IsNested) AddType(type.DeclaringType);
            AddType(type.BaseType);
            foreach (var implementation in type.Interfaces) AddType(implementation.InterfaceType);
            AddConstraints(type.GenericParameters);

            AddAttributeTypes(type);
            foreach (var implementation in type.Interfaces) AddAttributeTypes(implementation);

            // Values the consumer inlines: enum members and constants. A trimmed one does not compile. Private
            // ones too: a publicizer or InternalsVisibleTo makes them usable, and inlined, nothing names them
            // (EndlessHostRoles reads DoorsSystemType's private IdMask through the BepInEx publicizer).
            foreach (var field in type.Fields)
                if (type.IsEnum || IsConstant(field))
                    AddMember(field);

            // A struct's instance fields decide what it is - unmanaged or not, its size, an inline array -
            // so they stay, private or not.
            if (type.IsValueType)
                foreach (var field in type.Fields.Where(f => !f.IsStatic))
                    AddMember(field);

            // So do its overrides - ToString, Equals, GetHashCode. `"id: " + fileId` calls an overridden
            // ToString on a copy of the struct and boxes it otherwise, yet references only Object.ToString:
            // without the override the stub build compiled, to different IL (NeoModLoader's Steamworks).
            if (type.IsValueType && !type.IsEnum)
                foreach (var method in type.Methods.Where(m => m.IsVirtual && m.IsReuseSlot))
                    AddMember(method);

            if (_inherited.Contains(type))
                foreach (var method in type.Methods.Where(IsVisible))
                    AddMember(method);

            // A delegate is its signature: a lambda for it needs Invoke even when nothing calls it.
            if (type.BaseType?.FullName == "System.MulticastDelegate")
                foreach (var method in type.Methods)
                    AddMember(method);

            AddOverridesIn(type);
        }

        private void ExpandMember(IMemberDefinition member)
        {
            switch (member)
            {
                case MethodDefinition method:
                    AddType(method.ReturnType);
                    foreach (var parameter in method.Parameters) AddType(parameter.ParameterType);
                    AddConstraints(method.GenericParameters);

                    foreach (var provider in method.AttributeProviders()) AddAttributeTypes(provider);
                    foreach (var owner in AccessorOwners(method)) AddAttributeTypes(owner);

                    // An event comes with both accessors: the compiler crashes reading one with only `add`.
                    foreach (var @event in AccessorOwners(method).OfType<EventDefinition>())
                    {
                        AddMember(@event.AddMethod);
                        AddMember(@event.RemoveMethod);
                    }

                    // A call binds to the original virtual declaration, and takes its defaults from the
                    // most derived override the receiver's type can see.
                    AddMember(Overridden(method));
                    if (method.IsVirtual)
                        foreach (var derived in _surface.Types.Where(t => BaseChain(t).Contains(method.DeclaringType)).ToList())
                            AddOverridesIn(derived);

                    AddExtensionDeclaration(method);
                    break;

                case FieldDefinition field:
                    AddType(field.FieldType);
                    AddAttributeTypes(field);
                    break;
            }
        }

        /// <summary>
        /// Attributes are copied into the trimmed assembly as they are, so their types must survive too -
        /// the library's own internal polyfills (InterpolatedStringHandler, IsExternalInit...) and
        /// embedded compiler attributes (Nullable, IsReadOnly) included. Only the constructor row is
        /// read, never the blob: parsing a target's attribute would make the writer re-encode it.
        /// </summary>
        private void AddAttributeTypes(ICustomAttributeProvider provider)
        {
            if (provider == null || !provider.HasCustomAttributes) return;

            foreach (var attribute in provider.CustomAttributes)
            {
                if (Resolve(attribute.AttributeType) == null) continue;   // framework or engine: never trimmed

                AddType(attribute.AttributeType);

                try { AddMember(attribute.Constructor.Resolve()); }
                catch (AssemblyResolutionException) { }
            }
        }

        private void AddConstraints(IEnumerable<GenericParameter> parameters)
        {
            foreach (var parameter in parameters)
                foreach (var constraint in parameter.Constraints)
                    AddType(constraint.ConstraintType);
        }

        // ----- overrides -----

        /// <summary>
        /// C# takes default values and parameter names from the most derived override the receiver's type
        /// can see - leaf.Describe() compiles Leaf's default - while the call still references the base
        /// declaration. So an override in a kept type, of a kept member, is kept as well.
        /// </summary>
        private void AddOverridesIn(TypeDefinition type)
        {
            foreach (var method in type.Methods.Where(IsOverride).ToList())
                if (Overridden(method) is MethodDefinition overridden && _surface.Members.Contains(overridden))
                    AddMember(method);
        }

        /// <summary>An override - a covariant-return one included, which metadata makes a new slot.</summary>
        private static bool IsOverride(MethodDefinition method) =>
            method.IsVirtual && (!method.IsNewSlot || method.CustomAttributes.Any(a =>
                a.AttributeType.FullName == "System.Runtime.CompilerServices.PreserveBaseOverridesAttribute"));

        /// <summary>The virtual declaration an override overrides, if it is in a target base type.</summary>
        private MethodDefinition Overridden(MethodDefinition method) =>
            !IsOverride(method)
                ? null
                : BaseChain(method.DeclaringType).SelectMany(b => b.Methods).FirstOrDefault(b => b.IsVirtual && SameShape(method, b));

        /// <summary>Base types up to the first one outside the target assemblies.</summary>
        private IEnumerable<TypeDefinition> BaseChain(TypeDefinition type)
        {
            for (var b = Resolve(type.BaseType); b != null; b = Resolve(b.BaseType))
                yield return b;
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

        // ----- extension members (C# 14) -----

        /// <summary>
        /// The consumer calls an extension member's implementation - an ordinary static method - but binds
        /// p.Doubled through its declaration: a skeleton in a nested grouping type (&lt;G&gt;$...), tagged
        /// [ExtensionMarker] with the name of a marker type (&lt;M&gt;$...) whose &lt;Extension&gt;$ method
        /// carries the receiver. Keeping an implementation keeps that whole chain.
        /// </summary>
        private void AddExtensionDeclaration(MethodDefinition implementation)
        {
            var owner = implementation.DeclaringType;
            if (!implementation.IsStatic || !(owner.IsAbstract && owner.IsSealed)) return;

            foreach (var grouping in owner.NestedTypes.Where(IsExtensionGrouping))
            {
                foreach (var declaration in grouping.Methods.Where(d => d.Name == implementation.Name))
                {
                    var receivers = declaration.IsStatic ? 0 : 1;
                    if (declaration.Parameters.Count + receivers != implementation.Parameters.Count) continue;

                    var markerName = declaration.CustomAttributes
                        .FirstOrDefault(a => a.AttributeType.Name == "ExtensionMarkerAttribute")?
                        .ConstructorArguments.FirstOrDefault().Value as string;
                    var marker = grouping.NestedTypes.FirstOrDefault(n => n.Name == markerName);
                    if (marker == null) continue;

                    AddMember(declaration);
                    foreach (var method in marker.Methods) AddMember(method);
                }
            }
        }

        private static bool IsExtensionGrouping(TypeDefinition type) =>
            type.IsSpecialName && type.Name.StartsWith("<G>$", StringComparison.Ordinal);

        // ----- adding -----

        /// <summary>Adds every target type a signature type names. Null and non-target types are ignored.</summary>
        private void AddType(TypeReference reference)
        {
            if (reference == null) return;

            foreach (var type in reference.NamedTypes().Select(Resolve))
                if (type != null && _surface.Types.Add(type))
                    _typeQueue.Enqueue(type);
        }

        private void AddMember(IMemberDefinition member)
        {
            if (member == null || !IsTarget(member.DeclaringType)) return;
            if (!_surface.Members.Add(member)) return;

            _memberQueue.Enqueue(member);
            AddType(member.DeclaringType);
        }

        private void AddNamedMembers(TypeDefinition type, string name)
        {
            foreach (var method in type.Methods.Where(m => m.Name == name)) AddMember(method);
            foreach (var field in type.Fields.Where(f => f.Name == name)) AddMember(field);

            foreach (var property in type.Properties.Where(p => p.Name == name))
            {
                AddMember(property.GetMethod);
                AddMember(property.SetMethod);
            }

            foreach (var @event in type.Events.Where(e => e.Name == name))
            {
                AddMember(@event.AddMethod);
                AddMember(@event.RemoveMethod);
            }
        }

        // ----- lookups -----

        /// <summary>
        /// Resolves a reference only when it points into a target assembly. Everything else - the BCL,
        /// the engine, whatever the consumer gets from packages - is deliberately left alone, so a
        /// missing dependency never turns into a crash.
        /// </summary>
        public TypeDefinition Resolve(TypeReference type)
        {
            if (type == null || !(type.ScopeAssembly() is string assembly) || !_targets.Contains(assembly)) return null;

            try
            {
                var definition = type.Resolve();
                return IsTarget(definition) ? definition : null;
            }
            catch (AssemblyResolutionException) { return null; }
        }

        /// <summary>Every version of every target assembly.</summary>
        private IEnumerable<AssemblyDefinition> TargetAssemblies() =>
            _targets.Where(_assemblies.ContainsKey).SelectMany(t => _assemblies[t]);

        /// <summary>
        /// A type of one of the loaded target assemblies - by instance, not by name: a consumer project can
        /// build an assembly named like a target (XUnity.AutoTranslator builds its own UnityEngine proxy),
        /// and by name its own types counted as the target's, entered the surface, and were written from a
        /// module already closed ("Stream was not readable").
        /// </summary>
        private bool IsTarget(TypeDefinition type) => type != null && TargetInstances.Contains(type.Module.Assembly);

        private HashSet<AssemblyDefinition> TargetInstances => _targetInstances ?? (_targetInstances = new HashSet<AssemblyDefinition>(TargetAssemblies()));
        private HashSet<AssemblyDefinition> _targetInstances;

        /// <summary>A property or field by name, on the type or a base it inherits it from; setters for properties.</summary>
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

        /// <summary>The property or event an accessor belongs to - their attributes are kept with it.</summary>
        private static IEnumerable<ICustomAttributeProvider> AccessorOwners(MethodDefinition method)
        {
            foreach (var property in method.DeclaringType.Properties)
                if (property.GetMethod == method || property.SetMethod == method)
                    yield return property;

            foreach (var @event in method.DeclaringType.Events)
                if (@event.AddMethod == method || @event.RemoveMethod == method || @event.InvokeMethod == method)
                    yield return @event;
        }

        private static IEnumerable<CustomAttribute> ConsumerAttributes(ModuleDefinition module) =>
            new ICustomAttributeProvider[] { module.Assembly, module }
                .Concat(module.GetTypes().SelectMany(t => t.AttributeProviders()))
                .Where(p => p.HasCustomAttributes)
                .SelectMany(p => p.CustomAttributes);

        /// <summary>A metadata constant, or a decimal one - which is a static readonly field with [DecimalConstant].</summary>
        private static bool IsConstant(FieldDefinition field) =>
            field.HasConstant || field.CustomAttributes.Any(a =>
                a.AttributeType.FullName == "System.Runtime.CompilerServices.DecimalConstantAttribute");

        private static bool IsVisible(TypeDefinition type) =>
            type.IsNested ? type.IsNestedPublic && IsVisible(type.DeclaringType) : type.IsPublic;

        private static bool IsVisible(FieldDefinition field) => field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly;

        private static bool IsVisible(MethodDefinition method) => method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly;
    }
}
