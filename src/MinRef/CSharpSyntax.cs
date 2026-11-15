using Mono.Cecil;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace MinRef
{
    /// <summary>How a piece of metadata is spelled in C#: names, literals, constraints and modifiers.</summary>
    internal static class CSharpSyntax
    {
        private static readonly string[] Keywords =
        {
            "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
            "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
            "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
            "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
            "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
            "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
            "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true",
            "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual",
            "void", "volatile", "while"
        };

        // ----- attributes -----

        /// <summary>
        /// Attributes that change how a consumer compiles - not documentation. AttributeUsage decides
        /// whether [Tag] may repeat; Caller* fill in arguments at the call site; the rest steer overload
        /// resolution, string interpolation, collection expressions and the like.
        /// </summary>
        public static readonly HashSet<string> KeptAttributes = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.AttributeUsageAttribute",
            "System.FlagsAttribute",
            "System.ObsoleteAttribute",
            "System.Runtime.CompilerServices.CallerMemberNameAttribute",
            "System.Runtime.CompilerServices.CallerFilePathAttribute",
            "System.Runtime.CompilerServices.CallerLineNumberAttribute",
            "System.Runtime.CompilerServices.CallerArgumentExpressionAttribute",
            "System.Runtime.CompilerServices.OverloadResolutionPriorityAttribute",
            "System.Runtime.CompilerServices.InterpolatedStringHandlerAttribute",
            "System.Runtime.CompilerServices.InterpolatedStringHandlerArgumentAttribute",
            "System.Runtime.CompilerServices.CollectionBuilderAttribute",
            "System.Runtime.CompilerServices.AsyncMethodBuilderAttribute",
            "System.Runtime.CompilerServices.InlineArrayAttribute",
            "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute",
            "System.Diagnostics.CodeAnalysis.UnscopedRefAttribute",
            "System.Diagnostics.CodeAnalysis.ExperimentalAttribute",
        };


        // ----- modifiers -----

        /// <summary>Null for anything a consumer outside the assembly cannot see, which is then not emitted.</summary>
        public static string Access(MethodDefinition m) => Access(m.IsPublic, m.IsFamily, m.IsFamilyOrAssembly);

        public static string Access(FieldDefinition f) => Access(f.IsPublic, f.IsFamily, f.IsFamilyOrAssembly);

        private static string Access(bool isPublic, bool isFamily, bool isFamilyOrAssembly) =>
            isPublic ? "public" : isFamily ? "protected" : isFamilyOrAssembly ? "protected internal" : null;

        /// <summary>A struct can declare none of these, whatever the metadata says about its interface slots.</summary>
        public static string Inheritance(MethodDefinition m)
        {
            if (m.IsStatic) return " static";
            if (m.DeclaringType.IsValueType) return "";
            if (m.IsAbstract) return " abstract";
            if (!m.IsVirtual) return "";

            // A covariant return override is a new slot in metadata, marked [PreserveBaseOverrides].
            if (m.CustomAttributes.Any(a => a.AttributeType.FullName == "System.Runtime.CompilerServices.PreserveBaseOverridesAttribute"))
                return m.IsFinal ? " sealed override" : " override";

            // virtual+final+newslot is how C# compiles an ordinary method that implicitly implements an
            // interface member - non-virtual in C#. Written as `virtual`, `x?.M()` compiles to callvirt
            // instead of call, which verify caught in a real consumer. virtual+final alone is sealed override.
            if (m.IsFinal) return m.IsNewSlot ? "" : " sealed override";
            return m.IsNewSlot ? " virtual" : " override";
        }

        // ----- operators -----

        private static readonly Dictionary<string, string> Operators = new Dictionary<string, string>
        {
            ["op_Addition"] = "+", ["op_Subtraction"] = "-", ["op_Multiply"] = "*", ["op_Division"] = "/",
            ["op_Modulus"] = "%", ["op_BitwiseAnd"] = "&", ["op_BitwiseOr"] = "|", ["op_ExclusiveOr"] = "^",
            ["op_LeftShift"] = "<<", ["op_RightShift"] = ">>", ["op_Equality"] = "==", ["op_Inequality"] = "!=",
            ["op_LessThan"] = "<", ["op_GreaterThan"] = ">", ["op_LessThanOrEqual"] = "<=", ["op_GreaterThanOrEqual"] = ">=",
            ["op_UnaryNegation"] = "-", ["op_UnaryPlus"] = "+", ["op_LogicalNot"] = "!", ["op_OnesComplement"] = "~",
            ["op_Increment"] = "++", ["op_Decrement"] = "--", ["op_True"] = "true", ["op_False"] = "false",
            ["op_UnsignedRightShift"] = ">>>",
            ["op_CheckedAddition"] = "checked +", ["op_CheckedSubtraction"] = "checked -", ["op_CheckedMultiply"] = "checked *",
            ["op_CheckedDivision"] = "checked /", ["op_CheckedUnaryNegation"] = "checked -",
            ["op_CheckedIncrement"] = "checked ++", ["op_CheckedDecrement"] = "checked --",
        };

        /// <summary>implicit, explicit, or checked explicit (C# 11) for a conversion's metadata name; else null.</summary>
        public static string Conversion(string name) =>
            name == "op_Implicit" ? "implicit" : name == "op_Explicit" ? "explicit" : name == "op_CheckedExplicit" ? "explicit" : null;

        private static readonly Dictionary<string, string> CompoundOperators = new Dictionary<string, string>
        {
            ["op_AdditionAssignment"] = "+=", ["op_SubtractionAssignment"] = "-=", ["op_MultiplicationAssignment"] = "*=",
            ["op_DivisionAssignment"] = "/=", ["op_ModulusAssignment"] = "%=", ["op_BitwiseAndAssignment"] = "&=",
            ["op_BitwiseOrAssignment"] = "|=", ["op_ExclusiveOrAssignment"] = "^=", ["op_LeftShiftAssignment"] = "<<=",
            ["op_RightShiftAssignment"] = ">>=", ["op_UnsignedRightShiftAssignment"] = ">>>=",
            ["op_IncrementAssignment"] = "++", ["op_DecrementAssignment"] = "--",
            ["op_CheckedAdditionAssignment"] = "checked +=", ["op_CheckedSubtractionAssignment"] = "checked -=",
            ["op_CheckedMultiplicationAssignment"] = "checked *=", ["op_CheckedDivisionAssignment"] = "checked /=",
            ["op_CheckedIncrementAssignment"] = "checked ++", ["op_CheckedDecrementAssignment"] = "checked --",
        };

        /// <summary>User-defined compound assignment (C# 14): instance operators like `void operator +=(int)`.</summary>
        public static string CompoundOperator(string name) => CompoundOperators.TryGetValue(name, out var token) ? token : null;

        /// <summary>The C# token for an operator method's metadata name, or null if it is not one.</summary>
        public static string Operator(string name) => Operators.TryGetValue(name, out var token) ? token : null;

        /// <summary>C# only accepts these declared in pairs (CS0216), so one half drags in the other.</summary>
        public static readonly Dictionary<string, string> PairedOperators = new Dictionary<string, string>
        {
            ["op_Equality"] = "op_Inequality", ["op_Inequality"] = "op_Equality",
            ["op_LessThan"] = "op_GreaterThan", ["op_GreaterThan"] = "op_LessThan",
            ["op_LessThanOrEqual"] = "op_GreaterThanOrEqual", ["op_GreaterThanOrEqual"] = "op_LessThanOrEqual",
            ["op_True"] = "op_False", ["op_False"] = "op_True",
            // A checked operator needs its unchecked twin (CS9025).
            ["op_CheckedAddition"] = "op_Addition", ["op_CheckedSubtraction"] = "op_Subtraction",
            ["op_CheckedMultiply"] = "op_Multiply", ["op_CheckedDivision"] = "op_Division",
            ["op_CheckedUnaryNegation"] = "op_UnaryNegation", ["op_CheckedIncrement"] = "op_Increment",
            ["op_CheckedDecrement"] = "op_Decrement", ["op_CheckedExplicit"] = "op_Explicit",
        };

        // ----- names -----

        public static string Bare(string name)
        {
            var tick = name.IndexOf('`');
            return tick < 0 ? name : name.Substring(0, tick);
        }

        public static string Escape(string name) =>
            Array.IndexOf(Keywords, name) >= 0 ? "@" + name : name;

        /// <summary>
        /// Metadata gives a nested type every generic parameter of the types around it as well as its own;
        /// C# declares each on the type that introduced it. A type's own parameters are the trailing ones.
        /// </summary>
        public static IList<GenericParameter> OwnGenericParameters(TypeDefinition t) =>
            t.IsNested ? t.GenericParameters.Skip(t.DeclaringType.GenericParameters.Count).ToList() : t.GenericParameters;

        /// <summary>With variance: metadata only allows it where C# does (interface and delegate parameters).</summary>
        public static string GenericParameters(IList<GenericParameter> parameters) =>
            parameters.Count == 0 ? "" : "<" + string.Join(", ", parameters.Select(g =>
                (g.IsCovariant ? "out " : g.IsContravariant ? "in " : "") + g.Name)) + ">";

        public static string Constraints(IList<GenericParameter> parameters)
        {
            var sb = new StringBuilder();

            foreach (var g in parameters)
            {
                var constraints = new List<string>();
                // `unmanaged` is struct plus a ValueType constraint carrying modreq(UnmanagedType).
                var unmanaged = g.Constraints.Any(c => c.ConstraintType is RequiredModifierType m &&
                                                       m.ModifierType.FullName == "System.Runtime.InteropServices.UnmanagedType");
                if (g.HasReferenceTypeConstraint) constraints.Add("class");
                if (g.HasNotNullableValueTypeConstraint) constraints.Add(unmanaged ? "unmanaged" : "struct");

                foreach (var c in g.Constraints)
                {
                    // Implied by struct, or meaningless as a constraint.
                    var type = c.ConstraintType is IModifierType modified ? modified.ElementType : c.ConstraintType;
                    var full = type.FullName;
                    if (full == "System.ValueType" || full == "System.Enum" || full == "System.Object") continue;
                    constraints.Add(TypeName(type));
                }

                if (g.HasDefaultConstructorConstraint && !g.HasNotNullableValueTypeConstraint) constraints.Add("new()");

                // allows ref struct (C# 13) is GenericParameterAttributes.AllowByRefLike, which Cecil 0.11 has no name for.
                if (((int)g.Attributes & 0x20) != 0) constraints.Add("allows ref struct");
                if (constraints.Count > 0) sb.Append($" where {g.Name} : {string.Join(", ", constraints)}");
            }

            return sb.ToString();
        }

        public static string TypeName(TypeReference t) => TypeName(t, (Decorations)null);

        public static string TypeName(TypeReference t, Queue<string> tupleNames) =>
            TypeName(t, tupleNames == null ? null : new Decorations { TupleNames = tupleNames });

        /// <summary>
        /// What a signature's attributes say that its types do not: tuple element names (the names exist
        /// only in [TupleElementNames] - without them a consumer's t.Count does not compile), and which
        /// IntPtrs are nint ([NativeInteger] - distinct types for C# 9 and 10 consumers).
        /// </summary>
        public sealed class Decorations
        {
            /// <summary>A tuple's own element names, then those of tuples nested inside it: the compiler's order.</summary>
            public Queue<string> TupleNames;

            /// <summary>One flag per IntPtr/UIntPtr in order; null with <see cref="AllNative"/> unset means none.</summary>
            public Queue<bool> NativeIntegers;
            public bool AllNative;

            public bool NextIsNative() =>
                AllNative || (NativeIntegers != null && NativeIntegers.Count > 0 && NativeIntegers.Dequeue());

            /// <summary>
            /// [Dynamic]'s flags: one per type node in pre-order - arrays, pointers, by-refs, modifiers,
            /// generic instances and each of their arguments - true where object is dynamic.
            /// </summary>
            public Queue<bool> DynamicFlags;

            public bool NextIsDynamic() => DynamicFlags != null && DynamicFlags.Count > 0 && DynamicFlags.Dequeue();
        }

        public static string TypeName(TypeReference t, Decorations decorations)
        {
            var tupleNames = decorations?.TupleNames;
            var dynamic = decorations != null && decorations.NextIsDynamic();
            switch (t)
            {
                case ArrayType array:
                {
                    // int[,,][] is a rank-3 array of int[]: C# lists the ranks outermost first.
                    var ranks = new StringBuilder();
                    TypeReference element = array;
                    while (element is ArrayType a)
                    {
                        if (element != array) decorations?.NextIsDynamic();   // each nested level is a node of its own
                        ranks.Append('[').Append(new string(',', a.Rank - 1)).Append(']');
                        element = a.ElementType;
                    }
                    return TypeName(element, decorations) + ranks;
                }
                case ByReferenceType byRef:
                    return "ref " + TypeName(byRef.ElementType, decorations);
                case PointerType pointer:
                    return TypeName(pointer.ElementType, decorations) + "*";
                case FunctionPointerType function:
                    return FunctionPointer(function, decorations);
                case GenericParameter generic:
                    return generic.Name;
                case IModifierType modified:   // modreq/modopt (in, ref readonly, volatile) have no spelling of their own
                    return TypeName(modified.ElementType, decorations);
                case GenericInstanceType instance when IsTuple(instance):
                {
                    var names = Enumerable.Range(0, instance.GenericArguments.Count)
                        .Select(_ => tupleNames != null && tupleNames.Count > 0 ? tupleNames.Dequeue() : null).ToList();
                    var elements = instance.GenericArguments.Select(a => TypeName(a, decorations)).ToList();
                    return "(" + string.Join(", ", elements.Select((e, i) => names[i] == null ? e : e + " " + names[i])) + ")";
                }
                case GenericInstanceType instance:
                    return Qualified(instance.ElementType, instance.GenericArguments.Select(a => TypeName(a, decorations)).ToList());
            }

            if (dynamic && t.FullName == "System.Object") return "dynamic";
            if ((t.FullName == "System.IntPtr" || t.FullName == "System.UIntPtr") && decorations != null && decorations.NextIsNative())
                return t.FullName == "System.IntPtr" ? "nint" : "nuint";

            return t.FullName switch
            {
                "System.Void" => "void",
                "System.Object" => "object",
                "System.String" => "string",
                "System.Boolean" => "bool",
                "System.Int32" => "int",
                "System.UInt32" => "uint",
                "System.Int64" => "long",
                "System.UInt64" => "ulong",
                "System.Int16" => "short",
                "System.UInt16" => "ushort",
                "System.Byte" => "byte",
                "System.SByte" => "sbyte",
                "System.Single" => "float",
                "System.Double" => "double",
                "System.Char" => "char",
                "System.Decimal" => "decimal",
                _ => Qualified(t, Array.Empty<string>()),
            };
        }

        /// <summary>
        /// A generic instance carries one flat argument list for the whole nesting chain, outermost first:
        /// Outer`1/Inner`2 takes three and is spelled Outer&lt;A&gt;.Inner&lt;B, C&gt;. Each level takes as
        /// many as its `N suffix says.
        /// </summary>
        private static string Qualified(TypeReference t, IList<string> arguments)
        {
            var arity = Math.Min(Arity(t.Name), arguments.Count);
            var outer = arguments.Count - arity;
            var name = Bare(t.Name) + (arity > 0 ? "<" + string.Join(", ", arguments.Skip(outer)) + ">" : "");

            if (t.IsNested) return Qualified(t.DeclaringType, arguments.Take(outer).ToList()) + "." + name;

            // global::, because any namespace may hold a type that shadows one: Unity has a class named
            // UnityEngine.Rendering.VirtualTexturing.System, so System.IDisposable inside it does not bind.
            return "global::" + (t.Namespace.Length == 0 ? name : t.Namespace + "." + name);
        }

        /// <summary>delegate*&lt;int, string, void&gt;, or delegate* unmanaged[Cdecl]&lt;...&gt; for a native calling convention.</summary>
        private static string FunctionPointer(FunctionPointerType function, Decorations decorations)
        {
            var convention = (int)function.CallingConvention switch
            {
                0 => "",
                1 => " unmanaged[Cdecl]",
                2 => " unmanaged[Stdcall]",
                3 => " unmanaged[Thiscall]",
                4 => " unmanaged[Fastcall]",
                _ => " unmanaged",
            };
            var parts = function.Parameters.Select(p => TypeName(p.ParameterType, decorations))
                .Concat(new[] { TypeName(function.ReturnType, decorations) });
            return $"delegate*{convention}<{string.Join(", ", parts)}>";
        }

        /// <summary>ValueTuple`2 to `7 - the ones tuple syntax spells directly (one element has no syntax; eight nests).</summary>
        private static bool IsTuple(GenericInstanceType t) =>
            t.ElementType.Namespace == "System" && t.ElementType.Name.StartsWith("ValueTuple`", StringComparison.Ordinal) &&
            t.GenericArguments.Count >= 2 && t.GenericArguments.Count <= 7;

        /// <summary>An open generic for typeof: Outer&lt;&gt;.Inner&lt;,&gt;.</summary>
        public static string OpenTypeName(TypeReference t)
        {
            var arity = Arity(t.Name);
            var name = Bare(t.Name) + (arity > 0 ? "<" + new string(',', arity - 1) + ">" : "");
            if (t.IsNested) return OpenTypeName(t.DeclaringType) + "." + name;
            return "global::" + (t.Namespace.Length == 0 ? name : t.Namespace + "." + name);
        }

        private static int Arity(string name)
        {
            var tick = name.IndexOf('`');
            return tick >= 0 && int.TryParse(name.Substring(tick + 1), out var arity) ? arity : 0;
        }

        // ----- literals -----

        public static string Literal(object constant, TypeReference type)
        {
            if (constant == null) return $"default({TypeName(type)})";

            // A nullable default is written as its underlying value - a cast to T? is not a constant.
            if (type is GenericInstanceType nullable && nullable.ElementType.FullName == "System.Nullable`1")
                type = nullable.GenericArguments[0];

            // Metadata stores an enum default as its underlying primitive. Cast it back, and parenthesise
            // the value: (E)-1 parses as a subtraction.
            var literal = Literal(constant);
            return constant.GetType().FullName == type.FullName ? literal : $"({TypeName(type)})({literal})";
        }

        private static string Literal(object constant)
        {
            return constant switch
            {
                string s => "\"" + string.Concat(s.Select(EscapeInString)) + "\"",
                bool b => b ? "true" : "false",
                char c => "'\\u" + ((int)c).ToString("x4") + "'",
                float f => float.IsNaN(f) ? "float.NaN"
                                         : float.IsPositiveInfinity(f) ? "float.PositiveInfinity"
                                         : float.IsNegativeInfinity(f) ? "float.NegativeInfinity"
                                         : f.ToString("R", CultureInfo.InvariantCulture) + "f",
                double d => double.IsNaN(d) ? "double.NaN"
                                         : double.IsPositiveInfinity(d) ? "double.PositiveInfinity"
                                         : double.IsNegativeInfinity(d) ? "double.NegativeInfinity"
                                         : d.ToString("R", CultureInfo.InvariantCulture) + "d",
                decimal m => m.ToString(CultureInfo.InvariantCulture) + "m",
                _ => Convert.ToString(constant, CultureInfo.InvariantCulture),
            };
        }

        /// <summary>
        /// A decimal constant is not a metadata constant: the compiler stores it as [DecimalConstant(scale,
        /// sign, hi, mid, lo)] on a static readonly field, or on a parameter for its default.
        /// </summary>
        public static decimal? DecimalConstant(ICustomAttributeProvider provider)
        {
            var attribute = provider.CustomAttributes.FirstOrDefault(a =>
                a.AttributeType.FullName == "System.Runtime.CompilerServices.DecimalConstantAttribute");
            if (attribute == null || attribute.ConstructorArguments.Count != 5) return null;
            var v = attribute.ConstructorArguments.Select(a => Convert.ToInt64(a.Value, CultureInfo.InvariantCulture)).ToList();
            return new decimal((int)(uint)v[4], (int)(uint)v[3], (int)(uint)v[2], v[1] != 0, (byte)v[0]);
        }

        /// <summary>
        /// Everything outside printable ASCII is escaped: a raw control character breaks the literal, and so
        /// does U+2028, which C# reads as a line break without counting it as a control character.
        /// </summary>
        private static string EscapeInString(char c) =>
            c == '\\' ? "\\\\" : c == '"' ? "\\\"" : c < ' ' || c > '~' ? "\\u" + ((int)c).ToString("x4") : c.ToString();
    }
}
