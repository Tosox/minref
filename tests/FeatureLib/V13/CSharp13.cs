using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace FeatureLib;

public static class Thirteen
{
    // params collections: [ParamCollection], not [ParamArray].
    public static int Spans(params ReadOnlySpan<int> values) => values.Length;
    public static int Sequence(params IEnumerable<string> values) => 0;
    public static int Listed(params List<int> values) => values.Count;

    // Overload resolution priority: the call binds to the higher one even though the other fits better.
    [OverloadResolutionPriority(1)]
    public static string Pick(ReadOnlySpan<char> text) => "span";
    public static string Pick(string text) => "string";

}

public partial class Partials
{
    public partial int Size { get; }
}

public partial class Partials
{
    public partial int Size => 2;
}
