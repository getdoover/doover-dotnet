using System.Text.Json.Nodes;
using Doover.Config;
using Doover.Utils;

namespace Doover.Ui;

/// <summary>
/// One UI element — the counterpart of a pydoover <c>ui.Element</c>.
/// <para>
/// Nullable properties model pydoover's <c>NotSet</c>: an unset field omits its
/// key. <see cref="ToJson"/> must reproduce the corresponding pydoover
/// <c>to_dict()</c> byte for byte, key order included.
/// </para>
/// </summary>
public abstract class UiElement
{
    /// <summary>pydoover <c>VALID_NAME_RE = ^[0-9a-zA-Z_]+$</c>.</summary>
    internal static void ValidateElementName(string name)
    {
        var valid = name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
        if (!valid)
        {
            throw new ArgumentException(
                $"invalid UI element name: \"{name}\". Must be [a-zA-Z0-9_]", nameof(name));
        }
    }

    protected UiElement(string displayName, bool? showActivity)
    {
        DisplayName = displayName;
        var name = ConfigNaming.SanitizeDisplayName(displayName);
        ValidateElementName(name);
        Name = name;
        ShowActivity = showActivity;
        Hidden = JsonValue.Create(false);
    }

    /// <summary>
    /// The element name — the key under the <c>uiApplication</c> children map.
    /// Defaults to <c>sanitize_display_name(displayName)</c>, e.g.
    /// <c>"Level"</c> → <c>"level"</c>.
    /// </summary>
    public string Name { get; set; }

    public string DisplayName { get; set; }

    public JsonNode? IsAvailable { get; set; }

    public string? HelpString { get; set; }

    public string? VerboseString { get; set; }

    /// <summary>
    /// <c>true</c> for plain elements and variables; interactions default this
    /// to unset (pydoover <c>Interaction.__init__</c> overrides it to
    /// <c>NotSet</c>).
    /// </summary>
    public bool? ShowActivity { get; set; }

    /// <summary>A <see cref="Widget"/> string like <c>"radialGauge"</c>.</summary>
    public string? Form { get; set; }

    public string? Graphic { get; set; }

    public string? Layout { get; set; }

    public string? ComponentUrl { get; set; }

    /// <summary>Assigned by <see cref="UiTree.AssignPositions"/> when unset.</summary>
    public long? Position { get; set; }

    public JsonNode? Conditions { get; set; }

    /// <summary>
    /// Emitted as a bare bool by default (<c>false</c>); pydoover also allows tag
    /// reference strings here.
    /// </summary>
    public JsonNode? Hidden { get; set; }

    public string? Units { get; set; }

    public string? Icon { get; set; }

    public string? Colour { get; set; }

    /// <summary>
    /// Whether this element accepts commands (pydoover <c>Interaction</c>
    /// subclasses). The runtime only dispatches <c>ui_cmds</c> commands whose
    /// method matches an interaction's name.
    /// </summary>
    public virtual bool IsInteraction => false;

    /// <summary>
    /// The nested child elements of a container (pydoover <c>Container</c>
    /// subclasses); empty for leaf elements.
    /// </summary>
    public virtual IReadOnlyList<UiElement> NestedChildren => [];

    /// <summary>
    /// Remove a nested child by name, recursing (pydoover
    /// <c>Container.remove_children</c>); a no-op for leaf elements.
    /// </summary>
    public virtual void RemoveNestedChild(string name)
    {
    }

    /// <summary>
    /// Serialize exactly like the pydoover <c>to_dict()</c> of the counterpart
    /// element class, including key order.
    /// </summary>
    public abstract JsonObject ToJson();

    /// <summary>
    /// Assign a position only when none was declared (pydoover's global position
    /// counter applies exactly this way).
    /// </summary>
    internal void SetPositionIfUnset(long position) => Position ??= position;

    /// <summary>
    /// The base key order of pydoover <c>Element.to_dict()</c>, with its
    /// None/NotSet filter applied. Subclass extras are appended by the caller.
    /// </summary>
    protected JsonObject BaseJson(string type)
    {
        var json = new JsonObject
        {
            ["name"] = Name,
            ["type"] = type,
            ["displayString"] = DisplayName,
        };

        AddIfSet(json, "isAvailable", IsAvailable);
        AddIfSet(json, "helpString", HelpString);
        AddIfSet(json, "verboseString", VerboseString);
        if (ShowActivity is { } showActivity)
        {
            json["showActivity"] = showActivity;
        }

        AddIfSet(json, "form", Form);
        AddIfSet(json, "graphic", Graphic);
        AddIfSet(json, "layout", Layout);
        AddIfSet(json, "componentUrl", ComponentUrl);
        if (Position is { } position)
        {
            json["position"] = position;
        }

        AddIfSet(json, "conditions", Conditions);
        AddIfSet(json, "hidden", Hidden);
        AddIfSet(json, "units", Units);
        AddIfSet(json, "icon", Icon);
        AddIfSet(json, "colour", Colour);
        return json;
    }

    private protected static void AddIfSet(JsonObject json, string key, JsonNode? value)
    {
        if (value is not null)
        {
            json[key] = JsonUtil.Clone(value);
        }
    }

    private protected static void AddIfSet(JsonObject json, string key, string? value)
    {
        if (value is not null)
        {
            json[key] = value;
        }
    }

    public override string ToString() => $"{GetType().Name}('{Name}')";
}

/// <summary>
/// The fluent builder surface every element shares. The self type parameter is
/// what lets <c>NumericVariable.Units("%").Form(Widget.Radial)</c> chain without
/// losing the concrete type.
/// </summary>
public abstract class UiElement<TSelf> : UiElement
    where TSelf : UiElement<TSelf>
{
    protected UiElement(string displayName, bool? showActivity) : base(displayName, showActivity)
    {
    }

    private TSelf Self => (TSelf)this;

    /// <summary>Override the derived element name (pydoover <c>name=</c> kwarg).</summary>
    public TSelf WithName(string name)
    {
        ValidateElementName(name);
        Name = name;
        return Self;
    }

    /// <summary>Declare an explicit position (skips the auto counter).</summary>
    public TSelf WithPosition(long position)
    {
        Position = position;
        return Self;
    }

    public TSelf WithHidden(bool hidden)
    {
        Hidden = JsonValue.Create(hidden);
        return Self;
    }

    /// <summary>Hide the element by tag reference rather than a fixed flag.</summary>
    public TSelf WithHidden(UiValue hidden)
    {
        Hidden = hidden.ToJson();
        return Self;
    }

    public TSelf WithUnits(string units)
    {
        Units = units;
        return Self;
    }

    public TSelf WithHelpString(string helpString)
    {
        HelpString = helpString;
        return Self;
    }

    public TSelf WithVerboseString(string verboseString)
    {
        VerboseString = verboseString;
        return Self;
    }

    public TSelf WithShowActivity(bool showActivity)
    {
        ShowActivity = showActivity;
        return Self;
    }

    /// <summary>A <see cref="Widget"/> string like <c>"radialGauge"</c>.</summary>
    public TSelf WithForm(string form)
    {
        Form = form;
        return Self;
    }

    public TSelf WithGraphic(string graphic)
    {
        Graphic = graphic;
        return Self;
    }

    public TSelf WithLayout(string layout)
    {
        Layout = layout;
        return Self;
    }

    public TSelf WithComponentUrl(string url)
    {
        ComponentUrl = url;
        return Self;
    }

    public TSelf WithConditions(JsonNode? conditions)
    {
        Conditions = JsonUtil.Clone(conditions);
        return Self;
    }

    public TSelf WithIsAvailable(bool isAvailable)
    {
        IsAvailable = JsonValue.Create(isAvailable);
        return Self;
    }

    public TSelf WithIcon(string icon)
    {
        Icon = icon;
        return Self;
    }

    public TSelf WithColour(string colour)
    {
        Colour = colour;
        return Self;
    }
}
