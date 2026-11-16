namespace FeatureLib.Unimported
{
    // The consumer has `using FeatureLib.Unimported;` and uses nothing from it - legal C#, and the
    // namespace must still exist in the stub. Only the PDB's import scopes record the directive.
    public class OnlyImported
    {
        public int Value;
    }
}

namespace FeatureLib.OnlyInternal.Below
{
    // The consumer imports FeatureLib.OnlyInternal, which holds no type itself - only this internal one
    // below it (as BepInEx.IL2CPP does). The namespace exists for the compiler all the same.
    internal class Hidden
    {
    }
}
