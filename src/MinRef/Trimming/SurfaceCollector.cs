using Mono.Cecil;
using Mono.Cecil.Cil;

namespace MinRef.Trimming;

/// <summary>
/// Works out which types and members of the target assemblies the consumers need. Seeds come from
/// the consumers (what they reference, derive from, name); a worklist then closes over everything
/// those drag in. Over-including is the safe direction: a surplus member costs a few bytes, a
/// missing one a compile error - or a consumer that compiles differently.
/// </summary>
internal sealed class SurfaceCollector
{
    private readonly GenerateOptions _options;
    private readonly HashSet<string> _targets;
    private readonly ReferenceResolver _resolver;
    private readonly HashSet<AssemblyDefinition> _targetAssemblies;

    private readonly Surface _surface;
    private readonly Queue<TypeDefinition> _typeQueue = new();
    private readonly Queue<IMemberDefinition> _memberQueue = new();

    /// <summary>
    /// Target types a consumer derives from or implements, with their base chains. An override or an
    /// interface implementation emits no member reference, so these keep every visible method.
    /// </summary>
    private readonly HashSet<TypeDefinition> _inherited = [];

    /// <summary>Per consumer: the namespaces its using directives import, and the assemblies it references.</summary>
    private readonly List<(HashSet<string> Namespaces, HashSet<string> Referenced)> _imports = [];

    public SurfaceCollector(GenerateOptions options, HashSet<string> targets, ReferenceResolver resolver)
    {
        _options = options;
        _targets = targets;
        _resolver = resolver;
        _surface = new Surface(targets);
        _targetAssemblies = [.. targets.Where(resolver.Assemblies.ContainsKey).SelectMany(t => resolver.Assemblies[t])];
    }

    public Surface Collect()
    {
        foreach (var path in _options.Consumers)
        {
            using var module = ReadConsumer(path);

            CollectInheritance(module);
            CollectReferences(module);
            CollectConstrainedArguments(module);
            CollectXamlUses(module);
            CollectImports(module);
            CollectNamedAttributeArguments(module);

            if (_options.ScanNameof) CollectNameofTargets(module);
        }

        if (_options.KeepFile != null) ApplyKeepFile(_options.KeepFile);
        CollectConstantHolders();
        Close();

        // Last among the seeds: whether an imported namespace is empty is only known once the rest is kept.
        KeepImportedNamespaces();
        Close();

        // The assemblies' own attributes are copied into the stub, and may name their own attribute types.
        foreach (var assembly in _surface.Types.Select(t => t.Module.Assembly).Distinct().ToList())
        {
            AddAttributeTypes(assembly);
            AddAttributeTypes(assembly.MainModule);
        }
        Close();

        return _surface;
    }

    /// <summary>
    /// Reads a consumer into memory (its file may be rebuilt meanwhile), with its portable PDB when
    /// there is one: using directives are recorded only there.
    /// </summary>
    private ModuleDefinition ReadConsumer(string path)
    {
        try
        {
            var pdb = Path.ChangeExtension(path, ".pdb");
            return ModuleDefinition.ReadModule(path, new ReaderParameters
            {
                AssemblyResolver = _resolver,
                InMemory = true,
                ReadSymbols = true,
                SymbolStream = File.Exists(pdb) ? new MemoryStream(File.ReadAllBytes(pdb)) : null,
                SymbolReaderProvider = new DefaultSymbolReaderProvider(throwIfNoSymbol: false),
            });
        }
        catch (Exception e) when (e is not AssemblyResolutionException)
        {
            // Symbols are optional: a mismatched or Windows-format PDB must not stop the read.
            return ModuleDefinition.ReadModule(path, new ReaderParameters { AssemblyResolver = _resolver, InMemory = true });
        }
    }

    private void CollectInheritance(ModuleDefinition module)
    {
        foreach (var type in module.GetTypes())
        {
            AddInheritedInterfaces(type);

            // The whole chain: overriding Entity.Tick through Thing : Entity needs Entity's declaration.
            for (var b = Resolve(type.BaseType); b != null && _inherited.Add(b); b = Resolve(b.BaseType))
                AddInheritedInterfaces(b);
        }
    }

    private void AddInheritedInterfaces(TypeDefinition type)
    {
        foreach (var implementation in type.Interfaces)
            if (Resolve(implementation.InterfaceType) is { } contract) _inherited.Add(contract);
    }

    private void CollectReferences(ModuleDefinition module)
    {
        foreach (var type in module.GetTypeReferences()) AddType(type);

        foreach (var member in module.GetMemberReferences())
        {
            if (Resolve(member.DeclaringType) == null) continue;

            try { AddMember(member.Resolve()); }
            catch (AssemblyResolutionException) { }
        }
    }

    /// <summary>
    /// `Create&lt;Widget&gt;()` with `where T : new()` needs Widget's parameterless constructor, yet
    /// the call names only the type argument. The compiler checks constraints wherever a constructed
    /// generic appears, so every one the consumer mentions is matched against its parameters.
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

    private void CheckConstraints(MethodReference method)
    {
        CheckConstraints(method.DeclaringType);
        if (method is not GenericInstanceMethod instance) return;

        foreach (var argument in instance.GenericArguments) CheckConstraints(argument);
        KeepConstructed(instance.GenericArguments, TryResolve(() => instance.ElementMethod.Resolve())?.GenericParameters);
    }

    private void CheckConstraints(TypeReference? type)
    {
        for (; type is TypeSpecification specification; type = specification.ElementType)
        {
            if (type is not GenericInstanceType instance) continue;

            foreach (var argument in instance.GenericArguments) CheckConstraints(argument);
            KeepConstructed(instance.GenericArguments, TryResolve(() => instance.ElementType.Resolve())?.GenericParameters);
        }
    }

    /// <summary>A target type filling a `new()` parameter keeps the constructor that satisfies it.</summary>
    private void KeepConstructed(IList<TypeReference> arguments, IList<GenericParameter>? parameters)
    {
        if (parameters == null) return;

        for (var i = 0; i < arguments.Count && i < parameters.Count; i++)
            if (parameters[i].HasDefaultConstructorConstraint && Resolve(arguments[i]) is { } target)
                AddParameterlessConstructors(target);
    }

    /// <summary>A generic's definition may live anywhere, the BCL included: read, never kept, and skipped when not found.</summary>
    private static T? TryResolve<T>(Func<T> resolve) where T : class
    {
        try { return resolve(); }
        catch (AssemblyResolutionException) { return null; }
    }

    /// <summary>
    /// What WPF markup uses, read from the compiled BAML: it is not in the IL. A type named there
    /// keeps its parameterless constructor, and each member named on it is kept through the base
    /// chain: the property or event, an attached property's Get/Set, and the XProperty / XEvent
    /// fields behind them.
    /// </summary>
    private void CollectXamlUses(ModuleDefinition module)
    {
        foreach (var (typeName, members) in Baml.Uses(module))
        {
            var name = typeName.Replace('+', '/');
            foreach (var type in _targetAssemblies.Select(a => a.MainModule.GetType(name)).Where(t => t != null))
            {
                AddType(type);
                AddParameterlessConstructors(type);

                foreach (var owner in BaseChain(type).Prepend(type))
                    foreach (var member in members)
                        foreach (var candidate in new[] { member, "Get" + member, "Set" + member, member + "Property", member + "Event" })
                            AddNamedMembers(owner, candidate);
            }
        }
    }

    /// <summary>
    /// `using Some.Namespace;` must name a namespace that exists, used or not, and leaves nothing in
    /// the IL. The portable PDB records every using directive: namespaces are noted for
    /// <see cref="KeepImportedNamespaces"/>, types (`using static`, `using X = ...`) are kept outright.
    /// </summary>
    private void CollectImports(ModuleDefinition module)
    {
        if (!module.HasSymbols) return;

        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<ImportDebugInformation>();

        foreach (var method in MethodsWithBodies(module))
        {
            for (var import = method.DebugInformation.Scope?.Import; import != null && seen.Add(import); import = import.Parent)
            {
                foreach (var target in import.Targets)
                {
                    if (target.Type != null && Resolve(target.Type) is { } type) AddType(type);
                    else if (!string.IsNullOrEmpty(target.Namespace)) namespaces.Add(target.Namespace);
                }
            }
        }

        _imports.Add((namespaces, new HashSet<string>(module.AssemblyReferences.Select(VersionKey), StringComparer.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// An imported target namespace with nothing kept in it keeps its smallest type, so that it
    /// exists - in the versions the consumer was compiled against, when it references any of them.
    /// </summary>
    private void KeepImportedNamespaces()
    {
        foreach (var (namespaces, referenced) in _imports)
        {
            foreach (var name in namespaces)
            {
                // Internal types count: a namespace exists for the compiler if any type is in or below it.
                var holders = _targetAssemblies
                    .Where(a => a.MainModule.Types.Any(t => !t.IsModuleType() && t.IsInNamespace(name)))
                    .ToList();
                if (holders.Count == 0) continue;   // the framework's, or the consumer's own

                var compiled = holders.Where(a => referenced.Contains(VersionKey(a.Name))).ToList();
                if (compiled.Count == 0) compiled = holders;

                if (_surface.Types.Any(t => !t.IsNested && t.IsInNamespace(name) && compiled.Contains(t.Module.Assembly))) continue;

                AddType(compiled.SelectMany(a => a.MainModule.Types).SmallestIn(name));
            }
        }
    }

    private static string VersionKey(AssemblyNameReference name) => $"{name.Name} {name.Version}";

    /// <summary>
    /// [ServerRpc(RequireOwnership = false)] names RequireOwnership in the attribute blob and emits
    /// no member reference, yet the consumer cannot compile without it.
    /// </summary>
    private void CollectNamedAttributeArguments(ModuleDefinition module)
    {
        foreach (var attribute in ConsumerAttributes(module))
        {
            if (Resolve(attribute.AttributeType) is not { } type) continue;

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
    /// nameof leaves only a string. typeof(X) + nameof(X.Y) compiles to an ldtoken and an ldstr in
    /// one method body, or to attribute arguments ([HarmonyPatch(typeof(X), nameof(X.Y))]). Every
    /// target type is paired with every string from the same place, which over-includes.
    /// </summary>
    private void CollectNameofTargets(ModuleDefinition module)
    {
        foreach (var method in MethodsWithBodies(module))
        {
            List<TypeDefinition> types = [];
            List<string> names = [];

            foreach (var instruction in method.Body.Instructions)
            {
                if (instruction.OpCode.Code == Code.Ldtoken && instruction.Operand is TypeReference reference &&
                    Resolve(reference) is { } type)
                    types.Add(type);

                else if (instruction.OpCode.Code == Code.Ldstr && instruction.Operand is string text)
                    names.Add(text);

                // Or the type as a generic argument, with no typeof: Find<X>(nameof(X.Y)).
                else if (instruction.Operand is MethodReference called)
                    types.AddRange(GenericArguments(called).SelectMany(a => a.NamedTypes()).Select(Resolve).OfType<TypeDefinition>());
            }

            Pair(types, names);
        }

        // Harmony splits the pair across attributes - typeof on the class, the name on a method - so a
        // type and all its members' attributes count as one place.
        foreach (var type in module.GetTypes())
        {
            List<TypeDefinition> types = [];
            List<string> names = [];

            foreach (var attribute in type.AttributeProviders().Where(p => p.HasCustomAttributes).SelectMany(p => p.CustomAttributes))
            {
                try
                {
                    var arguments = attribute.ConstructorArguments
                        .Concat(attribute.Properties.Select(p => p.Argument))
                        .Concat(attribute.Fields.Select(f => f.Argument));
                    foreach (var argument in arguments) CollectArgument(argument.Value, types, names);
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
            case TypeReference reference when Resolve(reference) is { } type:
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
    /// A const is inlined, so a type used only for one leaves no trace in the consumer. Public static
    /// classes declaring public consts are kept with them. A const on any other type that nothing
    /// else references is missed; the stub build then fails to compile, and --keep covers it.
    /// </summary>
    private void CollectConstantHolders()
    {
        foreach (var type in _targetAssemblies.SelectMany(a => a.MainModule.GetTypes()))
            if (type.IsAbstract && type.IsSealed && IsVisible(type) && type.Fields.Any(f => IsConstant(f) && f.IsPublic))
                AddType(type);
    }

    /// <summary>
    /// Lines of "Namespace.Type" or "Namespace.Type::Member" (nested types take + or /): the escape
    /// hatch for members reached by a name no scan can predict.
    /// </summary>
    private void ApplyKeepFile(string file)
    {
        foreach (var raw in File.ReadAllLines(file))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var split = line.Split("::", 2);
            var typeName = split[0].Trim().Replace('+', '/');
            var memberName = split.Length > 1 ? split[1].Trim() : null;

            // In every version that has it: the keep file names a type, not a release.
            var types = _targetAssemblies.Select(a => a.MainModule.GetType(typeName)).Where(t => t != null).ToList();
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
        if (type.IsNested) AddType(type.DeclaringType);
        AddType(type.BaseType);
        foreach (var implementation in type.Interfaces) AddType(implementation.InterfaceType);
        AddConstraints(type.GenericParameters);

        AddAttributeTypes(type);
        foreach (var implementation in type.Interfaces) AddAttributeTypes(implementation);

        // Values the consumer inlines: enum members and constants. Private ones too - a publicizer or
        // InternalsVisibleTo makes them usable, and once inlined nothing names them.
        foreach (var field in type.Fields)
            if (type.IsEnum || IsConstant(field))
                AddMember(field);

        // A struct's instance fields decide what it is - unmanaged or not, its size - private or not.
        if (type.IsValueType)
            foreach (var field in type.Fields.Where(f => !f.IsStatic))
                AddMember(field);

        // And its overrides: `"id: " + value` calls an overridden ToString directly and boxes otherwise,
        // while referencing only Object.ToString either way.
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

                // An event comes with both accessors: the compiler cannot read one with only `add`.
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
    /// Attributes are copied into the stub as they are, so their types must survive too. Only the
    /// constructor row is read, never the blob: parsing it would make the writer re-encode it.
    /// </summary>
    private void AddAttributeTypes(ICustomAttributeProvider? provider)
    {
        if (provider == null || !provider.HasCustomAttributes) return;

        foreach (var attribute in provider.CustomAttributes)
        {
            if (Resolve(attribute.AttributeType) == null) continue;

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

    /// <summary>
    /// C# takes default values and parameter names from the most derived override the receiver's
    /// type can see, while the call still references the base declaration. So an override in a kept
    /// type, of a kept member, is kept as well.
    /// </summary>
    private void AddOverridesIn(TypeDefinition type)
    {
        foreach (var method in type.Methods.Where(IsOverride).ToList())
            if (Overridden(method) is { } overridden && _surface.Members.Contains(overridden))
                AddMember(method);
    }

    /// <summary>An override - a covariant-return one included, which metadata makes a new slot.</summary>
    private static bool IsOverride(MethodDefinition method) =>
        method.IsVirtual && (!method.IsNewSlot || method.CustomAttributes.Any(a =>
            a.AttributeType.FullName == "System.Runtime.CompilerServices.PreserveBaseOverridesAttribute"));

    /// <summary>The virtual declaration an override overrides, if it is in a target base type.</summary>
    private MethodDefinition? Overridden(MethodDefinition method) =>
        IsOverride(method)
            ? BaseChain(method.DeclaringType).SelectMany(b => b.Methods).FirstOrDefault(b => b.IsVirtual && SameShape(method, b))
            : null;

    /// <summary>Base types up to the first one outside the target assemblies.</summary>
    private IEnumerable<TypeDefinition> BaseChain(TypeDefinition type)
    {
        for (var b = Resolve(type.BaseType); b != null; b = Resolve(b.BaseType))
            yield return b;
    }

    /// <summary>
    /// Name, arity and parameter types - except where the base's parameter is generic, since a
    /// generic base's type arguments are not substituted. Enough to tell overloads apart.
    /// </summary>
    private static bool SameShape(MethodDefinition a, MethodDefinition b) =>
        a.Name == b.Name &&
        a.GenericParameters.Count == b.GenericParameters.Count &&
        a.Parameters.Count == b.Parameters.Count &&
        a.Parameters.Zip(b.Parameters, (x, y) =>
            y.ParameterType.ContainsGenericParameter || x.ParameterType.FullName == y.ParameterType.FullName).All(same => same);

    /// <summary>
    /// A C# 14 extension member is called through its implementation - an ordinary static method -
    /// but bound through its declaration: a skeleton in a nested grouping type (&lt;G&gt;$...),
    /// tagged [ExtensionMarker] with the name of a marker type (&lt;M&gt;$...) that carries the
    /// receiver. Keeping an implementation keeps that chain.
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

    /// <summary>Adds every target type a signature type names. Null and non-target types are ignored.</summary>
    private void AddType(TypeReference? reference)
    {
        if (reference == null) return;

        foreach (var type in reference.NamedTypes().Select(Resolve))
            if (type != null && _surface.Types.Add(type))
                _typeQueue.Enqueue(type);
    }

    private void AddMember(IMemberDefinition? member)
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

    private void AddParameterlessConstructors(TypeDefinition type)
    {
        foreach (var constructor in type.Methods.Where(m => m.IsConstructor && !m.IsStatic && !m.HasParameters))
            AddMember(constructor);
    }

    /// <summary>
    /// Resolves a reference only when it points into a target assembly. Everything else - the BCL,
    /// the engine, packages - is left alone, so a missing dependency never becomes a failure.
    /// </summary>
    private TypeDefinition? Resolve(TypeReference? type)
    {
        if (type?.ScopeAssembly() is not { } assembly || !_targets.Contains(assembly)) return null;

        try
        {
            var definition = type.Resolve();
            return IsTarget(definition) ? definition : null;
        }
        catch (AssemblyResolutionException) { return null; }
    }

    /// <summary>
    /// By instance, not by name: a consumer project can itself build an assembly named like a
    /// target, and its types must not enter the surface.
    /// </summary>
    private bool IsTarget(TypeDefinition? type) => type != null && _targetAssemblies.Contains(type.Module.Assembly);

    /// <summary>A property or field by name, on the type or a base it inherits it from.</summary>
    private IEnumerable<IMemberDefinition> NamedMembersUpTheChain(TypeDefinition type, string name)
    {
        foreach (var t in BaseChain(type).Prepend(type))
        {
            var property = t.Properties.FirstOrDefault(p => p.Name == name);
            if (property != null) return new IMemberDefinition[] { property.SetMethod, property.GetMethod }.Where(m => m != null);

            var field = t.Fields.FirstOrDefault(f => f.Name == name);
            if (field != null) return [field];
        }

        return [];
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

    private static IEnumerable<MethodDefinition> MethodsWithBodies(ModuleDefinition module) =>
        module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody);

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

    private static bool IsVisible(MethodDefinition method) => method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly;
}
