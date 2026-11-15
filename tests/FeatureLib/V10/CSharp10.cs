using System;
using System.Runtime.CompilerServices;
using System.Text;

namespace FeatureLib;    // file-scoped namespace

public record struct Pair(int Left, int Right);

public readonly record struct Money(decimal Amount, string Currency)
{
    public Money Add(decimal more) => this with { Amount = Amount + more };
}

// A parameterless constructor: `new Counter()` calls it instead of zeroing.
public struct Counter
{
    public int Count = 5;
    public Counter() { }
    public Counter(int start) { Count = start; }
}

public static class Checks
{
    public const string Prefix = "lib";
    public const string Joined = $"{Prefix}-{nameof(Checks)}";   // a constant interpolated string

    // The consumer's argument text is compiled in at the call site.
    public static string Require(bool condition, [CallerArgumentExpression("condition")] string expression = "") => expression;

    public static dynamic Echo(dynamic value) => value;
    public static object[] Box(params dynamic[] values) => values;
}

// An interpolated string handler: the consumer's $"..." compiles to calls on it, not to string.Format.
[InterpolatedStringHandler]
public ref struct LogHandler
{
    private readonly StringBuilder _builder;

    public LogHandler(int literalLength, int formattedCount, Logger logger, out bool enabled)
    {
        _builder = new StringBuilder(literalLength);
        enabled = logger.Enabled;
    }

    public void AppendLiteral(string text) => _builder.Append(text);
    public void AppendFormatted<T>(T value) => _builder.Append(value);
    public void AppendFormatted<T>(T value, string format) where T : IFormattable => _builder.Append(value.ToString(format, null));
    public override string ToString() => _builder.ToString();
}

public class Logger
{
    public bool Enabled { get; set; } = true;
    public string Log([InterpolatedStringHandlerArgument("")] ref LogHandler handler) => handler.ToString();
    public string Log(string text) => text;
}
