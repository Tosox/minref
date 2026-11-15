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
            if (m.IsVirtual) return m.IsNewSlot ? " virtual" : " override";
            return "";
        }

        // ----- operators -----

        private static readonly Dictionary<string, string> Operators = new Dictionary<string, string>
        {
            ["op_Addition"] = "+", ["op_Subtraction"] = "-", ["op_Multiply"] = "*", ["op_Division"] = "/",
            ["op_Modulus"] = "%", ["op_BitwiseAnd"] = "&", ["op_BitwiseOr"] = "|", ["op_ExclusiveOr"] = "^",
            ["op_LeftShift"] = "<<", ["op_RightShift"] = ">>", ["op_Equality"] = "==", ["op_Inequality"] = "!=",
            ["op_LessThan"] = "<", ["op_GreaterThan"] = ">", ["op_LessThanOrEqual"] = "<=", ["op_GreaterThanOrEqual"] = ">=",
            ["op_UnaryNegation"] = "-", ["op_UnaryPlus"] = "+", ["op_LogicalNot"] = "!", ["op_OnesComplement"] = "~",
            ["op_Increment"] = "++", ["op_Decrement"] = "--", ["op_True"] = "true", ["op_False"] = "false"
        };

        /// <summary>The C# token for an operator method's metadata name, or null if it is not one.</summary>
        public static string Operator(string name) => Operators.TryGetValue(name, out var token) ? token : null;

        /// <summary>C# only accepts these declared in pairs (CS0216), so one half drags in the other.</summary>
        public static readonly Dictionary<string, string> PairedOperators = new Dictionary<string, string>
        {
            ["op_Equality"] = "op_Inequality", ["op_Inequality"] = "op_Equality",
            ["op_LessThan"] = "op_GreaterThan", ["op_GreaterThan"] = "op_LessThan",
            ["op_LessThanOrEqual"] = "op_GreaterThanOrEqual", ["op_GreaterThanOrEqual"] = "op_LessThanOrEqual",
            ["op_True"] = "op_False", ["op_False"] = "op_True"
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

        public static string GenericParameters(IList<GenericParameter> parameters) =>
            parameters.Count == 0 ? "" : "<" + string.Join(", ", parameters.Select(g => g.Name)) + ">";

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
                if (constraints.Count > 0) sb.Append($" where {g.Name} : {string.Join(", ", constraints)}");
            }

            return sb.ToString();
        }

        public static string TypeName(TypeReference t)
        {
            switch (t)
            {
                case ArrayType array:
                    return TypeName(array.ElementType) + "[" + new string(',', array.Rank - 1) + "]";
                case ByReferenceType byRef:
                    return "ref " + TypeName(byRef.ElementType);
                case GenericParameter generic:
                    return generic.Name;
                case IModifierType modified:   // modreq/modopt (in, ref readonly, volatile) have no spelling of their own
                    return TypeName(modified.ElementType);
                case GenericInstanceType instance:
                    return Qualified(instance.ElementType, instance.GenericArguments.Select(TypeName).ToList());
            }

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
                _ => Convert.ToString(constant, CultureInfo.InvariantCulture),
            };
        }

        /// <summary>A raw newline or control character in a const string would break the literal.</summary>
        private static string EscapeInString(char c) =>
            c == '\\' ? "\\\\" : c == '"' ? "\\\"" : char.IsControl(c) ? "\\u" + ((int)c).ToString("x4") : c.ToString();
    }
}
