namespace FeatureLib
{
    public class Animal
    {
        public virtual Animal Self() => this;
    }

    // Covariant return: overrides with a narrower type - metadata calls it a new slot plus .override.
    public class Dog : Animal
    {
        public override Dog Self() => this;
        public string Bark() => "woof";
    }

}
