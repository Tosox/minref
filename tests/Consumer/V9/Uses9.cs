using System;
using FeatureLib;

namespace Consumer
{
    public static class Uses9
    {
        public static unsafe int Run()
        {
            var person = new Person("ann", 30) { Nickname = "a" };
            var older = person with { Age = 31 };
            var (name, age) = older;
            var same = person == older || person != older || person.Equals(older);
            var employee = new Employee("bob", 40, "corp");
            Person asPerson = employee;
            var text = person.ToString() + employee.Describe() + asPerson.Describe() + name + person.GetHashCode();

            var plain = new Plain { Value = 1 } with { Value = 2 };
            var init = new InitOnly { Id = 1, Label = "x" };

            nint n = Native.Add(1, 2);
            n += 3;
            nuint u = Native.Size(4);
            IntPtr p = Native.Pointer(IntPtr.Zero);
            text += n + (nint)u + Native.Many().Length + p.ToString();

            delegate*<int, int> f = &Twice;
            var called = Native.Call(f, 3);
            delegate*<string, void> logger = Native.Logger();
            delegate* unmanaged[Cdecl]<int, int> unmanaged = Native.Unmanaged();

            // Only the struct is named; its function-pointer fields name the other two.
            var table = default(VirtualTable);

            return age + plain.Value + init.Id + called + (same ? 1 : 0) + text.Length + (logger == null ? 0 : 1) + (unmanaged == null ? 0 : 1)
                + (table.Destroy == null ? 0 : 1);
        }

        private static int Twice(int x) => x * 2;
    }

    public record MyEmployee(string Name) : Person(Name, 0)
    {
        public override string Describe() => "mine";
    }

}
