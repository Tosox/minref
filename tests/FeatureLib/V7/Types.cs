using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace FeatureLib
{
    public interface IThing
    {
        int Explicit();
        void Implicit();
    }

    public interface IShape : IThing
    {
        int Value { get; set; }
        string this[int index, string key] { get; }
        event Action Fired;
    }

    public abstract class Base
    {
        protected Base(int seed) { }
        public abstract int Abstract();
        public virtual int Virtual() => 0;
        public int NonVirtual() => 0;
        public virtual event EventHandler Changed;
        protected internal int ProtectedInternal;
        protected int Protected() => 0;
        public virtual string Describe(int detail = 1) => "";
        public abstract int AbstractProperty { get; }
    }

    // Implements an interface implicitly (non-virtual in C#, virtual final in metadata) and explicitly.
    public class Derived : Base, IShape
    {
        public Derived() : base(1) { }
        public Derived(string name, int count = 2) : base(count) { }
        public override int Abstract() => 1;
        public sealed override int Virtual() => 2;
        public new int NonVirtual() => 3;
        public override int AbstractProperty => 4;
        public int Value { get; set; }
        public string this[int index, string key] => key;
        public event Action Fired;
        int IThing.Explicit() => 5;
        public void Implicit() { }
    }

    public sealed class Leaf : Derived
    {
        public override string Describe(int detail = 7) => "leaf";
    }

    public class Indexed
    {
        public int this[int index] { get => index; set { } }
        public int this[string key, params int[] rest] => rest.Length;
    }

    public class Renamed
    {
        [IndexerName("Cell")]
        public int this[int row, int column] => row * column;
    }

    public struct Point : IEquatable<Point>
    {
        public int X;
        public int Y;
        public Point(int x, int y) { X = x; Y = y; }
        public int Sum() => X + Y;

        public static Point operator +(Point a, Point b) => new Point(a.X + b.X, a.Y + b.Y);
        public static Point operator -(Point a) => new Point(-a.X, -a.Y);
        public static Point operator ++(Point a) => a;
        public static bool operator ==(Point a, Point b) => a.X == b.X;
        public static bool operator !=(Point a, Point b) => a.X != b.X;
        public static bool operator <(Point a, Point b) => a.X < b.X;
        public static bool operator >(Point a, Point b) => a.X > b.X;
        public static bool operator true(Point a) => a.X != 0;
        public static bool operator false(Point a) => a.X == 0;
        public static Point operator &(Point a, Point b) => a;
        public static Point operator |(Point a, Point b) => a;
        public static Point operator <<(Point a, int shift) => a;
        public static implicit operator Point(int value) => new Point(value, value);
        public static explicit operator int(Point point) => point.X;

        public bool Equals(Point other) => X == other.X;
        public override bool Equals(object obj) => obj is Point p && Equals(p);
        public override int GetHashCode() => X;
        public override string ToString() => "point";
    }

    // A readonly struct is read without defensive copies; a plain one is copied first. The consumer's IL
    // differs, so the stub must say which it is.
    public readonly struct Frozen
    {
        public readonly int A;
        public Frozen(int a) { A = a; }
        public int Twice() => A * 2;
    }

    public struct Mutable
    {
        public int A;
        public int Twice() => A * 2;
    }

    public ref struct Window
    {
        public int Length;
        public int Read() => Length;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct Union
    {
        [FieldOffset(0)] public int Integer;
        [FieldOffset(0)] public float Single;
    }

    public unsafe struct Buffer
    {
        public fixed byte Bytes[16];
        public int Length;
    }

    public class Volatile
    {
        public volatile int Flag;
        public static volatile bool Ready;
    }

    public delegate TResult Transformer<in T, out TResult>(T input);
    public delegate void RefAction(ref int value);
    public delegate int Callback(int value, string text = "default");

    public interface ICovariant<out T> { T Get(); }
    public interface IContravariant<in T> { void Put(T value); }
    public class Producer : ICovariant<string>, IContravariant<object>
    {
        public string Get() => "";
        public void Put(object value) { }
    }

    public class Outer<T>
    {
        public class Inner<U>
        {
            public T First;
            public U Second;
        }

        public enum Kind { One, Two }
        public static Kind Default => Kind.One;
    }

    public class Collection : IEnumerable<int>, IDisposable
    {
        public IEnumerator<int> GetEnumerator() { yield return 1; }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public void Dispose() { }
        public int Count => 1;
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Parameter, AllowMultiple = true, Inherited = false)]
    public sealed class TagAttribute : Attribute
    {
        public TagAttribute(string name) { }
        public TagAttribute(string name, Type type, params int[] values) { }
        public string Named { get; set; }
        public Color Hue;
        public Type Kind { get; set; }
    }

    public class ThingException : Exception
    {
        public ThingException(string message) : base(message) { }
    }

    public class ChangedEventArgs : EventArgs
    {
        public int Amount { get; }
    }

    public class Events
    {
        public event EventHandler<ChangedEventArgs> Changed;
        public static event Action Global;
        public event Action Custom { add { } remove { } }
        public void Raise() => Changed?.Invoke(this, null);
    }

    public class Statics
    {
        static Statics() { }
        public static int Counter;
        public static readonly string Name = "statics";
        ~Statics() { }
    }

    public class Nested
    {
        public class Level1
        {
            public class Level2
            {
                public const int Deep = 3;
                public static int Make() => Deep;
            }
        }
    }

    public class Factory
    {
        protected Factory() { }
        public static Factory Create() => new Factory();
    }

    public class GenericBase<T>
    {
        public virtual T Echo(T value) => value;
        public virtual TOther Convert<TOther>(T value) where TOther : class => null;
    }

    public class Closed : GenericBase<string>
    {
        public override string Echo(string value) => value;
    }

    public class Repository<TKey, TValue> : Dictionary<TKey, TValue> where TKey : IComparable<TKey>
    {
        public TValue Find(TKey key) => default(TValue);
    }

    // Used by the consumer only as type arguments for new() parameters: Methods.Create<OnlyConstructed>()
    // and a Maker<OnlyInSignature> field. The constructor that satisfies the constraint leaves no
    // reference - the compiler checks it all the same.
    public class Maker<T> where T : new()
    {
        public T Make() => new T();
    }

    public class OnlyConstructed
    {
        public OnlyConstructed() { }
        public OnlyConstructed(int unused) { }
    }

    public class OnlyInSignature
    {
        public OnlyInSignature() { }
    }
}

namespace FeatureLib
{
    // Named only in a signature of another library (the "library" scenario's Helper.Do overload): the
    // consumer never uses it, yet the compiler loads it to rule that overload out.
    public class OnlyForOverload
    {
    }
}
