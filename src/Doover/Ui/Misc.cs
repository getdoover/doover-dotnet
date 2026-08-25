using System.Text.Json.Nodes;
using Doover.Config;
using Doover.Tags;
using Doover.Utils;

namespace Doover.Ui;

/// <summary>
/// Colour constants for UI elements (pydoover <c>ui.Colour</c>). The site
/// accepts any HTML colour name or hex string, so these are plain strings.
/// </summary>
public static class Colour
{
    public const string Blue = "blue";
    public const string Yellow = "yellow";
    public const string Red = "red";
    public const string Green = "green";
    public const string Magenta = "magenta";
    public const string Limegreen = "limegreen";
    public const string Tomato = "tomato";
    public const string Orange = "orange";
    public const string Purple = "purple";
    public const string Grey = "grey";
}

/// <summary>Gauge widget strings (pydoover <c>ui.Widget</c>).</summary>
public static class Widget
{
    public const string Linear = "linearGauge";
    public const string Radial = "radialGauge";
}

/// <summary>
/// Selectable views for plotting ranges/thresholds (pydoover
/// <c>ui.RangeView</c>).
/// </summary>
public static class RangeView
{
    /// <summary>Show thresholds as horizontal lines.</summary>
    public const string Line = "line";

    /// <summary>Shade the area covered by each range.</summary>
    public const string Zone = "zone";

    /// <summary>Don't show ranges or thresholds.</summary>
    public const string Off = "off";
}

/// <summary>
/// How applications are displayed to users (pydoover
/// <c>ui.ApplicationVariant</c>).
/// </summary>
public static class ApplicationVariant
{
    /// <summary>Embed the application in its own submodule.</summary>
    public const string Submodule = "submodule";

    /// <summary>Stack applications without submodule partitioning.</summary>
    public const string Stacked = "stacked";
}

/// <summary>A display range on a variable or gauge (pydoover <c>ui.UiRange</c>).</summary>
public sealed class UiRange
{
    /// <summary>Positional form matching pydoover <c>UiRange(label, min, max, colour)</c>.</summary>
    public UiRange(string label, UiNumber min, UiNumber max, string colour)
    {
        Label = label;
        Min = min;
        Max = max;
        Colour = colour;
    }

    /// <summary>Emitted only when non-empty (pydoover: <c>if self.label</c>).</summary>
    public string? Label { get; set; }

    /// <summary>A default-constructed number emits <c>"min": null</c>.</summary>
    public UiNumber Min { get; set; }

    public UiNumber Max { get; set; }

    public string Colour { get; set; }

    public bool ShowOnGraph { get; set; } = true;

    public UiRange WithShowOnGraph(bool showOnGraph)
    {
        ShowOnGraph = showOnGraph;
        return this;
    }

    /// <summary>
    /// pydoover <c>UiRange.to_dict()</c>:
    /// <c>min, max, colour, show_on_graph[, label]</c>.
    /// </summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["min"] = Min.ToJson(),
            ["max"] = Max.ToJson(),
            ["colour"] = Colour,
            ["show_on_graph"] = ShowOnGraph,
        };

        if (!string.IsNullOrEmpty(Label))
        {
            json["label"] = Label;
        }

        return json;
    }
}

/// <summary>A threshold line on a variable's plot (pydoover <c>ui.Threshold</c>).</summary>
public sealed class Threshold
{
    public Threshold(string label, UiNumber value, string colour)
    {
        Label = label;
        Value = value;
        Colour = colour;
    }

    public string Label { get; set; }

    public UiNumber Value { get; set; }

    public string Colour { get; set; }

    /// <summary>pydoover <c>Threshold.to_dict()</c>: <c>label, value, colour</c>.</summary>
    public JsonObject ToJson() => new()
    {
        ["label"] = Label,
        ["value"] = Value.ToJson(),
        ["colour"] = Colour,
    };
}

/// <summary>
/// One choice of a <see cref="Select"/> — pydoover <c>ui.Option</c> (renamed:
/// <c>Option</c> reads as a generic container in C#).
/// </summary>
public sealed class SelectOption
{
    public SelectOption(string displayName)
    {
        DisplayName = displayName;
        Name = ConfigNaming.SanitizeDisplayName(displayName);
    }

    /// <summary>The key in the <c>options</c> map.</summary>
    public string Name { get; set; }

    public string DisplayName { get; set; }

    /// <summary>pydoover <c>Option.to_dict()</c>: <c>name, displayString, type</c>.</summary>
    public JsonObject ToJson() => new()
    {
        ["name"] = Name,
        ["displayString"] = DisplayName,
        ["type"] = "uiElement",
    };
}

/// <summary>
/// Configuration for the audit-reason field shown in a confirmation dialog
/// (pydoover <c>ui.AuditConfig</c>).
/// <para>
/// Attach it to a <see cref="ConfirmDialog"/> to prompt the user for a reason,
/// which is recorded alongside the issued command and reaches the handler as
/// <see cref="Rpc.RpcContext.Reason"/>.
/// </para>
/// </summary>
public sealed class AuditConfig
{
    /// <summary>The user must enter a non-empty reason before confirming.</summary>
    public bool? Required { get; set; }

    /// <summary>The label shown above the audit-reason field.</summary>
    public string? Label { get; set; }

    /// <summary>Placeholder text shown inside the empty audit-reason field.</summary>
    public string? Placeholder { get; set; }

    public AuditConfig WithRequired(bool required)
    {
        Required = required;
        return this;
    }

    public AuditConfig WithLabel(string label)
    {
        Label = label;
        return this;
    }

    public AuditConfig WithPlaceholder(string placeholder)
    {
        Placeholder = placeholder;
        return this;
    }

    /// <summary>
    /// pydoover <c>AuditConfig.to_dict()</c>:
    /// <c>required, label, placeholder</c> — set keys only.
    /// </summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject();
        if (Required is { } required)
        {
            json["required"] = required;
        }

        if (Label is not null)
        {
            json["label"] = Label;
        }

        if (Placeholder is not null)
        {
            json["placeholder"] = Placeholder;
        }

        return json;
    }
}

/// <summary>
/// Configuration for an interaction's confirmation dialog (pydoover
/// <c>ui.ConfirmDialog</c>) — pass it to
/// <see cref="Interaction{TSelf}.WithRequiresConfirm(ConfirmDialog)"/>.
/// </summary>
public sealed class ConfirmDialog
{
    public string? Title { get; set; }

    public string? Subtitle { get; set; }

    public string? WarningReason { get; set; }

    public string? Colour { get; set; }

    public string? HelpText { get; set; }

    public string? Icon { get; set; }

    /// <summary>
    /// Show an audit-reason field the user fills in before confirming:
    /// <c>true</c> for the default field, or an <see cref="AuditConfig"/> to
    /// customize it.
    /// </summary>
    public JsonNode? Audit { get; set; }

    public ConfirmDialog WithTitle(string title)
    {
        Title = title;
        return this;
    }

    public ConfirmDialog WithSubtitle(string subtitle)
    {
        Subtitle = subtitle;
        return this;
    }

    public ConfirmDialog WithWarningReason(string warningReason)
    {
        WarningReason = warningReason;
        return this;
    }

    public ConfirmDialog WithColour(string colour)
    {
        Colour = colour;
        return this;
    }

    public ConfirmDialog WithHelpText(string helpText)
    {
        HelpText = helpText;
        return this;
    }

    public ConfirmDialog WithIcon(string icon)
    {
        Icon = icon;
        return this;
    }

    public ConfirmDialog WithAudit(bool audit)
    {
        Audit = JsonValue.Create(audit);
        return this;
    }

    public ConfirmDialog WithAudit(AuditConfig audit)
    {
        Audit = audit.ToJson();
        return this;
    }

    /// <summary>
    /// pydoover <c>ConfirmDialog.to_dict()</c>: <c>title, subtitle,
    /// warningReason, colour, helpText, icon, audit</c> — set keys only.
    /// </summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject();
        if (Title is not null)
        {
            json["title"] = Title;
        }

        if (Subtitle is not null)
        {
            json["subtitle"] = Subtitle;
        }

        if (WarningReason is not null)
        {
            json["warningReason"] = WarningReason;
        }

        if (Colour is not null)
        {
            json["colour"] = Colour;
        }

        if (HelpText is not null)
        {
            json["helpText"] = HelpText;
        }

        if (Icon is not null)
        {
            json["icon"] = Icon;
        }

        if (Audit is not null)
        {
            json["audit"] = JsonUtil.Clone(Audit);
        }

        return json;
    }
}

/// <summary>One series of a <see cref="Multiplot"/> — pydoover <c>ui.Series</c>.</summary>
public sealed class Series
{
    public Series(string displayName, UiValue value)
    {
        DisplayName = displayName;
        Name = ConfigNaming.SanitizeDisplayName(displayName);
        Value = value;
    }

    public Series(string displayName, ITag tag) : this(displayName, UiValue.FromTag(tag))
    {
    }

    /// <summary>The key in the plot's <c>series</c> map.</summary>
    public string Name { get; set; }

    public string DisplayName { get; set; }

    /// <summary>
    /// The bound tag the series data is looked up from, emitted as
    /// <c>lookup</c>. A missing value — or a <c>null</c> literal, pydoover's
    /// <c>value=None</c> — omits the key.
    /// </summary>
    public UiValue Value { get; set; }

    /// <summary>
    /// <c>dataType</c>: <c>"number"</c>, <c>"string"</c>, <c>"boolean"</c> or
    /// <c>"unknown"</c> (pydoover's default).
    /// </summary>
    public string DataType { get; set; } = "unknown";

    public bool? Active { get; set; }

    public string? Colour { get; set; }

    public string? Icon { get; set; }

    /// <summary><c>sharedAxis</c> — a bool, or the name of the axis to share.</summary>
    public JsonNode? SharedAxis { get; set; }

    public string? Units { get; set; }

    public IList<string>? StepLabels { get; set; }

    /// <summary>A min/max pair; values may be numbers or <c>"auto"</c>.</summary>
    public (JsonNode? Min, JsonNode? Max)? AxisRange { get; set; }

    /// <summary>Zones when the user picks the <c>"zone"</c> range view.</summary>
    public IList<UiRange>? Ranges { get; set; }

    /// <summary>Lines when the user picks the <c>"line"</c> range view.</summary>
    public IList<Threshold>? Thresholds { get; set; }

    /// <summary>Override the derived series key (pydoover <c>name=</c>).</summary>
    public Series WithName(string name)
    {
        Name = name;
        return this;
    }

    public Series WithDataType(string dataType)
    {
        DataType = dataType;
        return this;
    }

    public Series WithActive(bool active)
    {
        Active = active;
        return this;
    }

    public Series WithColour(string colour)
    {
        Colour = colour;
        return this;
    }

    public Series WithIcon(string icon)
    {
        Icon = icon;
        return this;
    }

    /// <summary>Share the y-axis (<c>true</c>), or name the axis to share.</summary>
    public Series WithSharedAxis(bool sharedAxis)
    {
        SharedAxis = JsonValue.Create(sharedAxis);
        return this;
    }

    public Series WithSharedAxis(string axisName)
    {
        SharedAxis = JsonValue.Create(axisName);
        return this;
    }

    public Series WithUnits(string units)
    {
        Units = units;
        return this;
    }

    public Series WithStepLabels(params string[] labels)
    {
        StepLabels = labels.ToList();
        return this;
    }

    /// <summary>The y-axis range; values may be numbers or the string <c>"auto"</c>.</summary>
    public Series WithAxisRange(UiNumber min, UiNumber max)
    {
        AxisRange = (min.ToJson(), max.ToJson());
        return this;
    }

    public Series WithAxisRange(JsonNode? min, JsonNode? max)
    {
        AxisRange = (JsonUtil.Clone(min), JsonUtil.Clone(max));
        return this;
    }

    public Series WithRanges(params UiRange[] ranges)
    {
        Ranges = ranges.ToList();
        return this;
    }

    public Series WithThresholds(params Threshold[] thresholds)
    {
        Thresholds = thresholds.ToList();
        return this;
    }

    /// <summary>
    /// pydoover <c>Series.to_dict()</c>: <c>name, displayString, dataType</c>,
    /// then <c>lookup?, active?, colour?, icon?, sharedAxis?, units?,
    /// stepLabels?, range?, ranges?, thresholds?, live?</c>.
    /// </summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["name"] = Name,
            ["displayString"] = DisplayName,
            ["dataType"] = DataType,
        };

        // pydoover gates this on `value is not None`.
        if (!Value.IsMissing && !Value.IsLiteralNull && Value.ToJson() is { } lookup)
        {
            json["lookup"] = lookup;
        }

        if (Active is { } active)
        {
            json["active"] = active;
        }

        if (Colour is not null)
        {
            json["colour"] = Colour;
        }

        if (Icon is not null)
        {
            json["icon"] = Icon;
        }

        if (SharedAxis is not null)
        {
            json["sharedAxis"] = JsonUtil.Clone(SharedAxis);
        }

        if (Units is not null)
        {
            json["units"] = Units;
        }

        if (StepLabels is { } labels)
        {
            json["stepLabels"] = new JsonArray(labels.Select(l => (JsonNode?)l).ToArray());
        }

        if (AxisRange is { } range)
        {
            json["range"] = new JsonObject { ["min"] = range.Min, ["max"] = range.Max };
        }

        if (Ranges is { } ranges)
        {
            json["ranges"] = new JsonArray(ranges.Select(r => (JsonNode?)r.ToJson()).ToArray());
        }

        if (Thresholds is { } thresholds)
        {
            json["thresholds"] = new JsonArray(thresholds.Select(t => (JsonNode?)t.ToJson()).ToArray());
        }

        if (Value.IsLive)
        {
            json["live"] = true;
        }

        return json;
    }
}
