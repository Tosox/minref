using System;

namespace FeatureLib
{
    // Constants and enum values are inlined into the consumer, so every one has to come out with its
    // exact value - including the ones metadata does not store as a constant (decimal).
    public static class Constants
    {
        public const int Answer = 42;
        public const long Smallest = long.MinValue;
        public const ulong Largest = ulong.MaxValue;
        public const uint Unsigned = 4000000000;
        public const short Short = -32768;
        public const ushort UShort = 65535;
        public const byte Byte = 255;
        public const sbyte SByte = -128;
        public const bool Flag = true;
        public const char Quote = '\'';
        public const char Control = '\0';
        public const string Text = "line\nbreak \"quoted\" \\ tab\t \u00e9 \u2028 end";
        public const string Nothing = null;
        public const float NotANumber = float.NaN;
        public const float Third = 1f / 3f;
        public const double NegativeInfinity = double.NegativeInfinity;
        public const double Epsilon = double.Epsilon;
        public const double NegativeZero = -0.0;
        public const decimal Money = 12.345m;
        public const decimal BigMoney = -79228162514264337593543950335m;
        public const Color Favourite = Color.Green;
        public const Permissions Everything = Permissions.All;
        public static readonly int NotConstant = 7;
    }

    // Only ever used for its constants: no other reference to the type survives compilation.
    public static class OnlyConstants
    {
        public const int Value = 99;
    }

    public enum Color : byte
    {
        Red = 1,
        Green = 2,
        Blue = 255,
    }

    [Flags]
    public enum Permissions : long
    {
        None = 0,
        Read = 1,
        Write = 2,
        All = Read | Write,
        Sign = long.MinValue,
    }

    public enum Sparse
    {
        Low = -5,
        High = int.MaxValue,
    }

    // Used by the "keep-suggestion" scenario only as (int)InlinedOnly.Two - a number in the compiled
    // consumer and nothing else, so no channel finds it; init has to name the --keep line instead.
    public enum InlinedOnly
    {
        One = 1,
        Two = 2,
    }
}
