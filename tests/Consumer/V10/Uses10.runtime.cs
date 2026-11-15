using FeatureLib;

namespace Consumer;

// Using dynamic needs Microsoft.CSharp, which old frameworks do not reference by default.
public static class Uses10Runtime
{
    public static int Run()
    {
        dynamic d = Checks.Echo(5);
        int fromDynamic = d + 1 + Checks.Echo(2) * 3;   // the second only compiles if Echo returns dynamic
        return fromDynamic + Checks.Box(1, "two").Length;
    }
}
