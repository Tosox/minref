using System;
using System.Collections.Generic;
using FeatureLib;

namespace Consumer;

public static class Uses13
{
    public static int Run()
    {
        var count = Thirteen.Spans(1, 2, 3) + Thirteen.Sequence("a", "b") + Thirteen.Listed(4, 5);
        var picked = Thirteen.Pick("text");

        var escaped = "\e";
        return count + picked.Length + new Partials().Size + escaped.Length;
    }
}
