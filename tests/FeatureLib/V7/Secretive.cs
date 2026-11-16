namespace FeatureLib
{
    // Private on purpose: the "publicizer" scenario reads them through Krafs.Publicizer, which then makes
    // the stub's copy public - so the stub must keep exactly these.
    public class Secretive
    {
        private int hidden = 1;
        private static string Whisper() => "psst";

        // Inlined into the consumer like any const - so nothing names it, private or not (EndlessHostRoles
        // reads DoorsSystemType.IdMask through the BepInEx publicizer).
        private const int Mask = 31;
        private int Unused() => 0;
    }
}
