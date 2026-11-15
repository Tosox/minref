using System;

namespace FeatureLib
{
    // A record: `with` calls the compiler-generated <Clone>$, so a stub has to be a record too.
    public record Person(string Name, int Age)
    {
        public string Nickname { get; init; } = "";
        public virtual string Describe() => Name;
    }

    public record Employee(string Name, int Age, string Company) : Person(Name, Age)
    {
        public override string Describe() => Company;
    }

    public record Plain
    {
        public int Value { get; init; }
    }

    public class InitOnly
    {
        public int Id { get; init; }
        public string Label { get; init; } = "";
    }

    public static class Native
    {
        public static nint Add(nint a, nint b) => a + b;
        public static nuint Size(nuint value) => value;
        public static nint[] Many() => new nint[0];
        public static IntPtr Pointer(IntPtr value) => value;

        public static unsafe int Call(delegate*<int, int> function, int value) => function(value);
        public static unsafe delegate*<string, void> Logger() => null;
        public static unsafe delegate* unmanaged[Cdecl]<int, int> Unmanaged() => null;
    }
}
