namespace FeatureLib
{
    // Private on purpose: the "publicizer" scenario reads them through Krafs.Publicizer, which then makes
    // the stub's copy public - so the stub must keep exactly these.
    public class Secretive
    {
        private int hidden = 1;
        private static string Whisper() => "psst";
        private int Unused() => 0;
    }
}
