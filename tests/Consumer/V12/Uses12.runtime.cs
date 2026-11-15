using FeatureLib;

namespace Consumer;

public static class Uses12Runtime
{
    public static int Run()
    {
        var four = new Four();
        four[0] = 1;
        four[3] = 4;
        var sum = 0;
        foreach (var item in four) sum += item;
        return sum + four[3];
    }
}
