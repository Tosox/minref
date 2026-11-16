namespace FeatureLib
{
    // "id: " + labelled calls this override on a copy of the struct - through Object.ToString, so nothing
    // references the override itself - and without it the compiler boxes instead: different IL, no error.
    public struct Labelled
    {
        public int Id;

        public override string ToString() => "labelled";
        public override bool Equals(object obj) => obj is Labelled other && other.Id == Id;
        public override int GetHashCode() => Id;
    }
}
