using System;
using FeatureLib;

namespace Consumer
{
    // How patching libraries name a target method: the type one way, the method by nameof - a string.
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
    public class PatchAttribute : Attribute
    {
        public PatchAttribute(Type type, string method) { }
    }

    [Patch(typeof(Patchable), nameof(Patchable.InAttribute))]
    public static class Patching
    {
        public static string Find(Type type, string name) => type.Name + name;

        // The type only as a generic argument (EndlessHostRoles: GetStateMachineMoveNext<AirshipExileController>(nameof(...))).
        public static string Find<T>(string name) => typeof(T).Name + name;

        // Each in a method of its own: the scan pairs every type in a method body with every string in it.
        public static string Run() => Find(typeof(Patchable), nameof(Patchable.ByTypeof)) + Generic();

        private static string Generic() => Find<Patchable>(nameof(Patchable.ByGenericArgument));
    }
}
