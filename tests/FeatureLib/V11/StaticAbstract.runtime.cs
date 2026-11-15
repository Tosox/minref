namespace FeatureLib;

// Static abstract members: generic code calls them through the type parameter.
public interface IMonoid<TSelf> where TSelf : IMonoid<TSelf>
{
    static abstract TSelf Zero { get; }
    static abstract TSelf operator +(TSelf left, TSelf right);
    static virtual TSelf Twice(TSelf value) => value + value;
}

public readonly struct Score : IMonoid<Score>
{
    public readonly int Value;
    public Score(int value) { Value = value; }
    public static Score Zero => new Score(0);
    public static Score operator +(Score left, Score right) => new Score(left.Value + right.Value);
}

// The same, implemented explicitly.
public readonly struct Tally : IMonoid<Tally>
{
    public readonly int Value;
    public Tally(int value) { Value = value; }
    static Tally IMonoid<Tally>.Zero => new Tally(0);
    static Tally IMonoid<Tally>.operator +(Tally left, Tally right) => new Tally(left.Value + right.Value);
}

public static class Monoids
{
    public static T Sum<T>(params T[] values) where T : IMonoid<T>
    {
        var total = T.Zero;
        foreach (var value in values) total += value;
        return total;
    }
}

public ref struct RefHolder
{
    public ref int Target;
    public RefHolder(ref int target) { Target = ref target; }
    public static int Read(scoped ref int value) => value;
}

