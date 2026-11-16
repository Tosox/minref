using Mono.Cecil;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Resources;
using System.Text;

namespace MinRef
{
    /// <summary>
    /// What a WPF project's XAML uses. XAML compiles to BAML, a resource inside the assembly, so a control
    /// used only in markup - `&lt;fancy:Gauge Value="42" /&gt;` - leaves nothing in the IL: init reported
    /// "nothing to stub", and a project using it alongside code would fail in the markup compiler. Two
    /// BAML records name everything a stub must keep: TypeInfo (a type's full name) and AttributeInfo (a
    /// member name, and the type that declares it).
    ///
    /// Found by scanning rather than by parsing every one of BAML's record kinds: each record found must
    /// agree with its own size prefix, and a name only counts when it exists in a target assembly - so a
    /// false match can only keep a little more.
    /// </summary>
    internal static class Baml
    {
        private const byte TypeInfo = 0x1D;        // size, type id (u16), assembly id (u16), name
        private const byte AttributeInfo = 0x1F;   // size, member id (u16), owner type id (u16), usage (u8), name

        /// <summary>Each type the module's XAML names, by full name, with the members it names on it.</summary>
        public static Dictionary<string, HashSet<string>> Uses(ModuleDefinition module)
        {
            var uses = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            foreach (var (_, baml) in Streams(module))
            {
                var types = new Dictionary<ushort, string>();
                var members = new List<(ushort Owner, string Name)>();

                for (var at = 0; at < baml.Length; at++)
                {
                    if (baml[at] == TypeInfo && Record(baml, at, 4, out var fields, out var name))
                        types[BitConverter.ToUInt16(baml, fields)] = name;
                    else if (baml[at] == AttributeInfo && Record(baml, at, 5, out fields, out name))
                        members.Add((BitConverter.ToUInt16(baml, fields + 2), name));
                }

                foreach (var type in types.Values) Named(uses, type);
                foreach (var (owner, name) in members)
                    if (types.TryGetValue(owner, out var type)) Named(uses, type).Add(name);
            }

            return uses;
        }

        private static HashSet<string> Named(Dictionary<string, HashSet<string>> uses, string type)
        {
            if (!uses.TryGetValue(type, out var members)) uses[type] = members = new HashSet<string>(StringComparer.Ordinal);
            return members;
        }

        /// <summary>
        /// A record at <paramref name="at"/>: the type byte, a 7-bit size counting everything after the type
        /// byte, <paramref name="fixedSize"/> bytes of fields, then a 7-bit-length UTF-8 name. True only when
        /// the size agrees and the name is printable.
        /// </summary>
        private static bool Record(byte[] baml, int at, int fixedSize, out int fields, out string name)
        {
            fields = 0;
            name = null;

            if (!SevenBit(baml, at + 1, out var size, out var sizeLength)) return false;
            fields = at + 1 + sizeLength;
            if (!SevenBit(baml, fields + fixedSize, out var length, out var lengthLength)) return false;

            var start = fields + fixedSize + lengthLength;
            if (length == 0 || start + length > baml.Length || start + length - (at + 1) != size) return false;

            name = Encoding.UTF8.GetString(baml, start, length);
            return name.All(c => !char.IsControl(c));
        }

        private static bool SevenBit(byte[] bytes, int at, out int value, out int length)
        {
            value = 0;
            for (length = 0; length < 4 && at + length < bytes.Length; length++)
            {
                var b = bytes[at + length];
                value |= (b & 0x7F) << (7 * length);
                if ((b & 0x80) == 0) { length++; return true; }
            }
            return false;
        }

        /// <summary>The .baml entries of the assembly's &lt;Name&gt;.g.resources, where WPF compiles its XAML.</summary>
        public static IEnumerable<(string Name, byte[] Bytes)> Streams(ModuleDefinition module)
        {
            var resources = module.Resources.OfType<EmbeddedResource>()
                .Where(r => r.Name.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase));

            foreach (var resource in resources)
            {
                using (var reader = new ResourceReader(new MemoryStream(resource.GetResourceData())))
                {
                    var names = new List<string>();
                    var entries = reader.GetEnumerator();
                    while (entries.MoveNext())
                        if (entries.Key is string key && key.EndsWith(".baml", StringComparison.OrdinalIgnoreCase)) names.Add(key);

                    foreach (var key in names)
                    {
                        // A stream entry: a 4-byte length, then the bytes.
                        reader.GetResourceData(key, out _, out var data);
                        yield return (key, data.Skip(4).ToArray());
                    }
                }
            }
        }
    }
}
