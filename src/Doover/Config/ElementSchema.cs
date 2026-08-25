using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Config;

/// <summary>
/// A comparison operator for a conditional config element (pydoover
/// <c>config.Comparator</c>). Equality is the only operator the schema format
/// defines so far.
/// </summary>
public enum Comparator
{
    Equal,
}

/// <summary>
/// A condition controlling whether a config element is active (pydoover
/// <c>config.Condition</c>, built there by <c>config.equal()</c>).
/// <para>
/// The controller is named by its <c>x-name</c>. pydoover also accepts the
/// <c>ConfigElement</c> object itself and resolves it back to a name by
/// identity; there is nothing to resolve here, so the name is the only form.
/// </para>
/// </summary>
public sealed class Condition
{
    public Condition(string element, JsonNode? value, Comparator comparator = Comparator.Equal)
    {
        Element = element;
        Value = value;
        Comparator = comparator;
    }

    /// <summary><c>x-name</c> of the element this one depends on.</summary>
    public string Element { get; }

    public Comparator Comparator { get; }

    public JsonNode? Value { get; }

    /// <summary>Show the element when <c>element</c> equals <c>value</c>.</summary>
    public static Condition Equal(string element, JsonNode? value) => new(element, value);

    /// <summary>
    /// The <c>if</c> branch's test on the controlling property (pydoover
    /// <c>_condition_schema</c>).
    /// </summary>
    internal JsonObject ToTest() => new() { ["const"] = JsonUtil.Clone(Value) };

    /// <summary>
    /// Whether this condition holds for a given actual value (pydoover
    /// <c>_condition_matches</c>). A <c>null</c> <paramref name="actual"/> with
    /// <paramref name="present"/> false is pydoover's <c>NotSet</c> — an element
    /// with no default never satisfies a condition.
    /// </summary>
    internal bool Matches(JsonNode? actual, bool present) =>
        present && JsonUtil.PythonEquals(actual, Value);

    internal bool SameAs(Condition other) =>
        Element == other.Element
        && Comparator == other.Comparator
        && JsonUtil.PythonEquals(Value, other.Value);
}

/// <summary>
/// Numeric constraints shared by integer and number elements (pydoover
/// <c>config.Integer</c> / <c>config.Number</c> kwargs).
/// </summary>
public sealed class NumericBounds
{
    public JsonNode? Minimum { get; set; }

    public JsonNode? ExclusiveMinimum { get; set; }

    public JsonNode? Maximum { get; set; }

    public JsonNode? ExclusiveMaximum { get; set; }

    public JsonNode? MultipleOf { get; set; }
}

/// <summary>String constraints (pydoover <c>config.String</c> kwargs).</summary>
public sealed class StringBounds
{
    public long? Length { get; set; }

    public string? Pattern { get; set; }
}

/// <summary>The element's JSON type, one per pydoover <c>ConfigElement</c> subclass.</summary>
public enum ElementKind
{
    Integer,
    Number,
    Boolean,
    String,
    Enum,
    Array,
    Object,
}

/// <summary>
/// One config element — the runtime counterpart of a pydoover
/// <c>ConfigElement</c> instance.
/// <para>
/// <see cref="ToJson"/> is the byte-format source of truth: it must reproduce
/// pydoover's JSON-Schema draft-2020-12 emission exactly, key order included.
/// The <see cref="ConfigAttribute"/> reflection builds these; they can also be
/// constructed by hand as a dynamic-schema escape hatch.
/// </para>
/// <para>Key-order rules ported from <c>ConfigElement.to_dict()</c>:</para>
/// <list type="bullet">
/// <item>Base order: <c>title, x-name, x-hidden, [format], type, x-required,
/// [description], [default], [x-position], [deprecated], [x-advanced]</c>, then
/// subclass extras.</item>
/// <item><c>Enum.to_dict()</c> prepends <c>"enum"</c> FIRST
/// (<c>{"enum": …, **super().to_dict()}</c>).</item>
/// <item>Integer/Number append <c>minimum, exclusiveMinimum, maximum,
/// exclusiveMaximum, multipleOf</c>; String appends <c>length, pattern</c>;
/// Array appends <c>items, minItems, maxItems, uniqueItems</c>; Object appends
/// <c>properties, additionalElements, required, x-collapsible,
/// x-defaultCollapsed</c>.</item>
/// <item>An element is required iff it has no default (pydoover's
/// <c>NotSet</c>), unless explicitly overridden. Optional elements get
/// <c>"type": [T, "null"]</c> and <c>x-required: false</c>.</item>
/// </list>
/// </summary>
public sealed class ElementSchema
{
    private ElementSchema(string title, string name, ElementKind kind)
    {
        Title = title;
        Name = name;
        Kind = kind;
    }

    /// <summary>Display title (pydoover <c>display_name</c>).</summary>
    public string Title { get; set; }

    /// <summary>
    /// The <c>x-name</c> — also the JSON key in <c>properties</c> and in
    /// deployment config data.
    /// </summary>
    public string Name { get; set; }

    public ElementKind Kind { get; }

    /// <summary><c>x-hidden</c>.</summary>
    public bool Hidden { get; set; }

    public string? Format { get; set; }

    /// <summary>
    /// Explicit required override (pydoover's <c>required=</c> kwarg).
    /// <c>null</c> derives required-ness from <see cref="Default"/>.
    /// </summary>
    public bool? Required { get; set; }

    public string? Description { get; set; }

    /// <summary>
    /// Whether a default was declared at all. <c>false</c> is pydoover's
    /// <c>NotSet</c> (the element is required and emits no <c>default</c> key);
    /// <c>true</c> with a <c>null</c> <see cref="Default"/> is a Python
    /// <c>default=None</c>, which IS emitted as <c>"default": null</c>.
    /// </summary>
    public bool HasDefault { get; private set; }

    private JsonNode? _default;

    /// <summary>
    /// The declared default. Assigning (even <c>null</c>) sets
    /// <see cref="HasDefault"/>; call <see cref="ClearDefault"/> for pydoover's
    /// <c>NotSet</c>.
    /// </summary>
    public JsonNode? Default
    {
        get => _default;
        set
        {
            _default = value;
            HasDefault = true;
        }
    }

    /// <summary>Drop the declared default — back to pydoover's <c>NotSet</c>.</summary>
    public void ClearDefault()
    {
        _default = null;
        HasDefault = false;
    }

    /// <summary>
    /// <c>x-position</c>. Top-level schema elements are 0-based; Object children
    /// are 1-based; Array item elements have no position.
    /// </summary>
    public int? Position { get; set; }

    public bool? Deprecated { get; set; }

    public bool? Advanced { get; set; }

    /// <summary>
    /// When set, this element is <em>conditional</em>: it moves out of the
    /// object's <c>properties</c>/<c>required</c> and into an <c>allOf</c>
    /// <c>if</c>/<c>then</c> branch keyed on another element's value (pydoover's
    /// <c>show_if=config.equal(...)</c>).
    /// </summary>
    public Condition? ShowIf { get; set; }

    public NumericBounds Numeric { get; } = new();

    public StringBounds Strings { get; } = new();

    /// <summary>Enum choices (<see cref="ElementKind.Enum"/> only).</summary>
    public IReadOnlyList<JsonNode?> Choices { get; private set; } = [];

    /// <summary>
    /// pydoover <c>config.Enum</c>: <c>"string"</c> if every choice is a string,
    /// <c>"number"</c> if every choice is a float, otherwise no <c>type</c> key
    /// at all.
    /// </summary>
    private string? _enumType;

    /// <summary>The item element of an array.</summary>
    public ElementSchema? Items { get; private set; }

    public long? MinItems { get; set; }

    public long? MaxItems { get; set; }

    public bool? UniqueItems { get; set; }

    /// <summary>The child elements of an object.</summary>
    public IList<ElementSchema> Properties { get; private set; } = new List<ElementSchema>();

    /// <summary>pydoover allows a bool or a schema dict here; default <c>true</c>.</summary>
    public JsonNode? AdditionalElements { get; set; } = JsonValue.Create(true);

    public bool Collapsible { get; set; } = true;

    public bool DefaultCollapsed { get; set; }

    public static ElementSchema Integer(string title, string name) => new(title, name, ElementKind.Integer);

    public static ElementSchema Number(string title, string name) => new(title, name, ElementKind.Number);

    public static ElementSchema Boolean(string title, string name) => new(title, name, ElementKind.Boolean);

    public static ElementSchema String(string title, string name) => new(title, name, ElementKind.String);

    /// <summary>
    /// An enum element. The <c>type</c> is derived from the choices exactly like
    /// pydoover: all strings → <c>"string"</c>, all floats → <c>"number"</c>,
    /// otherwise no type key.
    /// </summary>
    public static ElementSchema Enumeration(string title, string name, IEnumerable<JsonNode?> choices)
    {
        var list = choices.Select(JsonUtil.Clone).ToList();
        var element = new ElementSchema(title, name, ElementKind.Enum) { Choices = list };
        if (list.Count > 0 && list.All(c => c?.GetValueKind() == System.Text.Json.JsonValueKind.String))
        {
            element._enumType = "string";
        }
        else if (list.Count > 0 && list.All(IsFloat))
        {
            element._enumType = "number";
        }

        return element;
    }

    private static bool IsFloat(JsonNode? node) =>
        node is JsonValue value
        && value.GetValueKind() == System.Text.Json.JsonValueKind.Number
        && !value.TryGetValue<long>(out _);

    public static ElementSchema Array(string title, string name, ElementSchema items) =>
        new(title, name, ElementKind.Array) { Items = items };

    public static ElementSchema Object(string title, string name, IEnumerable<ElementSchema> properties) =>
        new(title, name, ElementKind.Object) { Properties = properties.ToList() };

    /// <summary>
    /// Required iff no default, unless explicitly overridden (pydoover
    /// <c>ConfigElement.required</c>).
    /// </summary>
    public bool IsRequired => Required ?? !HasDefault;

    /// <summary>The JSON-Schema <c>type</c> string (pydoover <c>ConfigElement._type</c>).</summary>
    public string? TypeName => Kind switch
    {
        ElementKind.Integer => "integer",
        ElementKind.Number => "number",
        ElementKind.Boolean => "boolean",
        ElementKind.String => "string",
        ElementKind.Enum => _enumType,
        ElementKind.Array => "array",
        ElementKind.Object => "object",
        _ => null,
    };

    /// <summary>
    /// Whether this element is <em>active</em> for a given config object — i.e.
    /// its <see cref="ShowIf"/> condition holds (pydoover
    /// <c>_condition_matches</c>).
    /// <para>
    /// An unconditional element is always active. A conditional one reads its
    /// controller's value from <paramref name="data"/>, falling back to that
    /// controller's declared default from <paramref name="siblings"/>; with
    /// neither (pydoover's <c>NotSet</c>) the condition does not hold, so the
    /// element stays inactive.
    /// </para>
    /// </summary>
    public bool ConditionHolds(JsonNode? data, IReadOnlyList<ElementSchema> siblings)
    {
        if (ShowIf is not { } condition)
        {
            return true;
        }

        if (data is JsonObject obj && obj.TryGetPropertyValue(condition.Element, out var fromData))
        {
            return condition.Matches(fromData, present: true);
        }

        var controller = siblings.FirstOrDefault(el => el.Name == condition.Element);
        return controller is not null
            && condition.Matches(controller.Default, present: controller.HasDefault);
    }

    /// <summary>
    /// Emit this element exactly like pydoover <c>ConfigElement.to_dict()</c>
    /// (<see cref="JsonObject"/> preserves insertion order, which is what makes
    /// the key order match).
    /// </summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject();

        // Enum.to_dict() is `{"enum": choices, **super().to_dict()}` — the
        // enum key lands first.
        if (Kind == ElementKind.Enum)
        {
            json["enum"] = new JsonArray(Choices.Select(JsonUtil.Clone).ToArray());
        }

        json["title"] = Title;
        json["x-name"] = Name;
        json["x-hidden"] = Hidden;

        if (Format is not null)
        {
            json["format"] = Format;
        }

        var required = IsRequired;
        if (TypeName is { } typeName)
        {
            // Note: the JSON-Schema nullable type is the STRING "null", not a
            // JSON null.
            json["type"] = required
                ? typeName
                : new JsonArray(typeName, "null");
        }

        json["x-required"] = required;

        if (Description is not null)
        {
            json["description"] = Description;
        }

        if (HasDefault)
        {
            json["default"] = JsonUtil.Clone(Default);
        }

        if (Position is { } position)
        {
            json["x-position"] = position;
        }

        if (Deprecated is { } deprecated)
        {
            json["deprecated"] = deprecated;
        }

        if (Advanced is { } advanced)
        {
            json["x-advanced"] = advanced;
        }

        switch (Kind)
        {
            case ElementKind.Integer:
            case ElementKind.Number:
                AddIfSet(json, "minimum", Numeric.Minimum);
                AddIfSet(json, "exclusiveMinimum", Numeric.ExclusiveMinimum);
                AddIfSet(json, "maximum", Numeric.Maximum);
                AddIfSet(json, "exclusiveMaximum", Numeric.ExclusiveMaximum);
                AddIfSet(json, "multipleOf", Numeric.MultipleOf);
                break;

            case ElementKind.String:
                if (Strings.Length is { } length)
                {
                    json["length"] = length;
                }

                if (Strings.Pattern is { } pattern)
                {
                    json["pattern"] = pattern;
                }

                break;

            case ElementKind.Array:
                json["items"] = Items?.ToJson() ?? new JsonObject();
                if (MinItems is { } minItems)
                {
                    json["minItems"] = minItems;
                }

                if (MaxItems is { } maxItems)
                {
                    json["maxItems"] = maxItems;
                }

                if (UniqueItems is { } uniqueItems)
                {
                    json["uniqueItems"] = uniqueItems;
                }

                break;

            case ElementKind.Object:
                var built = ObjectSchema.Build(Properties);
                json["properties"] = built.Properties;
                json["additionalElements"] = JsonUtil.Clone(AdditionalElements);
                json["required"] = built.Required;
                if (built.AllOf.Count > 0)
                {
                    json["allOf"] = built.AllOf;
                }

                json["x-collapsible"] = Collapsible;
                json["x-defaultCollapsed"] = DefaultCollapsed;
                break;
        }

        return json;
    }

    private static void AddIfSet(JsonObject json, string key, JsonNode? value)
    {
        if (value is not null)
        {
            json[key] = JsonUtil.Clone(value);
        }
    }

    public override string ToString() => $"{Kind} {Name} ({Title})";
}

/// <summary>The <c>properties</c>, <c>required</c> and <c>allOf</c> of one object level.</summary>
internal sealed record ObjectSchema(JsonObject Properties, JsonArray Required, JsonArray AllOf)
{
    /// <summary>
    /// Split a list of elements into plain properties and conditional
    /// <c>allOf</c> branches — pydoover <c>_build_object_schema</c>, used by both
    /// the root schema and every nested Object.
    /// <para>
    /// A conditional element does <em>not</em> appear in the object's own
    /// <c>properties</c>/<c>required</c>; it lives in the <c>then</c> of an
    /// <c>if</c>/<c>then</c> pair keyed on its controller. Elements sharing a
    /// controller <em>and</em> a condition share one branch, in declaration
    /// order, so <c>sensor_type == "Radar"</c> produces a single branch holding
    /// every radar-only field.
    /// </para>
    /// <para>
    /// Misuse — an unknown controller, a self-dependency, or depending on an
    /// element that is itself conditional — throws, as pydoover raises
    /// <c>ValueError</c>. These are declaration errors, not runtime conditions.
    /// </para>
    /// </summary>
    internal static ObjectSchema Build(IEnumerable<ElementSchema> elements)
    {
        var list = elements as IReadOnlyList<ElementSchema> ?? elements.ToList();
        var properties = new JsonObject();
        var required = new JsonArray();
        // A list, not a dictionary, to keep pydoover's declaration ordering of
        // the branches.
        var groups = new List<(ElementSchema Controller, Condition Condition, List<ElementSchema> Members)>();

        foreach (var element in list)
        {
            if (element.ShowIf is not { } condition)
            {
                properties[element.Name] = element.ToJson();
                if (element.IsRequired)
                {
                    required.Add(element.Name);
                }

                continue;
            }

            var controller = list.FirstOrDefault(el => el.Name == condition.Element)
                ?? throw new InvalidOperationException(
                    $"conditional config element '{element.Name}' references unknown element "
                    + $"'{condition.Element}'");

            if (controller.Name == element.Name)
            {
                throw new InvalidOperationException(
                    $"config element '{element.Name}' cannot depend on itself");
            }

            if (controller.ShowIf is not null)
            {
                throw new InvalidOperationException(
                    $"config element '{element.Name}' cannot depend on conditional element "
                    + $"'{controller.Name}'");
            }

            var group = groups.FirstOrDefault(g =>
                ReferenceEquals(g.Controller, controller) && g.Condition.SameAs(condition));
            if (group.Members is not null)
            {
                group.Members.Add(element);
            }
            else
            {
                groups.Add((controller, condition, [element]));
            }
        }

        var allOf = new JsonArray();
        foreach (var (controller, condition, members) in groups)
        {
            var thenProperties = new JsonObject();
            foreach (var member in members)
            {
                thenProperties[member.Name] = member.ToJson();
            }

            var then = new JsonObject { ["properties"] = thenProperties };
            var thenRequired = new JsonArray(
                members.Where(m => m.IsRequired).Select(m => (JsonNode?)m.Name).ToArray());
            if (thenRequired.Count > 0)
            {
                then["required"] = thenRequired;
            }

            var ifSchema = new JsonObject
            {
                ["properties"] = new JsonObject { [controller.Name] = condition.ToTest() },
            };

            // JSON Schema's `properties` matches when the property is absent.
            // That is correct only when the controller's effective default also
            // satisfies the condition; otherwise require the controller to
            // exist, or the branch would fire on a config that omits it.
            if (!condition.Matches(controller.Default, controller.HasDefault))
            {
                ifSchema["required"] = new JsonArray(controller.Name);
            }

            allOf.Add(new JsonObject { ["if"] = ifSchema, ["then"] = then });
        }

        return new ObjectSchema(properties, required, allOf);
    }
}

/// <summary>The whole application config schema — pydoover <c>config.Schema</c>.</summary>
public sealed class SchemaModel
{
    /// <summary>Root <c>title</c>; pydoover defaults this to <c>"$default"</c>.</summary>
    public string? Title { get; set; }

    /// <summary>
    /// Root <c>x-advanced</c> (pydoover <c>Schema</c> subclass <c>advanced=</c>
    /// kwarg); omitted when <c>null</c>.
    /// </summary>
    public bool? Advanced { get; set; }

    public IList<ElementSchema> Elements { get; } = new List<ElementSchema>();

    /// <summary>
    /// Append an element. If the element has no position yet, it is assigned the
    /// next 0-based slot (pydoover <c>Schema.add_element</c>).
    /// </summary>
    public SchemaModel Add(ElementSchema element)
    {
        element.Position ??= Elements.Count;
        Elements.Add(element);
        return this;
    }

    /// <summary>Emit the root JSON Schema exactly like pydoover <c>Schema.to_schema()</c>.</summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$id"] = string.Empty,
            ["title"] = Title ?? "$default",
            ["type"] = "object",
        };

        var built = ObjectSchema.Build((IReadOnlyList<ElementSchema>)Elements);
        json["properties"] = built.Properties;
        json["additionalElements"] = true;
        json["required"] = built.Required;
        if (built.AllOf.Count > 0)
        {
            json["allOf"] = built.AllOf;
        }

        if (Advanced is { } advanced)
        {
            json["x-advanced"] = advanced;
        }

        return json;
    }
}
