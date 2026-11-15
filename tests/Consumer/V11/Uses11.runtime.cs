using FeatureLib;

namespace Consumer;

public static class Uses11Runtime
{
    public static int Run()
    {
        var score = Monoids.Sum(new Score(1), new Score(2)) + Score.Zero;
        var tally = Monoids.Sum(new Tally(1), new Tally(2));
        var twice = Generic<Score>(new Score(3));
        var x = 5;
        var holder = new RefHolder(ref x);
        holder.Target = 6;
        return score.Value + tally.Value + twice.Value + RefHolder.Read(ref x);
    }

    private static T Generic<T>(T value) where T : IMonoid<T> => T.Twice(value) + T.Zero;
}

public readonly struct MyMonoid : IMonoid<MyMonoid>
{
    public static MyMonoid Zero => default;
    public static MyMonoid operator +(MyMonoid left, MyMonoid right) => left;
}

