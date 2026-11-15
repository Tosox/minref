using System;
using System.Diagnostics.CodeAnalysis;

namespace FeatureLib;

public class Order
{
    public required string Id { get; init; }
    public required int Quantity { get; set; }
    public string Note { get; set; } = "";

    public Order() { }

    [SetsRequiredMembers]
    public Order(string id) { Id = id; Quantity = 1; }
}

[AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
public sealed class TypedAttribute<T> : Attribute
{
    public TypedAttribute(T value) { }
}

public readonly struct Checked
{
    public readonly int Value;
    public Checked(int value) { Value = value; }
    public static Checked operator +(Checked a, Checked b) => new Checked(a.Value + b.Value);
    public static Checked operator checked +(Checked a, Checked b) => new Checked(checked(a.Value + b.Value));
    public static Checked operator >>>(Checked a, int shift) => new Checked(a.Value >>> shift);
    public static explicit operator int(Checked c) => c.Value;
    public static explicit operator checked int(Checked c) => checked((int)c.Value);
}

public class Items
{
    public int Length => 3;
    public int this[int index] => index;
    public Items Slice(int start, int length) => this;
}
