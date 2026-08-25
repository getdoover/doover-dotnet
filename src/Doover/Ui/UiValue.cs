using System.Text.Json.Nodes;
using Doover.Tags;
using Doover.Utils;

namespace Doover.Ui;

/// <summary>
/// A numeric slot in UI JSON.
/// <para>
/// UI numbers keep the int-vs-float distinction Python has — <c>0</c> stays
/// <c>0</c> and <c>15.0</c> stays <c>15.0</c> — because the emitted schema is
/// compared byte for byte against pydoover's. The implicit conversions are what
/// carry the flavour: an <c>int</c> literal arrives as an integer and a
/// <c>double</c> literal as a float, with no call-site ceremony.
/// </para>
/// </summary>
public readonly struct UiNumber
{
    private readonly JsonNode? _node;

    private UiNumber(JsonNode node)
    {
        _node = node;
    }

    public static implicit operator UiNumber(int value) => new(JsonUtil.Number(value));

    public static implicit operator UiNumber(long value) => new(JsonUtil.Number(value));

    public static implicit operator UiNumber(double value) => new(JsonUtil.Number(value));

    public static implicit operator UiNumber(float value) => new(JsonUtil.Number(value));

    /// <summary>The node for this number, or <c>null</c> for a default-constructed one.</summary>
    public JsonNode? ToJson() => JsonUtil.Clone(_node);

    public override string ToString() => PythonJson.Dump(_node);
}

/// <summary>How a <see cref="UiValue"/> resolves on the wire.</summary>
public enum UiValueKind
{
    /// <summary>pydoover <c>NotSet</c> — the key is omitted entirely.</summary>
    Missing,

    /// <summary>A literal JSON value.</summary>
    Literal,

    /// <summary>A tag reference (<c>$tag.app().&lt;name&gt;…</c>).</summary>
    TagReference,

    /// <summary>A <c>ui_cmds</c> reference (<c>$cmds.app().&lt;name&gt;</c>).</summary>
    CommandReference,
}

/// <summary>
/// The value slot of a UI element (<c>currentValue</c> on the wire): literal
/// JSON, a <c>$tag.app()</c> reference, a <c>$cmds.app()</c> reference, or
/// missing. Covers what pydoover's <c>normalize_ui_value</c> produces.
/// </summary>
public sealed class UiValue
{
    private readonly JsonNode? _literal;
    private readonly string? _tagName;
    private readonly string? _tagType;
    private readonly JsonNode? _tagDefault;
    private readonly bool _tagHasDefault;
    private readonly string? _reference;

    private UiValue(UiValueKind kind) => Kind = kind;

    private UiValue(JsonNode? literal) : this(UiValueKind.Literal) => _literal = literal;

    private UiValue(string name, string? tagType, JsonNode? tagDefault, bool hasDefault, bool live)
        : this(UiValueKind.TagReference)
    {
        _tagName = name;
        _tagType = tagType;
        _tagDefault = tagDefault;
        _tagHasDefault = hasDefault;
        IsLive = live;
    }

    private UiValue(string reference, UiValueKind kind) : this(kind) => _reference = reference;

    public UiValueKind Kind { get; }

    /// <summary>pydoover <c>NotSet</c> — the element omits the key entirely.</summary>
    public static readonly UiValue Missing = new(UiValueKind.Missing);

    /// <summary>
    /// A literal JSON value. <c>Literal(null)</c> emits
    /// <c>"currentValue": null</c>, matching pydoover's <c>value=None</c>.
    /// </summary>
    public static UiValue Literal(JsonNode? value) => new(JsonUtil.Clone(value));

    /// <summary>
    /// Capture a tag reference from a declared handle — pydoover
    /// <c>_binding_from_tag</c>: name, UI-mapped type, default and live flag.
    /// </summary>
    public static UiValue FromTag(ITag tag) => new(
        tag.Name,
        TagTypes.ToUiTagType(tag.TagType),
        tag.DeclaredDefault,
        tag.HasDefault,
        tag.IsLive);

    /// <summary>
    /// A tag reference built by hand — for a tag this app does not declare
    /// itself.
    /// </summary>
    public static UiValue TagReference(
        string name,
        string? tagType = null,
        JsonNode? declaredDefault = null,
        bool hasDefault = false,
        bool live = false) =>
        new(name, tagType, declaredDefault, hasDefault, live);

    /// <summary>A <c>ui_cmds</c> reference — the default value of interactions.</summary>
    public static UiValue CommandReference(string reference) =>
        new(reference, UiValueKind.CommandReference);

    public bool IsMissing => Kind == UiValueKind.Missing;

    /// <summary>
    /// Whether this is a reference to a live tag (pydoover
    /// <c>_value_is_live</c>) — variables emit <c>"live": true</c> when it is.
    /// </summary>
    public bool IsLive { get; }

    /// <summary>
    /// Whether this is a literal JSON <c>null</c> — pydoover gates a few
    /// emissions on <c>value is not None</c>, which is not the same as
    /// <c>NotSet</c>.
    /// </summary>
    public bool IsLiteralNull => Kind == UiValueKind.Literal && _literal is null;

    /// <summary>
    /// The serialized JSON value, or <c>null</c> when
    /// <see cref="UiValueKind.Missing"/> — in which case the caller omits the
    /// key (pydoover's NotSet filter). Note a literal JSON <c>null</c> also
    /// returns <c>null</c> here; check <see cref="IsMissing"/> to tell them
    /// apart.
    /// </summary>
    public JsonNode? ToJson() => Kind switch
    {
        UiValueKind.Missing => null,
        UiValueKind.Literal => JsonUtil.Clone(_literal),
        UiValueKind.TagReference =>
            JsonValue.Create(TagTypes.TagReference(_tagName!, _tagType, _tagDefault, _tagHasDefault)),
        UiValueKind.CommandReference => JsonValue.Create(_reference),
        _ => null,
    };

    public static implicit operator UiValue(bool value) => Literal(JsonValue.Create(value));

    public static implicit operator UiValue(double value) => Literal(JsonUtil.Number(value));

    public static implicit operator UiValue(long value) => Literal(JsonUtil.Number(value));

    public static implicit operator UiValue(int value) => Literal(JsonUtil.Number(value));

    public static implicit operator UiValue(string value) => Literal(JsonValue.Create(value));

    public static implicit operator UiValue(JsonNode? value) => Literal(value);

    /// <summary>
    /// Python's <c>str()</c> of a JSON value — used for the <c>::default</c>
    /// suffix of an interaction's <c>$cmds.app()</c> reference, which pydoover
    /// builds with an f-string (not <c>json.dumps</c>): <c>True</c>/<c>False</c>/
    /// <c>None</c>, bare strings, and number reprs.
    /// </summary>
    internal static string PythonStr(JsonNode? value)
    {
        if (value is null)
        {
            return "None";
        }

        return value.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.Null => "None",
            System.Text.Json.JsonValueKind.True => "True",
            System.Text.Json.JsonValueKind.False => "False",
            System.Text.Json.JsonValueKind.String => JsonUtil.AsString(value) ?? string.Empty,
            // Containers as interaction defaults are not meaningfully portable
            // (Python's str() of a dict uses single quotes); compact JSON is the
            // closest stable form.
            _ => PythonJson.Dump(value),
        };
    }
}
