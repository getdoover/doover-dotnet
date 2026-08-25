using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Doover.Utils;

/// <summary>
/// A JSON writer that reproduces Python's <c>json.dumps</c> byte for byte.
/// <para>
/// This is not a stylistic preference. <c>doover_config.json</c> is written by
/// whichever client exported it — pydoover, doover-rs or this library — and
/// checked into the app's repository, so a Python and a C# app declaring the
/// same schema have to produce identical files or every export churns the diff.
/// The runtime tag-reference strings (<c>$tag.app().x:object:{"a":1}</c>) carry
/// the same requirement, since the site compares them as strings.
/// </para>
/// <para>The rules being matched, from CPython's <c>json.encoder</c>:</para>
/// <list type="bullet">
/// <item>Indented mode uses <c>": "</c> after a key and <c>","</c> before the
/// newline; compact mode uses <c>":"</c> and <c>","</c> with no spaces.</item>
/// <item>An empty object or array stays on one line — <c>{}</c>, <c>[]</c> —
/// even when indenting.</item>
/// <item><c>ensure_ascii=True</c> (the default): every non-ASCII character is
/// escaped as <c>\uXXXX</c>, surrogate pairs included. <c>/</c> is not escaped.</item>
/// <item>Floats print as Python's <c>repr</c>, so <c>4.0</c> keeps its
/// <c>.0</c> and never collapses to <c>4</c> — which is the difference between
/// a JSON-Schema <c>number</c> default and an <c>integer</c> one.</item>
/// <item>No trailing newline: <c>fp.write_text(json.dumps(...))</c> writes
/// exactly the dump.</item>
/// </list>
/// </summary>
public static class PythonJson
{
    /// <summary>
    /// <c>json.dumps(value, indent=indent)</c>. Pass <c>null</c> for
    /// <c>json.dumps(value, separators=(',', ':'))</c> — the compact form
    /// pydoover uses on the wire.
    /// </summary>
    public static string Dump(JsonNode? value, int? indent = null)
    {
        var builder = new StringBuilder();
        Write(builder, value, indent, 0);
        return builder.ToString();
    }

    private static void Write(StringBuilder builder, JsonNode? node, int? indent, int level)
    {
        switch (node)
        {
            case null:
                builder.Append("null");
                return;

            case JsonObject obj:
                WriteContainer(
                    builder,
                    indent,
                    level,
                    '{',
                    '}',
                    obj.Count,
                    (sb, index, childLevel) =>
                    {
                        var (key, value) = obj.ElementAt(index);
                        WriteString(sb, key);
                        sb.Append(indent is null ? ":" : ": ");
                        Write(sb, value, indent, childLevel);
                    });
                return;

            case JsonArray array:
                WriteContainer(
                    builder,
                    indent,
                    level,
                    '[',
                    ']',
                    array.Count,
                    (sb, index, childLevel) => Write(sb, array[index], indent, childLevel));
                return;
        }

        switch (node.GetValueKind())
        {
            case JsonValueKind.True:
                builder.Append("true");
                return;
            case JsonValueKind.False:
                builder.Append("false");
                return;
            case JsonValueKind.Null:
                builder.Append("null");
                return;
            case JsonValueKind.String:
                WriteString(builder, JsonUtil.AsString(node) ?? string.Empty);
                return;
            case JsonValueKind.Number:
                builder.Append(NumberText((JsonValue)node));
                return;
            default:
                // Nothing else can reach here: JsonNode has no other kinds.
                builder.Append(node.ToJsonString(JsonUtil.WireOptions));
                return;
        }
    }

    private static void WriteContainer(
        StringBuilder builder,
        int? indent,
        int level,
        char open,
        char close,
        int count,
        Action<StringBuilder, int, int> writeItem)
    {
        builder.Append(open);
        if (count == 0)
        {
            // Python keeps an empty container on one line even when indenting.
            builder.Append(close);
            return;
        }

        var childLevel = level + 1;
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            if (indent is { } width)
            {
                builder.Append('\n').Append(' ', width * childLevel);
            }

            writeItem(builder, i, childLevel);
        }

        if (indent is { } closeWidth)
        {
            builder.Append('\n').Append(' ', closeWidth * level);
        }

        builder.Append(close);
    }

    /// <summary>
    /// The exact text of a JSON number.
    /// <para>
    /// A node parsed from text (which is how every number the library builds for
    /// a schema is made — see <see cref="JsonUtil.Number(double)"/>) hands back
    /// its original characters, so <c>4.0</c> survives the round trip. A node
    /// built from a boxed CLR number is formatted here instead, because
    /// <c>System.Text.Json</c> would write a <c>double</c> of <c>4.0</c> as
    /// <c>4</c> and silently turn a <c>number</c> default into an
    /// <c>integer</c> one.
    /// </para>
    /// </summary>
    private static string NumberText(JsonValue value)
    {
        if (value.TryGetValue<JsonElement>(out var element))
        {
            return element.GetRawText();
        }

        var raw = value.GetValue<object>();
        return raw switch
        {
            double d => PythonFloat(d),
            float f => PythonFloat(f),
            decimal m => m.ToString(CultureInfo.InvariantCulture),
            sbyte or byte or short or ushort or int or uint or long or ulong =>
                Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "0",
            _ => value.ToJsonString(JsonUtil.WireOptions),
        };
    }

    /// <summary>
    /// Python's <c>repr</c> of a float, which is what <c>json.dumps</c> emits.
    /// <para>
    /// .NET's shortest round-trip format (<c>"R"</c>) and CPython's agree on the
    /// <em>digits</em> — both emit the shortest string that round-trips — but not
    /// on when to switch to an exponent. CPython's rule is a threshold on the
    /// decimal point's position: exponential when <c>decpt &lt;= -4 || decpt &gt;
    /// 16</c>, fixed otherwise, always with a <c>.0</c> so a float stays
    /// recognisably a float. So the digits come from .NET and the layout from
    /// that rule.
    /// </para>
    /// <para>
    /// This matters less for the magnitudes a Doover config actually holds than
    /// for the guarantee: an exported schema is compared byte for byte against
    /// pydoover's, so "close enough" formatting is a diff.
    /// </para>
    /// </summary>
    public static string PythonFloat(double value)
    {
        if (double.IsNaN(value))
        {
            return "NaN";
        }

        if (double.IsPositiveInfinity(value))
        {
            return "Infinity";
        }

        if (double.IsNegativeInfinity(value))
        {
            return "-Infinity";
        }

        var sign = double.IsNegative(value) ? "-" : string.Empty;
        if (value == 0)
        {
            // Python keeps the sign of negative zero.
            return sign + "0.0";
        }

        var (digits, decimalPoint) = ShortestDigits(Math.Abs(value));

        // CPython `format_float_short`, repr mode.
        if (decimalPoint <= -4 || decimalPoint > 16)
        {
            var mantissa = digits.Length > 1
                ? $"{digits[0]}.{digits[1..]}"
                : digits;
            var exponent = decimalPoint - 1;
            var exponentSign = exponent < 0 ? "-" : "+";
            var magnitude = Math.Abs(exponent).ToString(CultureInfo.InvariantCulture).PadLeft(2, '0');
            return $"{sign}{mantissa}e{exponentSign}{magnitude}";
        }

        if (decimalPoint <= 0)
        {
            return $"{sign}0.{new string('0', -decimalPoint)}{digits}";
        }

        if (decimalPoint >= digits.Length)
        {
            return $"{sign}{digits}{new string('0', decimalPoint - digits.Length)}.0";
        }

        return $"{sign}{digits[..decimalPoint]}.{digits[decimalPoint..]}";
    }

    /// <summary>
    /// The shortest round-tripping significant digits of a positive finite
    /// double, plus where the decimal point sits relative to them — CPython's
    /// <c>(digits, decpt)</c> pair.
    /// </summary>
    private static (string Digits, int DecimalPoint) ShortestDigits(double value)
    {
        var text = value.ToString("R", CultureInfo.InvariantCulture);

        var exponent = 0;
        var exponentAt = text.IndexOf('E');
        if (exponentAt >= 0)
        {
            exponent = int.Parse(text[(exponentAt + 1)..], CultureInfo.InvariantCulture);
            text = text[..exponentAt];
        }

        var pointAt = text.IndexOf('.');
        var integerPart = pointAt >= 0 ? text[..pointAt] : text;
        var fractionPart = pointAt >= 0 ? text[(pointAt + 1)..] : string.Empty;

        var digits = integerPart + fractionPart;
        var decimalPoint = integerPart.Length + exponent;

        // Leading zeros aren't significant; each one shifts the point left.
        var leading = 0;
        while (leading < digits.Length - 1 && digits[leading] == '0')
        {
            leading++;
        }

        digits = digits[leading..];
        decimalPoint -= leading;

        // Trailing zeros aren't significant either, and dropping them is what
        // makes `10000000000000000` and `1E+16` the same (digits, decpt) pair.
        digits = digits.TrimEnd('0');
        if (digits.Length == 0)
        {
            digits = "0";
        }

        return (digits, decimalPoint);
    }

    /// <summary>
    /// A JSON string literal with Python's escaping: the required escapes plus
    /// <c>ensure_ascii</c>'s <c>\uXXXX</c> for everything above US-ASCII.
    /// </summary>
    private static void WriteString(StringBuilder builder, string text)
    {
        builder.Append('"');
        foreach (var c in text)
        {
            switch (c)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (c < 0x20 || c > 0x7E)
                    {
                        // A .NET string is already UTF-16, so a surrogate pair
                        // is two chars and comes out as the two \u escapes
                        // Python writes for an astral code point.
                        builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(c);
                    }

                    break;
            }
        }

        builder.Append('"');
    }
}
