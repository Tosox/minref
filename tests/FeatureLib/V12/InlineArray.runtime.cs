using System.Runtime.CompilerServices;

namespace FeatureLib;

// Inline array: indexed like an array; the compiler needs the attribute and the single element field.
[InlineArray(4)]
public struct Four
{
    private int _element;
}

