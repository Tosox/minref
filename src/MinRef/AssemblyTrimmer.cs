using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Collections.Generic;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace MinRef
{
    /// <summary>
    /// Turns a real assembly into a usage-trimmed reference assembly: everything outside the surface is
    /// deleted, every remaining method body becomes `throw null`, and the rest of the metadata stays
    /// exactly as it was - attributes, constants, defaults, base types, access, the strong-name key.
    ///
    /// Nothing is re-expressed, so nothing can be expressed wrongly. The consumer's compiler reads the
    /// trimmed assembly the way it read the real one, minus what it never used.
    /// </summary>
    internal static class AssemblyTrimmer
    {
        /// <summary>Trims <paramref name="assembly"/> in place and writes it to <paramref name="path"/>.</summary>
        public static void Write(AssemblyDefinition assembly, Surface surface, string path)
        {
            var module = assembly.MainModule;

            LoadEverything(assembly);
            RemoveTypes(module.Types, surface);

            foreach (var type in module.GetTypes())
            {
                if (type.Name == "<Module>") StripModuleType(type);
                else TrimType(type, surface);
            }

            RemoveDanglingAttributes(module, surface);
            TrimForwarders(module, surface);
            MarkAsReferenceAssembly(assembly);

            // Nothing the consumer compiles against: resources may be the original's assets, and there is
            // no code left to start or to sign.
            module.Resources.Clear();
            module.EntryPoint = null;
            module.Kind = ModuleKind.Dll;   // a host program's stub (KeePass.exe) is a library like any other
            module.Attributes &= ~ModuleAttributes.StrongNameSigned;

            // A mixed-mode (C++/CLI) original has no native code left either: <Module> is empty and every
            // kept body is IL. Saying so is what lets Cecil write it at all.
            module.Attributes |= ModuleAttributes.ILOnly;

            // DeterministicMvid: the same surface gives the same bytes, so regenerating changes nothing - in
            // git, nor in the write time MSBuild sees.
            using (var bytes = new MemoryStream())
            {
                assembly.Write(bytes, new WriterParameters { DeterministicMvid = true });
                RepositoryFiles.WriteIfChanged(path, bytes.ToArray());
            }
        }

        /// <summary>
        /// A readable listing of what the trimmed assembly keeps - committed beside it, so a change in
        /// what the consumers use shows up as a plain diff in review.
        /// </summary>
        public static string Listing(AssemblyDefinition assembly)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"// {assembly.Name.Name} {assembly.Name.Version} - what MinRef kept for the consumers. Generated; do not edit.");
            sb.AppendLine($"// Not under MinRef's GPL (its LICENSE-EXCEPTION.txt); what is kept of {assembly.Name.Name} stays under its owner's terms.");

            foreach (var type in assembly.MainModule.GetTypes().Where(t => t.Name != "<Module>").OrderBy(t => t.FullName, System.StringComparer.Ordinal))
            {
                sb.AppendLine();
                sb.AppendLine(Header(type));

                var members = type.Fields.Select(f => "  field    " + f.FullName)
                    .Concat(type.Properties.Select(p => "  property " + p.FullName))
                    .Concat(type.Events.Select(e => "  event    " + e.FullName))
                    .Concat(type.Methods.Where(m => !m.IsGetter && !m.IsSetter && !m.IsAddOn && !m.IsRemoveOn)
                                        .Select(m => "  method   " + m.FullName));

                foreach (var line in members.OrderBy(l => l, System.StringComparer.Ordinal))
                    sb.AppendLine(line);
            }

            if (assembly.MainModule.HasExportedTypes)
            {
                sb.AppendLine();
                sb.AppendLine("forwarded");
                foreach (var exported in assembly.MainModule.ExportedTypes.OrderBy(e => e.FullName, System.StringComparer.Ordinal))
                    sb.AppendLine($"  {exported.FullName} -> {exported.Scope?.Name}");
            }

            return sb.ToString();
        }

        // ----- loading -----

        /// <summary>
        /// Cecil reads metadata lazily, from the original tables - which stop matching the moment a type
        /// loses members (a getter asked IsGetter afterwards threw). So everything trimming and writing
        /// will touch is read up front, while the metadata is still whole. Bodies are not: they are replaced.
        /// </summary>
        private static void LoadEverything(AssemblyDefinition assembly)
        {
            var module = assembly.MainModule;
            Touch(assembly.CustomAttributes, assembly.SecurityDeclarations, module.CustomAttributes,
                  module.Resources, module.ModuleReferences, module.ExportedTypes);

            foreach (var type in module.GetTypes())
            {
                Touch(type.SecurityDeclarations, type.NestedTypes);

                foreach (var provider in type.AttributeProviders())
                    Touch(provider.CustomAttributes);

                foreach (var parameter in type.GenericParameters) Touch(parameter.Constraints);

                foreach (var field in type.Fields)
                {
                    Touch(field.Constant, field.InitialValue, field.MarshalInfo);
                }

                foreach (var property in type.Properties)
                {
                    Touch(property.Constant, property.GetMethod, property.SetMethod, property.OtherMethods);
                }

                foreach (var @event in type.Events)
                {
                    Touch(@event.AddMethod, @event.RemoveMethod, @event.InvokeMethod, @event.OtherMethods);
                }

                foreach (var method in type.Methods)
                {
                    Touch(method.SemanticsAttributes, method.Overrides, method.PInvokeInfo, method.SecurityDeclarations,
                          method.MethodReturnType.MarshalInfo);

                    foreach (var parameter in method.Parameters) Touch(parameter.Constant, parameter.MarshalInfo);
                    foreach (var parameter in method.GenericParameters) Touch(parameter.Constraints);
                }
            }
        }

        /// <summary>Reading a property is what makes Cecil load it; the values themselves are not needed.</summary>
        private static void Touch(params object[] loaded) { }

        // ----- types -----

        /// <summary>Removes every type outside the surface, nested ones included.</summary>
        private static void RemoveTypes(Collection<TypeDefinition> types, Surface surface)
        {
            foreach (var type in types.ToList())
            {
                if (type.Name != "<Module>" && !surface.Types.Contains(type))
                {
                    types.Remove(type);
                    continue;
                }

                RemoveTypes(type.NestedTypes, surface);
            }
        }

        /// <summary>The module's global type stays (metadata needs it), empty.</summary>
        private static void StripModuleType(TypeDefinition type)
        {
            type.Methods.Clear();
            type.Fields.Clear();
            type.Properties.Clear();
            type.Events.Clear();
        }

        private static void TrimType(TypeDefinition type, Surface surface)
        {
            // Members first, then whatever is built from them: properties and events stay while one of
            // their accessors does.
            Keep(type.Methods, surface);
            Keep(type.Fields, surface);

            foreach (var property in type.Properties.ToList())
            {
                if (property.GetMethod != null && !surface.Members.Contains(property.GetMethod)) property.GetMethod = null;
                if (property.SetMethod != null && !surface.Members.Contains(property.SetMethod)) property.SetMethod = null;
                Keep(property.OtherMethods, surface);

                if (property.GetMethod == null && property.SetMethod == null) type.Properties.Remove(property);
            }

            foreach (var @event in type.Events.ToList())
            {
                if (@event.AddMethod != null && !surface.Members.Contains(@event.AddMethod)) @event.AddMethod = null;
                if (@event.RemoveMethod != null && !surface.Members.Contains(@event.RemoveMethod)) @event.RemoveMethod = null;
                if (@event.InvokeMethod != null && !surface.Members.Contains(@event.InvokeMethod)) @event.InvokeMethod = null;
                Keep(@event.OtherMethods, surface);

                if (@event.AddMethod == null && @event.RemoveMethod == null) type.Events.Remove(@event);
            }

            foreach (var method in type.Methods)
            {
                // An explicit override (.override) of a method that was trimmed would point at nothing.
                foreach (var target in method.Overrides.ToList())
                    if (target is MethodDefinition overridden && !surface.Members.Contains(overridden))
                        method.Overrides.Remove(target);

                if (method.IsNative || method.IsUnmanaged) MakeManaged(method);
                if (method.HasBody) ReplaceBody(method);
            }
        }

        /// <summary>A C++/CLI method compiled to native code: it becomes IL, so it can get the same `throw null`.</summary>
        private static void MakeManaged(MethodDefinition method)
        {
            method.IsNative = false;
            method.IsUnmanaged = false;
            method.IsIL = true;
            method.IsManaged = true;
        }

        private static void Keep<T>(Collection<T> members, Surface surface) where T : IMemberDefinition
        {
            foreach (var member in members.ToList())
                if (!surface.Members.Contains(member))
                    members.Remove(member);
        }

        /// <summary>`throw null`: what Roslyn itself writes into reference assemblies. Nothing here ever runs.</summary>
        private static void ReplaceBody(MethodDefinition method)
        {
            var body = new MethodBody(method);

            var il = body.GetILProcessor();
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Throw);

            method.Body = body;
        }

        // ----- forwarders -----

        /// <summary>
        /// A type forwarder stays when it leads to a kept type. A facade is how older code still names a
        /// type - Unity's UnityEngine.dll forwards everything to its modules, and DOTween, built against the
        /// old monolith, declares DOKill(this [UnityEngine]Component): it compiles only through UnityEngine.
        /// A forwarder to a trimmed type can serve nothing.
        /// </summary>
        public static bool ForwardsToKept(ExportedType exported, Surface surface) =>
            Destination(exported) is TypeDefinition type && surface.Types.Contains(type);

        /// <summary>
        /// Only forwarders to trimmed target types go. One leading outside the targets - a polyfill
        /// forwarding into the BCL - leads to something never trimmed, and one that cannot be resolved is
        /// left as it was.
        /// </summary>
        private static void TrimForwarders(ModuleDefinition module, Surface surface)
        {
            foreach (var exported in module.ExportedTypes.ToList())
            {
                var type = Destination(exported);
                if (type != null && surface.Targets.Contains(type.Module.Assembly.Name.Name) && !surface.Types.Contains(type))
                    module.ExportedTypes.Remove(exported);
            }
        }

        private static TypeDefinition Destination(ExportedType exported)
        {
            try { return exported.Resolve(); }
            catch (AssemblyResolutionException) { return null; }
        }

        // ----- attributes -----

        /// <summary>
        /// The surface keeps the attribute types the kept items use, so this should find nothing - it is
        /// the guard that an attribute whose constructor was trimmed can never reach the writer.
        /// </summary>
        private static void RemoveDanglingAttributes(ModuleDefinition module, Surface surface)
        {
            var providers = new ICustomAttributeProvider[] { module.Assembly, module }
                .Concat(module.GetTypes().SelectMany(t => t.AttributeProviders()));

            foreach (var provider in providers.Where(p => p.HasCustomAttributes))
                foreach (var attribute in provider.CustomAttributes.ToList())
                    if (attribute.Constructor is MethodDefinition constructor && !surface.Members.Contains(constructor))
                        provider.CustomAttributes.Remove(attribute);
        }

        /// <summary>
        /// [ReferenceAssembly]: a runtime refuses to load it, so a trimmed stub that slips into a build's
        /// output fails loudly instead of throwing NullReferenceExceptions.
        /// </summary>
        private static void MarkAsReferenceAssembly(AssemblyDefinition assembly)
        {
            const string Namespace = "System.Runtime.CompilerServices";
            const string Name = "ReferenceAssemblyAttribute";
            if (assembly.CustomAttributes.Any(a => a.AttributeType.Namespace == Namespace && a.AttributeType.Name == Name)) return;

            var module = assembly.MainModule;
            var type = new TypeReference(Namespace, Name, module, module.TypeSystem.CoreLibrary);
            var constructor = new MethodReference(".ctor", module.TypeSystem.Void, type) { HasThis = true };

            assembly.CustomAttributes.Add(new CustomAttribute(module.ImportReference(constructor)));
        }

        // ----- listing -----

        private static string Header(TypeDefinition type)
        {
            var kind = type.IsInterface ? "interface"
                     : type.IsEnum ? "enum"
                     : type.IsValueType ? "struct"
                     : "class";

            var bases = new List<string>();
            if (type.BaseType != null && !type.IsEnum && !type.IsValueType) bases.Add(type.BaseType.FullName);
            bases.AddRange(type.Interfaces.Select(i => i.InterfaceType.FullName));

            return $"{kind} {type.FullName}" + (bases.Count > 0 ? " : " + string.Join(", ", bases) : "");
        }
    }
}
