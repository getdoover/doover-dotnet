using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Config;

/// <summary>
/// The config of an application that has none — the C# stand-in for
/// doover-rs' <c>type Config = ()</c>. Its schema is empty, so nothing is
/// exported and nothing is demanded of the deployment.
/// </summary>
public sealed class NoConfig;

/// <summary>
/// pydoover <c>config.ApplicationPosition()</c> — a hidden integer that always
/// exports under the key <c>dv_app_position</c> (the property name does
/// <em>not</em> control the key, matching Python where any attribute name maps
/// to <c>name="dv_app_position"</c>), with default <c>100</c> and
/// <c>minimum: 0</c>.
/// </summary>
public readonly record struct ApplicationPosition(long Value) : IConfigElementType
{
    public static ElementSchema CreateConfigElement(string title, string name)
    {
        var element = ElementSchema.Integer("Position", "dv_app_position");
        element.Hidden = true;
        element.Description =
            "Position of Application in UI Structure. Smaller numbers are closer to the top.";
        element.Default = JsonUtil.Number(100);
        element.Numeric.Minimum = JsonUtil.Number(0);
        return element;
    }

    public static object? ReadConfigValue(JsonNode? value) =>
        new ApplicationPosition(JsonUtil.AsLong(value) ?? 100);

    public JsonNode? WriteConfigValue() => JsonUtil.Number(Value);

    public static implicit operator long(ApplicationPosition position) => position.Value;
}

/// <summary>
/// pydoover <c>config.ApplicationDefaultOpen()</c> — a hidden boolean under
/// <c>dv_app_default_open</c> with <c>default: null</c> (unset means "dynamic on
/// the number of apps installed").
/// </summary>
public readonly record struct ApplicationDefaultOpen(bool? Value) : IConfigElementType
{
    public static ElementSchema CreateConfigElement(string title, string name)
    {
        var element = ElementSchema.Boolean("Default Open", "dv_app_default_open");
        element.Hidden = true;
        element.Description =
            "Whether the application is default open in the UI. By default this is not set - "
            + "which makes it dynamic on the number of apps installed.";
        element.Default = null;
        return element;
    }

    public static object? ReadConfigValue(JsonNode? value) =>
        new ApplicationDefaultOpen(JsonUtil.AsBool(value));

    public JsonNode? WriteConfigValue() => Value is { } v ? JsonValue.Create(v) : null;
}

/// <summary>
/// pydoover <c>config.ApplicationInterpreterHidden()</c> — an advanced boolean
/// under <c>interpreter_hidden</c> (default <c>false</c>) controlling whether
/// the app is hidden in the interpreter.
/// <para>
/// This is the key a declarative UI's <c>hidden</c> root reference resolves
/// against, so an app that wants the interpreter to be able to hide it declares
/// this element.
/// </para>
/// </summary>
public readonly record struct ApplicationInterpreterHidden(bool Value) : IConfigElementType
{
    public static ElementSchema CreateConfigElement(string title, string name)
    {
        var element = ElementSchema.Boolean("Interpreter Hidden", "interpreter_hidden");
        element.Advanced = true;
        element.Description = "Whether the application is hidden in the interpreter.";
        element.Default = JsonValue.Create(false);
        return element;
    }

    public static object? ReadConfigValue(JsonNode? value) =>
        new ApplicationInterpreterHidden(JsonUtil.AsBool(value) ?? false);

    public JsonNode? WriteConfigValue() => JsonValue.Create(Value);

    public static implicit operator bool(ApplicationInterpreterHidden hidden) => hidden.Value;
}

/// <summary>
/// pydoover <c>config.ApplicationFullWidth()</c> — an advanced boolean under
/// <c>interpreter_full_width</c> (default <c>false</c>): whether the
/// application spans the full width of the interpreter.
/// </summary>
public readonly record struct ApplicationFullWidth(bool Value) : IConfigElementType
{
    public static ElementSchema CreateConfigElement(string title, string name)
    {
        var element = ElementSchema.Boolean("Full Width", "interpreter_full_width");
        element.Advanced = true;
        element.Description = "Whether the application spans the full width of the interpreter.";
        element.Default = JsonValue.Create(false);
        return element;
    }

    public static object? ReadConfigValue(JsonNode? value) =>
        new ApplicationFullWidth(JsonUtil.AsBool(value) ?? false);

    public JsonNode? WriteConfigValue() => JsonValue.Create(Value);

    public static implicit operator bool(ApplicationFullWidth fullWidth) => fullWidth.Value;
}

/// <summary>
/// pydoover <c>config.ApplicationCockpitVisible()</c> — an advanced boolean
/// under <c>cockpit_visible</c> (default <c>false</c>): whether the
/// application's custom widgets are visible in a Cockpit tab.
/// </summary>
public readonly record struct ApplicationCockpitVisible(bool Value) : IConfigElementType
{
    public static ElementSchema CreateConfigElement(string title, string name)
    {
        var element = ElementSchema.Boolean("Cockpit Visible", "cockpit_visible");
        element.Advanced = true;
        element.Description =
            "Whether the application's custom widgets are visible in a Cockpit tab.";
        element.Default = JsonValue.Create(false);
        return element;
    }

    public static object? ReadConfigValue(JsonNode? value) =>
        new ApplicationCockpitVisible(JsonUtil.AsBool(value) ?? false);

    public JsonNode? WriteConfigValue() => JsonValue.Create(Value);

    public static implicit operator bool(ApplicationCockpitVisible visible) => visible.Value;
}

/// <summary>
/// pydoover <c>config.Application</c> — a string element rendered as an
/// application picker (<c>format: doover-resource-application</c>).
/// </summary>
public readonly record struct ApplicationRef(string Value) : IConfigElementType
{
    public static ElementSchema CreateConfigElement(string title, string name)
    {
        var element = ElementSchema.String(title, name);
        element.Description = "Application";
        element.Format = "doover-resource-application";
        return element;
    }

    public static object? ReadConfigValue(JsonNode? value) =>
        new ApplicationRef(JsonUtil.AsString(value) ?? string.Empty);

    public JsonNode? WriteConfigValue() => JsonValue.Create(Value);

    public override string ToString() => Value;
}

/// <summary>
/// pydoover <c>config.Device</c> — a string element rendered as a device picker
/// (<c>pattern: \d+</c>, <c>format: doover-resource-device</c>).
/// </summary>
public readonly record struct DeviceRef(string Value) : IConfigElementType
{
    public static ElementSchema CreateConfigElement(string title, string name)
    {
        var element = ElementSchema.String(title, name);
        element.Description = "Device ID";
        element.Format = "doover-resource-device";
        element.Strings.Pattern = @"\d+";
        return element;
    }

    public static object? ReadConfigValue(JsonNode? value) =>
        new DeviceRef(JsonUtil.AsString(value) ?? string.Empty);

    public JsonNode? WriteConfigValue() => JsonValue.Create(Value);

    public override string ToString() => Value;
}

/// <summary>
/// pydoover <c>config.Group</c> — a string element rendered as a group picker
/// (<c>pattern: \d+</c>, <c>format: doover-resource-group</c>).
/// </summary>
public readonly record struct GroupRef(string Value) : IConfigElementType
{
    public static ElementSchema CreateConfigElement(string title, string name)
    {
        var element = ElementSchema.String(title, name);
        element.Description = "Group ID";
        element.Format = "doover-resource-group";
        element.Strings.Pattern = @"\d+";
        return element;
    }

    public static object? ReadConfigValue(JsonNode? value) =>
        new GroupRef(JsonUtil.AsString(value) ?? string.Empty);

    public JsonNode? WriteConfigValue() => JsonValue.Create(Value);

    public override string ToString() => Value;
}

/// <summary>
/// pydoover <c>config.TagRef</c> — a reference to a tag published by
/// <strong>another</strong> application, the config half of cross-app (remote)
/// tag resolution. Declare it as a property on your config class; the operator
/// picks which app + tag it points at, and at runtime you resolve it into a
/// <see cref="Tags.RemoteTag{T}"/>.
/// <para>
/// It exports as an Object with <c>format: doover-tag-reference</c> and four
/// sub-fields, matching pydoover so the same operator UI renders it:
/// <c>reference_name</c> (a local handle, hidden, defaulting to the field name),
/// <c>agent_id</c>, <c>app_name</c> and <c>tag_name</c>.
/// </para>
/// </summary>
public sealed class TagRef : IConfigElementType
{
    /// <summary>Local handle for this reference (pydoover <c>reference_name</c>).</summary>
    public string ReferenceName { get; set; } = string.Empty;

    /// <summary>
    /// Agent that owns the upstream tag; <c>null</c> means this agent.
    /// Cross-agent references are not yet resolved.
    /// </summary>
    public string? AgentId { get; set; }

    /// <summary>The upstream application's app key (pydoover <c>app_name</c>).</summary>
    public string AppName { get; set; } = string.Empty;

    /// <summary>The upstream tag name within that app.</summary>
    public string TagName { get; set; } = string.Empty;

    /// <summary>
    /// Whether the operator has pointed this reference at a concrete app + tag
    /// (both filled). Unconfigured references are the pydoover
    /// <c>optional=True</c> remote-tag case.
    /// </summary>
    public bool IsConfigured => AppName.Length > 0 && TagName.Length > 0;

    public static ElementSchema CreateConfigElement(string title, string name)
    {
        var referenceName = ElementSchema.String("Reference Name", "reference_name");
        referenceName.Hidden = true;
        referenceName.Description =
            "Local handle for this tag. Match this in your `RemoteTag` declaration.";
        // Default the handle to the field name so each TagRef references itself
        // without the operator touching a hidden field.
        referenceName.Default = JsonValue.Create(name);
        referenceName.Position = 1;

        var agentId = ElementSchema.String("Agent", "agent_id");
        agentId.Format = "doover-resource-device";
        agentId.Description = "Agent that owns the upstream tag. Leave blank to use this agent.";
        agentId.Default = null;
        agentId.Position = 2;

        var appName = ElementSchema.String("Application", "app_name");
        appName.Format = "doover-application";
        appName.Description = "Application that publishes the upstream tag.";
        appName.Position = 3;

        var tagName = ElementSchema.String("Tag Name", "tag_name");
        tagName.Description = "Name of the upstream tag within the chosen application.";
        tagName.Position = 4;

        var element = ElementSchema.Object(
            title,
            name,
            [referenceName, agentId, appName, tagName]);
        element.Format = "doover-tag-reference";
        element.Description = "Reference to a tag in another application.";
        return element;
    }

    public static object? ReadConfigValue(JsonNode? value) => new TagRef
    {
        ReferenceName = JsonUtil.GetString(value, "reference_name") ?? string.Empty,
        AgentId = JsonUtil.GetString(value, "agent_id"),
        AppName = JsonUtil.GetString(value, "app_name") ?? string.Empty,
        TagName = JsonUtil.GetString(value, "tag_name") ?? string.Empty,
    };

    public JsonNode? WriteConfigValue() => new JsonObject
    {
        ["reference_name"] = ReferenceName,
        ["agent_id"] = AgentId,
        ["app_name"] = AppName,
        ["tag_name"] = TagName,
    };

    public override string ToString() =>
        IsConfigured ? $"{AppName}.{TagName}" : "<unconfigured tag reference>";
}
