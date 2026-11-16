namespace FeatureLib
{
    // Members a patching consumer names only through nameof - which leaves nothing but a string. Each is
    // named one way by the consumer (Consumer/V7/Patching.cs), never called.
    public class Patchable
    {
        public void ByTypeof() { }
        public void InAttribute() { }
        public void ByGenericArgument() { }
        public void Untouched() { }
    }
}
