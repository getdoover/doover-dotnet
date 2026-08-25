namespace Doover.Config;

/// <summary>
/// Declares one config element on a property, or the schema-level options on a
/// class — the C# spelling of pydoover's <c>config.Integer(...)</c> /
/// <c>config.Enum(...)</c> constructor arguments.
/// <para>
/// The element's <em>kind</em> comes from the property type (int → integer,
/// double → number, bool → boolean, string → string, enum → enum, collection →
/// array, anything else → nested object), so the attribute only carries what
/// the type cannot say. A property needs no attribute at all to become a
/// required element of its natural kind.
/// </para>
/// <para>
/// Optionality follows nullability: <c>double?</c> or <c>string?</c> is
/// pydoover's <c>default=None</c> — optional, exporting <c>"default": null</c> —
/// while a non-nullable property with no <see cref="Default"/> is required.
/// </para>
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Class | AttributeTargets.Struct)]
public sealed class ConfigAttribute : Attribute
{
    /// <summary>
    /// Display title. Defaults to the property name split on word boundaries
    /// (<c>AiPin</c> → <c>"Ai Pin"</c>).
    /// <para>
    /// A custom title must still sanitize back to the element key, because
    /// pydoover derives the key <em>from</em> the title — otherwise a C# and a
    /// Python declaration of the same config would disagree on the key. Set
    /// <see cref="Name"/> as well when the two genuinely differ.
    /// </para>
    /// <para>On a class, this is the root schema's title (pydoover
    /// <c>class MyConfig(Schema, name="…")</c>), defaulting to
    /// <c>"$default"</c>.</para>
    /// </summary>
    public string? Title { get; set; }

    /// <summary>
    /// Explicit key override (the <c>x-name</c> and the deployment-config key).
    /// Skips the title check.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// The element description. Prefer this over an XML doc comment — a doc
    /// comment is not visible to reflection at runtime.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// The declared default; the element becomes optional. The boxed CLR type
    /// decides the JSON flavour, so <c>Default = 0</c> exports <c>0</c> and
    /// <c>Default = 0.0</c> exports <c>0.0</c>.
    /// </summary>
    public object? Default { get; set; }

    /// <summary>
    /// The display title of an array's <em>item</em> element — required on
    /// collection properties (pydoover
    /// <c>config.Array("Volume Curve", element=Point("Volume Curve Point"))</c>).
    /// </summary>
    public string? ItemTitle { get; set; }

    /// <summary><c>x-hidden</c>.</summary>
    public bool Hidden { get; set; }

    /// <summary><c>x-advanced</c>. On a class, the root <c>x-advanced</c>.</summary>
    public bool Advanced { get; set; }

    public bool Deprecated { get; set; }

    /// <summary>
    /// Force <c>x-required: true</c> and emit no <c>default</c>, even on a
    /// nullable property. This is how a <em>conditional</em> field stays
    /// required while it is active: pydoover leaves the element <c>NotSet</c>
    /// when it is inactive, and a nullable property is how that reads in C#.
    /// </summary>
    public bool Required { get; set; }

    public string? Format { get; set; }

    public string? Pattern { get; set; }

    /// <summary>Maximum string length (pydoover <c>config.String(length=…)</c>).</summary>
    public object? Length { get; set; }

    public object? Min { get; set; }

    public object? ExclusiveMin { get; set; }

    public object? Max { get; set; }

    public object? ExclusiveMax { get; set; }

    public object? MultipleOf { get; set; }

    public object? MinItems { get; set; }

    public object? MaxItems { get; set; }

    public object? UniqueItems { get; set; }

    /// <summary>
    /// Make the element <em>conditional</em>: it is only shown (and only
    /// loaded) when the sibling property named here equals
    /// <see cref="ShowIfValue"/> — pydoover
    /// <c>show_if=config.equal(other, value)</c>.
    /// <para>Name the sibling with <c>nameof</c>. A conditional element cannot
    /// control another one.</para>
    /// </summary>
    public string? ShowIf { get; set; }

    /// <summary>
    /// The value <see cref="ShowIf"/>'s controller must equal. It is converted
    /// through the controller's own type, so an enum compares against its choice
    /// string rather than the CLR member name.
    /// </summary>
    public object? ShowIfValue { get; set; }

    /// <summary>
    /// Whether a nested object renders collapsed-capable
    /// (<c>x-collapsible</c>). Class-level only; defaults to true.
    /// </summary>
    public bool Collapsible { get; set; } = true;

    /// <summary>
    /// Whether a nested object starts collapsed (<c>x-defaultCollapsed</c>).
    /// Class-level only.
    /// </summary>
    public bool DefaultCollapsed { get; set; }
}

/// <summary>
/// Overrides the choice string an enum member exports as (pydoover's
/// <c>config.Enum</c> choices) — the C# spelling of
/// <c>#[config(rename = "…")]</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Field)]
public sealed class ConfigChoiceAttribute : Attribute
{
    public ConfigChoiceAttribute(string choice)
    {
        Choice = choice;
    }

    public string Choice { get; }
}

/// <summary>
/// Excludes a property from the config schema. Useful for computed properties
/// on a config class.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ConfigIgnoreAttribute : Attribute;
