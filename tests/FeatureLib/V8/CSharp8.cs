using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace FeatureLib
{
    public interface IGreeter
    {
        string Name { get; }

        // Default interface members: implementers need not provide them.
        string Greet() => "hello " + Name;
        string Shout(string text = "hey") => text.ToUpperInvariant();

        // Static members and constants in an interface.
        static int Count => 1;
        const int Limit = 10;
        static string Join(string a, string b) => a + b;
    }

    public class Greeter : IGreeter
    {
        public string Name => "greeter";
    }

    public struct Vector
    {
        public int X;
        public int Y;
        public Vector(int x, int y) { X = x; Y = y; }

        // readonly members: called on a readonly field without a defensive copy.
        public readonly int Length() => X + Y;
        public readonly int Area => X * Y;
        public int Mutate() => ++X;

        public readonly void Deconstruct(out int x, out int y) { x = X; y = Y; }
    }

    public ref struct Scope
    {
        public int Depth;
        public void Dispose() { }    // pattern-based using on a ref struct
    }

    public class Streams
    {
        public static async IAsyncEnumerable<int> Numbers()
        {
            await Task.Yield();
            yield return 1;
        }

        public static int Sum(ReadOnlySpan<int> values) => values.Length;
        public static Span<byte> Bytes(Span<byte> buffer) => buffer;
    }

    // Index and Range: a Length plus an int indexer and a Slice is all the pattern needs.
    public class Sequence
    {
        public int Length => 10;
        public int this[int index] => index;
        public Sequence Slice(int start, int length) => this;
        public int this[Index index] => index.Value;
        public int[] Take(Range range) => new int[0];
    }

#nullable enable
    public class Annotated
    {
        public string? Maybe(string? input, List<string?> items) => input;
        public T Pick<T>(T? value) where T : class => value!;
        public string Definitely { get; set; } = "";
    }
#nullable restore
}
