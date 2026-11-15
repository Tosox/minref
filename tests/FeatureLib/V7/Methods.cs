using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace FeatureLib
{
    public class Methods
    {
        // Every default is compiled into the caller.
        public static int Optional(int a = 1, string b = "x\ty", Color c = Color.Blue, int? n = 5, object o = null,
                                   double d = double.NaN, decimal m = 2.5m, char ch = 'c', Permissions p = Permissions.All,
                                   Sparse s = Sparse.Low, Point pt = default(Point), long l = -1, float f = -0.5f) => 0;

        public static int Params(params int[] values) => values.Length;
        public static int ParamsAfter(string head, params object[] rest) => rest.Length;

        public static void RefOutIn(ref int a, out int b, in int c) { b = a + c; }
        public static ref int RefReturn(int[] array) => ref array[0];
        public static ref readonly int RefReadonlyReturn(int[] array) => ref array[0];

        // Caller info is filled in at the call site: without the attributes, the caller compiles "" and 0.
        public static string Caller([CallerMemberName] string member = "", [CallerFilePath] string file = "",
                                    [CallerLineNumber] int line = 0) => member;

        // Overload resolution: a stub that is missing one, or has an extra, binds the call elsewhere.
        public static string Overload(int value) => "int";
        public static string Overload(long value) => "long";
        public static string Overload(object value) => "object";
        public static string Overload(string value, int count = 0) => "string";

        public static T Reference<T>(T value) where T : class => value;
        public static T Value<T>() where T : struct => default(T);
        public static T Create<T>() where T : new() => new T();
        public static int Size<T>() where T : unmanaged => 0;
        public static void Naked<T, U>(T t, U u) where U : T { }
        public static void Bounded<T>(T t) where T : Base, IThing, new() { }
        public static TEnum Parse<TEnum>(string s) where TEnum : struct => default(TEnum);

        public static unsafe int* Pointer(int* p) => p;
        public static unsafe void* Void(void* p) => p;
        public static unsafe int** PointerToPointer(int** p) => p;

        public static Task<int> Async() => Task.FromResult(1);
        public static Task Completed() => Task.CompletedTask;
        public static IEnumerable<int> Iterator() { yield return 1; }

        public static (int Count, string Name) Tuple() => (1, "x");
        public static (int A, (string B, Color C) Inner) NestedTuple() => (1, ("b", Color.Red));
        public static void TupleParameter((int X, int Y) point) { }
        public static List<(string Key, int Value)> TupleList() => null;
        public static (int, string) UnnamedTuple() => (1, "x");

        public static int[,] MultiDimensional() => null;
        public static int[][] Jagged() => null;
        public static int[,,][] Mixed() => null;

        [Obsolete("use Overload")]
        public static void Old() { }

        public int Instance => 1;
        public static int Static { get; set; }
        public int GetOnly { get; } = 3;
        public int SetOnly { set { } }
        protected int ProtectedProperty { get; set; }
        public int PrivateSetter { get; private set; }
    }

    public static class Extensions
    {
        public static int Twice(this int value) => value * 2;
        public static T FirstOrNothing<T>(this IEnumerable<T> source) => default(T);
        public static void Mutate(this ref Point point) { point.X++; }
        public static int Read(this in Point point) => point.X;
    }
}
