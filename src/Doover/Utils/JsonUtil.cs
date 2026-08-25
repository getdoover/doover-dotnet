using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Doover.Utils;

/// <summary>
/// The JSON conveniences the rest of the library is written against.
/// <para>
/// Doover payloads are schemaless — the agent hands them over as a JSON string
/// (<c>data_json</c>) and the shapes drift — so the library keeps them as
/// <see cref="JsonNode"/> trees rather than modelling every payload as a class.
/// <see cref="JsonObject"/> preserves insertion order, which is what makes a
/// payload's bytes match the Python dict the agent built.
/// </para>
/// <para>
/// One <see cref="JsonNode"/> gotcha shapes this whole file: a node may have at
/// most one parent, so assigning an already-parented node into another object
/// throws. Every helper here clones on the way in.
/// </para>
/// </summary>
public static class JsonUtil
{
    /// <summary>
    /// Escape only what JSON requires, leaving UTF-8 text as itself — the
    /// closest match to what the agent (Python <c>json.dumps</c> over a socket,
    /// then UTF-8) puts on the wire.
    /// </summary>
    public static readonly JsonSerializerOptions WireOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>A fresh, empty JSON object.</summary>
    public static JsonObject Obj() => new();

    /// <summary>
    /// Parse a JSON string. Returns <c>null</c> for the literal <c>null</c>
    /// document, matching how a JSON <c>null</c> is represented as a node.
    /// </summary>
    /// <exception cref="DooverJsonException">The text is not valid JSON.</exception>
    public static JsonNode? Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text, documentOptions: DocumentOptions);
        }
        catch (JsonException e)
        {
            throw new DooverJsonException(e.Message, e);
        }
    }

    /// <summary>
    /// Parse a JSON string, or return <c>null</c> if it is not valid JSON —
    /// the "decode what you can" path the agent's payload decoders take, where
    /// a malformed body must not tear down a subscription.
    /// </summary>
    public static JsonNode? TryParse(string text)
    {
        try
        {
            return JsonNode.Parse(text, documentOptions: DocumentOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Compact JSON text for a node — the <c>data_json</c> encoding.
    /// <para>
    /// This goes through <see cref="PythonJson"/> rather than
    /// <c>ToJsonString</c> for the same reason the export does: a
    /// <c>double</c> of <c>4.0</c> would otherwise be written as <c>4</c>, and a
    /// Python reader on the far side would see an <c>int</c> where pydoover would
    /// have sent a <c>float</c>. One writer, one set of bytes.
    /// </para>
    /// </summary>
    public static string Serialize(JsonNode? node) => PythonJson.Dump(node);

    /// <summary>
    /// A detached copy. Safe to insert into another object; <c>null</c> in,
    /// <c>null</c> out (a JSON <c>null</c> is a null node).
    /// </summary>
    [return: NotNullIfNotNull(nameof(node))]
    public static JsonNode? Clone(JsonNode? node) => node?.DeepClone();

    /// <summary>
    /// The node at <paramref name="key"/>, or <c>null</c> if the parent is not
    /// an object or the key is absent. A key holding JSON <c>null</c> also
    /// reads as <c>null</c>.
    /// </summary>
    public static JsonNode? Get(JsonNode? node, string key) =>
        node is JsonObject obj && obj.TryGetPropertyValue(key, out var value) ? value : null;

    /// <summary>Follow a chain of object keys, stopping at the first miss.</summary>
    public static JsonNode? GetPath(JsonNode? node, params string[] keys)
    {
        foreach (var key in keys)
        {
            node = Get(node, key);
            if (node is null)
            {
                return null;
            }
        }

        return node;
    }

    /// <summary>Set a key, cloning the value so it can be shared.</summary>
    public static void Set(JsonObject obj, string key, JsonNode? value) =>
        obj[key] = Clone(value);

    /// <summary>
    /// Ensure <paramref name="key"/> holds an object and return it, replacing a
    /// non-object value.
    /// </summary>
    public static JsonObject GetOrAddObject(JsonObject parent, string key)
    {
        if (parent.TryGetPropertyValue(key, out var existing) && existing is JsonObject obj)
        {
            return obj;
        }

        var fresh = new JsonObject();
        parent[key] = fresh;
        return fresh;
    }

    /// <summary>The string at <paramref name="key"/>, if it is a string.</summary>
    public static string? GetString(JsonNode? node, string key) => AsString(Get(node, key));

    /// <summary>This node as a string, if it is one. Numbers are not coerced.</summary>
    public static string? AsString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;

    /// <summary>This node as a bool, if it is one.</summary>
    public static bool? AsBool(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var b) ? b : null;

    /// <summary>
    /// Read a JSON number in both of the shapes a <see cref="JsonValue"/> comes
    /// in: parsed from text (backed by a <see cref="JsonElement"/>) or built from
    /// a boxed CLR number.
    /// <para>
    /// This distinction is invisible in the JSON but not to the API:
    /// <c>JsonValue.Create(1).TryGetValue&lt;long&gt;()</c> is <c>false</c>,
    /// because <see cref="JsonValue"/> only converts an exact type match. Every
    /// numeric accessor here goes through this method so a literal
    /// <c>["a"] = 1</c> and a parsed <c>1</c> read the same — which is what the
    /// diff engine's equality depends on.
    /// </para>
    /// </summary>
    internal static bool TryReadNumber(JsonNode? node, out long integral, out double real, out bool isIntegral)
    {
        integral = 0;
        real = 0;
        isIntegral = false;

        if (node is not JsonValue value)
        {
            return false;
        }

        if (value.TryGetValue<JsonElement>(out var element))
        {
            if (element.ValueKind != JsonValueKind.Number)
            {
                return false;
            }

            if (element.TryGetInt64(out integral))
            {
                real = integral;
                isIntegral = true;
                return true;
            }

            if (element.TryGetDouble(out real))
            {
                return true;
            }

            return false;
        }

        if (!value.TryGetValue<object>(out var raw))
        {
            return false;
        }

        switch (raw)
        {
            case sbyte or byte or short or ushort or int or uint or long:
                integral = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
                real = integral;
                isIntegral = true;
                return true;

            case ulong u when u <= long.MaxValue:
                integral = (long)u;
                real = integral;
                isIntegral = true;
                return true;

            case ulong u:
                real = u;
                return true;

            case float or double or decimal:
                real = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// This node as a double, if it is numeric. Bools are <em>not</em> coerced —
    /// only <see cref="PythonEquals"/> treats them as 0/1, and only for equality.
    /// </summary>
    public static double? AsDouble(JsonNode? node) =>
        TryReadNumber(node, out _, out var real, out _) ? real : null;

    /// <summary>This node as a long, if it is an integral number.</summary>
    public static long? AsLong(JsonNode? node) =>
        TryReadNumber(node, out var integral, out _, out var isIntegral) && isIntegral
            ? integral
            : null;

    /// <summary>
    /// Coerce a Doover snowflake ID that may arrive as a JSON number
    /// <em>or</em> a decimal string — the cloud stringifies 64-bit IDs to
    /// survive JS clients (pydoover <c>value_as_id</c>).
    /// </summary>
    public static ulong? AsId(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        // A snowflake can exceed long.MaxValue, so try the unsigned read first.
        if (value.TryGetValue<JsonElement>(out var element))
        {
            if (element.ValueKind == JsonValueKind.Number && element.TryGetUInt64(out var parsed))
            {
                return parsed;
            }

            if (element.ValueKind == JsonValueKind.String
                && ulong.TryParse(
                    element.GetString()?.Trim(),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var fromText))
            {
                return fromText;
            }
        }

        if (value.TryGetValue<ulong>(out var unsigned))
        {
            return unsigned;
        }

        if (TryReadNumber(node, out var integral, out _, out var isIntegral) && isIntegral && integral >= 0)
        {
            return (ulong)integral;
        }

        return AsString(node) is { } text
               && ulong.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value2)
            ? value2
            : null;
    }

    /// <summary>
    /// Whether this node is a number (and not a bool). Useful where Python's
    /// duck typing would just have worked.
    /// </summary>
    public static bool IsNumber(JsonNode? node) =>
        node is JsonValue value
        && value.GetValueKind() == JsonValueKind.Number;

    /// <summary>
    /// JSON value equality with <em>Python</em> semantics: numbers compare by
    /// value across int/float representations, and bools compare equal to 0/1
    /// (<c>True == 1</c>).
    /// <para>
    /// This is not a nicety — the diff engine decides what reaches the cloud by
    /// comparing values, and a Python agent that wrote <c>1</c> where this
    /// process holds <c>1.0</c> must not read as a change.
    /// </para>
    /// </summary>
    public static bool PythonEquals(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        switch (a)
        {
            case JsonArray left when b is JsonArray right:
                if (left.Count != right.Count)
                {
                    return false;
                }

                for (var i = 0; i < left.Count; i++)
                {
                    if (!PythonEquals(left[i], right[i]))
                    {
                        return false;
                    }
                }

                return true;

            case JsonObject leftObj when b is JsonObject rightObj:
                if (leftObj.Count != rightObj.Count)
                {
                    return false;
                }

                foreach (var (key, value) in leftObj)
                {
                    if (!rightObj.TryGetPropertyValue(key, out var other) || !PythonEquals(value, other))
                    {
                        return false;
                    }
                }

                return true;

            case JsonArray:
            case JsonObject:
                return false;
        }

        if (b is JsonArray or JsonObject)
        {
            return false;
        }

        var aKind = a.GetValueKind();
        var bKind = b.GetValueKind();

        if (aKind == JsonValueKind.String || bKind == JsonValueKind.String)
        {
            return aKind == bKind && AsString(a) == AsString(b);
        }

        // Everything left is a number, a bool, or a mix of the two — which is
        // exactly where Python's `True == 1` lives.
        var an = NumericValue(a, aKind);
        var bn = NumericValue(b, bKind);
        return an is not null && bn is not null && NumbersEqual(an.Value, bn.Value);
    }

    private readonly record struct PyNum(bool IsInt, long Int, double Float);

    private static PyNum? NumericValue(JsonNode node, JsonValueKind kind)
    {
        switch (kind)
        {
            case JsonValueKind.True:
                return new PyNum(true, 1, 1);
            case JsonValueKind.False:
                return new PyNum(true, 0, 0);
            case JsonValueKind.Number:
                return TryReadNumber(node, out var integral, out var real, out var isIntegral)
                    ? new PyNum(isIntegral, integral, real)
                    : null;
            default:
                return null;
        }
    }

    private static bool NumbersEqual(PyNum a, PyNum b) => (a.IsInt, b.IsInt) switch
    {
        (true, true) => a.Int == b.Int,
        (false, false) => a.Float.Equals(b.Float),
        // Python compares int == float exactly; matching via double conversion is
        // exact for every integer magnitude that fits a JSON payload in practice.
        (true, false) => a.Int == b.Float,
        (false, true) => a.Float == b.Int,
    };

    /// <summary>
    /// A JSON integer. Goes through text so the exact characters survive to
    /// <see cref="PythonJson"/> — see <see cref="Number(double)"/> for why that
    /// matters.
    /// </summary>
    public static JsonNode Number(long value) =>
        JsonNode.Parse(value.ToString(CultureInfo.InvariantCulture))!;

    /// <summary>
    /// A JSON float that stays a float.
    /// <para>
    /// <c>JsonValue.Create(4.0)</c> serializes as <c>4</c>, which would turn a
    /// schema's <c>number</c> default into an <c>integer</c> one and diverge
    /// from what pydoover exports. Building the node from Python's own float
    /// repr instead keeps <c>4.0</c> spelled <c>4.0</c> all the way to the file.
    /// </para>
    /// </summary>
    public static JsonNode Number(double value) =>
        JsonNode.Parse(PythonJson.PythonFloat(value))!;

    /// <summary>
    /// Convert a boxed CLR value into a JSON node, preserving the int/float
    /// distinction the CLR type carries — this is how an attribute's
    /// <c>Default</c> keeps its flavour, since <c>Default = 0</c> and
    /// <c>Default = 0.0</c> must export as <c>0</c> and <c>0.0</c>.
    /// </summary>
    public static JsonNode? FromClr(object? value) => value switch
    {
        null => null,
        JsonNode node => Clone(node),
        bool b => JsonValue.Create(b),
        string s => JsonValue.Create(s),
        sbyte or byte or short or ushort or int or uint or long =>
            Number(Convert.ToInt64(value, CultureInfo.InvariantCulture)),
        ulong u => JsonNode.Parse(u.ToString(CultureInfo.InvariantCulture))!,
        float or double => Number(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
        decimal m => JsonNode.Parse(m.ToString(CultureInfo.InvariantCulture))!,
        Enum e => JsonValue.Create(e.ToString()),
        DateTimeOffset dto => JsonValue.Create(dto.ToUnixTimeSeconds()),
        System.Collections.IEnumerable items =>
            new JsonArray(items.Cast<object?>().Select(FromClr).ToArray()),
        _ => throw new InvalidPayloadException(
            $"cannot represent {value.GetType().Name} as a JSON value"),
    };
}
