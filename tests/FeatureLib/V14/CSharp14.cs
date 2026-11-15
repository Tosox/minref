using System;

namespace FeatureLib;

// Extension members (C# 14): properties, static members and methods for an existing type.
public static class PointExtensions
{
    extension(Point point)
    {
        public int Doubled => point.X * 2;
        public Point Swapped() => new Point(point.Y, point.X);
        public static Point Origin => new Point(0, 0);
    }

    extension<T>(T[] array)
    {
        public bool IsEmpty => array.Length == 0;
    }
}

// User-defined compound assignment and increment (C# 14): instance operators.
public class Accumulator
{
    public int Total;
    public void operator +=(int value) => Total += value;
    public void operator ++() => Total++;

    public static Accumulator operator +(Accumulator a, int value) => a;
    public static Accumulator operator ++(Accumulator a) => a;
}

public class Fielded
{
    // The `field` keyword.
    public string Name
    {
        get;
        set => field = value.Trim();
    } = "";
}
