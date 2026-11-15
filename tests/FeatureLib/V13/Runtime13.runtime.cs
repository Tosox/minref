using System.Threading;

namespace FeatureLib;

public static class Thirteen13
{
    // allows ref struct: T may be a Span.
    public static int Measure<T>(T value) where T : allows ref struct => 0;

    public static readonly Lock Gate = new();
}

public interface ILengthy
{
    int Length { get; }
}

// A ref struct implementing an interface (C# 13).
public ref struct Slice : ILengthy
{
    public int Length => 4;
}

public static class Generic13
{
    public static int Of<T>(T value) where T : ILengthy, allows ref struct => value.Length;
}

