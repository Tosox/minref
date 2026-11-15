using System.Collections.Generic;
using FeatureLib;
using Numbers = System.Collections.Generic.List<int>;   // alias any type

namespace Consumer;

public static class Uses12
{
    public static int Run()
    {
        var service = new Service("svc");

        Bag<int> bag = [1, 2, 3];
        Numbers numbers = [4, 5];
        int[] array = [.. numbers, 6];

        var x = 7;
        var peeked = Twelve.Peek(ref x) + Twelve.Total([1, 2]);

#pragma warning disable MINREF001
        var unstable = Twelve.Unstable();
#pragma warning restore MINREF001

        var add = (int a, int b = 2) => a + b;
        return service.Retries + service.Name.Length + bag.Count + array.Length + peeked + unstable + add(1);
    }
}

public class MyService(string name) : Service(name)
{
}
