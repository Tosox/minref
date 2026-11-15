using System;
using FeatureLib;

namespace Consumer;

public static class Uses10
{
    public static int Run()
    {
        var pair = new Pair(1, 2);
        var moved = pair with { Left = 3 };
        var (left, right) = moved;
        var equal = pair == moved;

        var money = new Money(1.5m, "EUR").Add(2m);
        var counter = new Counter();
        var started = new Counter(3);

        var expression = Checks.Require(left > 0 && right > 0);
        var joined = Checks.Joined + Checks.Prefix;


        var logger = new Logger();
        var logged = logger.Log($"value {left} and {money.Amount:F2} done");

        return left + right + (equal ? 1 : 0) + counter.Count + started.Count + expression.Length + joined.Length
             + logged.Length + (int)money.Amount;
    }
}
