using System;
using System.Threading.Tasks;
using FeatureLib;

namespace Consumer
{
    public static class Uses8
    {
        private static readonly Vector Frozen = new Vector(1, 2);

        public static async Task<int> Run()
        {
            IGreeter greeter = new Greeter();
            var text = greeter.Greet() + greeter.Shout() + IGreeter.Count + IGreeter.Limit + IGreeter.Join("a", "b");

            var v = new Vector(3, 4);
            var total = Frozen.Length() + Frozen.Area + v.Mutate();
            var (x, y) = v;
            var described = v switch
            {
                (0, 0) => "origin",
                { X: 1 } => "one",
                _ => "other",
            };

            var sum = 0;
            await foreach (var n in Streams.Numbers()) sum += n;

            var annotated = new Annotated();
            text += annotated.Maybe(null, null) + annotated.Pick("x") + annotated.Definitely;

            return total + x + y + sum + Spans() + text.Length + described.Length;
        }

        // Span and ref struct locals are not allowed in an async method.
        private static int Spans()
        {
            var sum = Streams.Sum(stackalloc int[] { 1, 2, 3 });
            Span<byte> buffer = stackalloc byte[4];
            sum += Streams.Bytes(buffer).Length;

            var sequence = new Sequence();
            sum += sequence[^1] + sequence[new Index(2)] + sequence.Take(1..3).Length + sequence[1..^1].Length;

            using var scope = new Scope { Depth = 1 };
            return sum + scope.Depth;
        }
    }

    public class MyGreeter : IGreeter
    {
        public string Name => "mine";
        public string Shout(string text = "mine") => text;
    }
}
