using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Tags;

/// <summary>
/// The mapping between a CLR type and its pydoover tag type — the C#
/// counterpart of doover-rs' <c>TagValue</c> trait.
/// <para>
/// Only the types a tag slot can hold are supported: <c>double</c>/<c>float</c>
/// (<c>number</c>), <c>long</c>/<c>int</c> (<c>integer</c>), <c>bool</c>
/// (<c>boolean</c>), <c>string</c> (<c>string</c>), and
/// <see cref="JsonNode"/> for arbitrary JSON (<c>object</c>).
/// </para>
/// </summary>
public static class TagValue<T>
{
    static TagValue()
    {
        var type = typeof(T);
        if (type == typeof(double) || type == typeof(float))
        {
            TagType = "number";
            ToJson = value => JsonUtil.Number(Convert.ToDouble(value));
            FromJson = node => JsonUtil.AsDouble(node) is { } d
                ? (true, (T)Convert.ChangeType(d, type))
                : (false, default!);
        }
        else if (type == typeof(long) || type == typeof(int))
        {
            TagType = "integer";
            ToJson = value => JsonUtil.Number(Convert.ToInt64(value));
            FromJson = node =>
            {
                // JSON doesn't distinguish int from float; accept whole floats
                // like pydoover's `_coerce_tag_value` does for "integer" tags.
                var asLong = JsonUtil.AsLong(node);
                if (asLong is null && JsonUtil.AsDouble(node) is { } d && d == Math.Floor(d))
                {
                    asLong = (long)d;
                }

                return asLong is { } value
                    ? (true, (T)Convert.ChangeType(value, type))
                    : (false, default!);
            };
        }
        else if (type == typeof(bool))
        {
            TagType = "boolean";
            ToJson = value => JsonValue.Create((bool)(object)value!);
            FromJson = node => JsonUtil.AsBool(node) is { } b ? (true, (T)(object)b) : (false, default!);
        }
        else if (type == typeof(string))
        {
            TagType = "string";
            ToJson = value => JsonValue.Create((string?)(object?)value);
            FromJson = node => JsonUtil.AsString(node) is { } s ? (true, (T)(object)s) : (false, default!);
        }
        else if (typeof(JsonNode).IsAssignableFrom(type))
        {
            TagType = "object";
            ToJson = value => JsonUtil.Clone((JsonNode?)(object?)value);
            FromJson = node => node is T typed ? (true, typed) : (false, default!);
        }
        else
        {
            throw new NotSupportedException(
                $"Tag<{type.Name}> is not a supported tag type — use double, long, int, bool, "
                + "string, or JsonNode (pydoover tag types number/integer/boolean/string/object)");
        }
    }

    /// <summary>
    /// The declared tag type (<c>"number"</c>, <c>"integer"</c>,
    /// <c>"boolean"</c>, <c>"string"</c>, <c>"object"</c> — see pydoover
    /// <c>tags.Tag</c>).
    /// </summary>
    public static string TagType { get; } = string.Empty;

    internal static Func<T, JsonNode?> ToJson { get; } = _ => null;

    internal static Func<JsonNode?, (bool Ok, T Value)> FromJson { get; } = _ => (false, default!);
}

/// <summary>Tag-type helpers that do not need the CLR type statically.</summary>
public static class TagTypes
{
    /// <summary>
    /// Map a declared tag type to the type name used in UI tag references —
    /// pydoover <c>ui/declarative.py</c> <c>_TAG_TYPE_MAP</c> (applied by
    /// <c>UITagBinding.__init__</c>, so <c>"integer"</c> tags reference as
    /// <c>"number"</c>).
    /// </summary>
    public static string ToUiTagType(string tagType) => tagType switch
    {
        "integer" or "float" => "number",
        "bool" => "boolean",
        "list" => "array",
        "dict" => "object",
        _ => tagType,
    };

    /// <summary>
    /// Build the <c>$tag.app().&lt;name&gt;[:&lt;type&gt;[:&lt;default&gt;]]</c>
    /// reference string — pydoover <c>UITagBinding.to_lookup()</c>.
    /// <para>
    /// <paramref name="hasDefault"/> false is pydoover's <c>_MISSING</c> (no
    /// default declared); true with a <c>null</c> default is a declared
    /// <c>default=None</c> and serializes as <c>:null</c>.
    /// </para>
    /// </summary>
    public static string TagReference(
        string name,
        string? tagType,
        JsonNode? declaredDefault,
        bool hasDefault)
    {
        var reference = $"$tag.app().{name}";
        if (tagType is not null)
        {
            reference += $":{tagType}";
        }

        if (hasDefault)
        {
            if (tagType is null)
            {
                reference += ":string";
            }

            // Python `json.dumps(value, separators=(',', ':'))`.
            reference += ":" + PythonJson.Dump(declaredDefault);
        }

        return reference;
    }
}
