namespace FeatureLib.Unimported
{
    // The consumer has `using FeatureLib.Unimported;` and uses nothing from it - legal C#, and the
    // namespace must still exist in the stub. Only the PDB's import scopes record the directive.
    public class OnlyImported
    {
        public int Value;
    }
}
