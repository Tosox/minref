using FeatureLib;

namespace Consumer;

public static class Uses14
{
    public static int Run()
    {
        var point = new Point(1, 2);
        var doubled = point.Doubled + point.Swapped().X + Point.Origin.Y;
        var empty = new int[0].IsEmpty ? 1 : 0;

        var accumulator = new Accumulator();
        accumulator += 3;
        accumulator++;

        var fielded = new Fielded { Name = " x " };
        Fielded maybe = null;
        maybe?.Name = "y";   // null-conditional assignment

        return doubled + empty + accumulator.Total + fielded.Name.Length;
    }
}
