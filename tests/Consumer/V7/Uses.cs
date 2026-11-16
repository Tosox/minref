using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FeatureLib;
using FeatureLib.Unimported;   // unused on purpose: the namespace must still exist in the stub
using FeatureLib.OnlyInternal;  // likewise, though only an internal type below it makes it exist

namespace Consumer
{
    // Every FeatureLib feature, used the way a real consumer would. Built against FeatureLib and against
    // its stubs, this must compile to identical IL - verify compares method bodies, not just references.
    public static class Uses
    {
        // Only a signature names it: the constraint on Maker<T> still needs OnlyInSignature's constructor.
        public static Maker<OnlyInSignature> Made;

        public static object Constants_()
        {
            var values = new object[]
            {
                Constants.Answer, Constants.Smallest, Constants.Largest, Constants.Unsigned, Constants.Short,
                Constants.UShort, Constants.Byte, Constants.SByte, Constants.Flag, Constants.Quote, Constants.Control,
                Constants.Text, Constants.Nothing, Constants.NotANumber, Constants.Third, Constants.NegativeInfinity,
                Constants.Epsilon, Constants.NegativeZero, Constants.Money, Constants.BigMoney, Constants.Favourite,
                Constants.Everything, Constants.NotConstant, OnlyConstants.Value,
                Color.Blue, Permissions.Sign, Sparse.Low, (int)Sparse.High, Permissions.Read | Permissions.Write,
            };
            switch (Constants.Answer)
            {
                case Constants.Answer: return values;
                default: return null;
            }
        }

        public static void Methods_(int[] array)
        {
            Methods.Optional();
            Methods.Optional(2, c: Color.Red);
            Methods.Params();
            Methods.Params(1, 2, 3);
            Methods.ParamsAfter("head", 1, "two");

            var a = 1;
            Methods.RefOutIn(ref a, out var b, in a);
            ref var r = ref Methods.RefReturn(array);
            r = b;
            ref readonly var ro = ref Methods.RefReadonlyReturn(array);
            a = ro;

            Methods.Caller();
            Methods.Overload(1);
            Methods.Overload(1L);
            Methods.Overload((short)1);
            Methods.Overload("s");
            Methods.Overload(new object());

            Methods.Reference("x");
            Methods.Value<Point>();
            Methods.Create<Derived>();
            Methods.Create<OnlyConstructed>();
            var label = "id: " + new Labelled();   // the struct's ToString override, never referenced
            Methods.Size<Point>();
            Methods.Naked<object, string>(null, null);
            Methods.Bounded(new Derived());
            Methods.Parse<Color>("Red");

            var t = Methods.Tuple();
            Console.WriteLine(t.Count + t.Name);
            var n = Methods.NestedTuple();
            Console.WriteLine(n.Inner.B + n.Inner.C);
            Methods.TupleParameter((X: 1, Y: 2));
            foreach (var pair in Methods.TupleList() ?? new List<(string Key, int Value)>()) Console.WriteLine(pair.Key);
            Console.WriteLine(Methods.UnnamedTuple().Item1);

            int[,] grid = Methods.MultiDimensional();
            int[][] jagged = Methods.Jagged();
            int[,,][] mixed = Methods.Mixed();
            Console.WriteLine(grid.Length + jagged.Length + mixed.Length);

#pragma warning disable CS0618
            Methods.Old();
#pragma warning restore CS0618

            var m = new Methods();
            Console.WriteLine(m.Instance + Methods.Static + m.GetOnly + m.PrivateSetter);
            m.SetOnly = 1;
            Methods.Static = 2;

            Console.WriteLine(1.Twice() + new[] { 1 }.FirstOrNothing());
            var point = new Point(1, 2);
            point.Mutate();
            point.Read();
        }

        public static unsafe void Pointers()
        {
            int value = 1;
            int* p = Methods.Pointer(&value);
            void* v = Methods.Void(p);
            int** pp = Methods.PointerToPointer(&p);
            var buffer = new FeatureLib.Buffer();
            buffer.Bytes[0] = 1;
            Console.WriteLine(*p + (long)v + (long)pp + buffer.Bytes[1] + sizeof(Point) + sizeof(Union));
        }

        public static async Task<int> Async()
        {
            await Methods.Completed();
            var sum = await Methods.Async();
            foreach (var i in Methods.Iterator()) sum += i;
            return sum;
        }

        public static void Types()
        {
            Base b = new Derived("x");
            b.Abstract();
            b.Virtual();
            b.NonVirtual();
            b.Describe();
            Console.WriteLine(b.AbstractProperty);
            b.Changed += (s, e) => { };

            var d = new Derived();
            d.NonVirtual();
            d.Value = d.AbstractProperty;
            Console.WriteLine(d[1, "k"]);
            ((IThing)d).Explicit();
            d.Implicit();
            IShape shape = d;
            shape.Fired += () => { };
            Console.WriteLine(shape.Value + shape[0, ""]);

            var leaf = new Leaf();
            leaf.Describe();
            ((Derived)leaf).Describe();

            var indexed = new Indexed();
            indexed[1] = indexed[2] + indexed["k", 1, 2];
            Console.WriteLine(new Renamed()[2, 3]);

            Point p1 = 3;
            var p2 = new Point(1, 1);
            var sum = p1 + p2;
            sum = -sum;
            sum++;
            if (p1 == p2 || p1 != p2 || p1 < p2 || p1 > p2) Console.WriteLine((int)sum);
            if (p1 && p2) Console.WriteLine(p1 | p2);
            Console.WriteLine((p1 << 2).Equals(p2) + p1.ToString() + p1.GetHashCode());

            var frozen = new Frozen(1);
            var mutable = new Mutable();
            Console.WriteLine(Holder.Frozen.Twice() + Holder.Mutable.Twice() + frozen.Twice() + mutable.Twice());

            var window = new Window();
            Console.WriteLine(window.Read() + window.Length);

            var union = new Union { Integer = 1 };
            Console.WriteLine(union.Single);

            var vol = new Volatile();
            vol.Flag = 1;
            Volatile.Ready = vol.Flag == 1;

            Transformer<object, string> transformer = o => "";
            Transformer<string, object> widened = transformer;
            RefAction refAction = (ref int x) => x++;
            Callback callback = (x, s) => x;
            callback(1);
            Console.WriteLine(widened("") + refAction.Method.Name);

            ICovariant<object> covariant = new Producer();
            IContravariant<string> contravariant = new Producer();
            contravariant.Put(covariant.Get().ToString());

            var inner = new Outer<int>.Inner<string> { First = 1, Second = "" };
            Console.WriteLine(inner.First + inner.Second + Outer<int>.Default + Outer<string>.Kind.Two);
            Console.WriteLine(typeof(Outer<>.Inner<>).Name + typeof(Outer<>.Kind).Name);

            using (var collection = new Collection())
            {
                foreach (var item in collection) Console.WriteLine(item);
                IEnumerable<int> asEnumerable = collection;
                Console.WriteLine(collection.Count + asEnumerable.GetHashCode());
            }

            try { throw new ThingException("x"); }
            catch (ThingException e) when (e.Message != null) { Console.WriteLine(e.Message); }

            var events = new Events();
            events.Changed += (s, e) => Console.WriteLine(e.Amount);
            Events.Global += () => { };
            events.Custom += () => { };
            events.Raise();

            Statics.Counter++;
            Console.WriteLine(Statics.Name + Nested.Level1.Level2.Deep + Nested.Level1.Level2.Make());
            Factory.Create();

            Console.WriteLine(new Closed().Echo("x") + new GenericBase<int>().Convert<string>(1));
            var repository = new Repository<string, int> { ["a"] = 1 };
            Console.WriteLine(repository.Find("a") + repository.Count);
        }

        private static class Holder
        {
            public static readonly Frozen Frozen = new Frozen(1);
            public static readonly Mutable Mutable = new Mutable();
        }
    }

    // Deriving and implementing: overrides and interface implementations emit no member reference.
    [Tag("first")]
    [Tag("second", typeof(Point), 1, 2, Named = "n", Hue = Color.Blue, Kind = typeof(Outer<>.Inner<>))]
    public class MyDerived : Derived
    {
        public MyDerived() : base("mine") { }
        public override int Abstract() => base.Abstract() + Protected() + ProtectedInternal;
        public override string Describe(int detail = 3) => base.Describe();
        public override event EventHandler Changed { add { } remove { } }
    }

    public class MyBase : Base
    {
        public MyBase() : base(0) { }
        public override int Abstract() => 0;
        public override int AbstractProperty => 0;
    }

    public class MyShape : IShape
    {
        public int Value { get; set; }
        public string this[int index, string key] => key;
        public event Action Fired;
        public int Explicit() => 0;
        public void Implicit() { Fired?.Invoke(); }
    }

    public class MyClosed : Closed
    {
        public override string Echo(string value) => value;
        public override TOther Convert<TOther>(string value) => null;
    }

    public class MyException : ThingException
    {
        public MyException() : base("mine") { }
    }

    public class MyRepository : Repository<string, int>
    {
    }
}
