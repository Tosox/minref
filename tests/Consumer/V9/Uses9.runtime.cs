using FeatureLib;

namespace Consumer
{
    public static class Uses9Runtime
    {
        public static string Run()
        {
            Dog dog = new Dog().Self();
            Animal animal = dog;
            return dog.Bark() + animal.Self();
        }
    }

    public class MyDog : Dog
    {
        public override MyDog Self() => this;
    }
}
