using System;
using FeatureLib;

namespace Consumer;

public static class Uses13Runtime
{
    public static int Run()
    {
        Span<int> span = stackalloc int[2];
        var count = Thirteen13.Measure(span) + Generic13.Of(new Slice());
        lock (Thirteen13.Gate)
        {
            count++;
        }
        return count;
    }
}
