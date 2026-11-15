using System;
using FeatureLib;

namespace Consumer;

[Typed<int>(1)]
[Typed<string>("two")]
public static class Uses11
{
    public static int Run()
    {
        var order = new Order { Id = "a", Quantity = 2 };
        var quick = new Order("b");


        var a = new Checked(1);
        var sum = a + a;
        var guarded = checked(a + a);
        var shifted = a >>> 1;
        var converted = (int)a + checked((int)a);


        var items = new Items();
        var matched = items is [0, .., 2] ? 1 : 0;
        ReadOnlySpan<byte> utf8 = "hi"u8;

        return order.Quantity + quick.Quantity + sum.Value + guarded.Value
             + shifted.Value + converted + matched + utf8.Length + order.Note.Length;
    }

}

public class MyOrder : Order
{
}
