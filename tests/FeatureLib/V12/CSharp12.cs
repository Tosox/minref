using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace FeatureLib;

// Primary constructor on a class.
public class Service(string name, int retries = 3)
{
    public string Name => name;
    public int Retries => retries;
}

// Collection expressions build this through its [CollectionBuilder].
[CollectionBuilder(typeof(BagBuilder), nameof(BagBuilder.Create))]
public class Bag<T> : IEnumerable<T>
{
    private readonly List<T> _items = new();
    internal Bag(ReadOnlySpan<T> items) { foreach (var item in items) _items.Add(item); }
    public int Count => _items.Count;
    public IEnumerator<T> GetEnumerator() => _items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

public static class BagBuilder
{
    public static Bag<T> Create<T>(ReadOnlySpan<T> items) => new Bag<T>(items);
}

public static class Twelve
{
    public static int Peek(ref readonly int value) => value;
    public static int Total(List<int> values) => values.Count;

    [Experimental("MINREF001")]
    public static int Unstable() => 0;
}
