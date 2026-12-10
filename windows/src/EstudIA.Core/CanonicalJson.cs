using System.Globalization;
using System.Text;

namespace EstudIA.Core;

/// <summary>
/// JSON con una sola forma posible para cada valor, la misma que CanonicalJSON en Swift
/// (Sources/StudyAICore/CloudLecture.swift) y que shared/canonical.py: sin espacios, claves ordenadas por sus bytes
/// UTF-8, enteros sin decimales, y en las cadenas solo se escapan <c>"</c>, <c>\</c> y U+0000..U+001F (como
/// <c>\u00xx</c> en minúsculas). Lo demás va tal cual.
/// </summary>
public abstract record CanonicalJson
{
    public sealed record Null : CanonicalJson;
    public sealed record Bool(bool Value) : CanonicalJson;
    public sealed record Int(long Value) : CanonicalJson;
    public sealed record Str(string Value) : CanonicalJson;
    public sealed record Arr(IReadOnlyList<CanonicalJson> Items) : CanonicalJson;
    public sealed record Obj(IReadOnlyDictionary<string, CanonicalJson> Fields) : CanonicalJson;

    public static readonly CanonicalJson NullValue = new Null();
    public static CanonicalJson Of(string? s) => s is null ? NullValue : new Str(s);

    public static string Encode(CanonicalJson value)
    {
        var sb = new StringBuilder();
        Write(value, sb);
        return sb.ToString();
    }

    private static void Write(CanonicalJson value, StringBuilder sb)
    {
        switch (value)
        {
            case Null: sb.Append("null"); break;
            case Bool b: sb.Append(b.Value ? "true" : "false"); break;
            case Int i: sb.Append(i.Value.ToString(CultureInfo.InvariantCulture)); break;
            case Str s: WriteString(s.Value, sb); break;
            case Arr a:
                sb.Append('[');
                for (var k = 0; k < a.Items.Count; k++)
                {
                    if (k > 0) sb.Append(',');
                    Write(a.Items[k], sb);
                }
                sb.Append(']');
                break;
            case Obj o:
                sb.Append('{');
                var first = true;
                foreach (var key in o.Fields.Keys.OrderBy(k => k, Utf8Order.Instance))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteString(key, sb);
                    sb.Append(':');
                    Write(o.Fields[key], sb);
                }
                sb.Append('}');
                break;
        }
    }

    private static void WriteString(string s, StringBuilder sb)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            if (c == '"') sb.Append("\\\"");
            else if (c == '\\') sb.Append("\\\\");
            else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else sb.Append(c);
        }
        sb.Append('"');
    }
}

/// <summary>
/// Orden por punto de código (igual que por bytes UTF-8). <c>string.CompareOrdinal</c> compara unidades UTF-16 y
/// difiere con caracteres fuera del plano básico (emoji) frente a U+E000..U+FFFF.
/// </summary>
public sealed class Utf8Order : IComparer<string>
{
    public static readonly Utf8Order Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        var a = x.EnumerateRunes().GetEnumerator();
        var b = y.EnumerateRunes().GetEnumerator();
        while (true)
        {
            var hasA = a.MoveNext();
            var hasB = b.MoveNext();
            if (!hasA || !hasB) return hasA == hasB ? 0 : hasA ? 1 : -1;
            var d = a.Current.Value.CompareTo(b.Current.Value);
            if (d != 0) return d;
        }
    }
}
