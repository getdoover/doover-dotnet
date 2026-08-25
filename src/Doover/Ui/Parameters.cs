using System.Text.Json.Nodes;

namespace Doover.Ui;

/// <summary>
/// A numeric input (pydoover <c>ui.FloatInput</c>, type <c>uiFloatInput</c>).
/// <para>
/// Parameters extend pydoover's <c>Interaction</c>, so they carry the full
/// interaction surface: derived <c>$cmds.app().&lt;name&gt;</c> current values,
/// defaults, confirm dialogs and the rest.
/// </para>
/// <para>
/// pydoover's <c>BooleanParameter</c> is deliberately not ported — its
/// constructor raises <c>NotImplementedError</c> ("boolean parameter not
/// implemented in doover site").
/// </para>
/// </summary>
public sealed class FloatInput : Interaction<FloatInput>
{
    public FloatInput(string displayName) : base(displayName)
    {
    }

    protected override string ElementType => "uiFloatInput";

    public UiNumber? MinValue { get; set; }

    public UiNumber? MaxValue { get; set; }

    public FloatInput WithMinValue(UiNumber min)
    {
        MinValue = min;
        return this;
    }

    public FloatInput WithMaxValue(UiNumber max)
    {
        MaxValue = max;
        return this;
    }

    public override JsonObject ToJson()
    {
        var json = InteractionJson();
        if (MinValue is { } min)
        {
            json["min"] = min.ToJson();
        }

        if (MaxValue is { } max)
        {
            json["max"] = max.ToJson();
        }

        return json;
    }
}

/// <summary>
/// A text input (pydoover <c>ui.TextInput</c>, type <c>uiTextInput</c>;
/// <c>isTextArea</c> is always emitted, defaulting to <c>false</c>).
/// </summary>
public sealed class TextInput : Interaction<TextInput>
{
    public TextInput(string displayName) : base(displayName)
    {
    }

    protected override string ElementType => "uiTextInput";

    public bool IsTextArea { get; set; }

    /// <summary>Render as a large text area instead of an inline field.</summary>
    public TextInput WithIsTextArea(bool isTextArea)
    {
        IsTextArea = isTextArea;
        return this;
    }

    public override JsonObject ToJson()
    {
        var json = InteractionJson();
        json["isTextArea"] = IsTextArea;
        return json;
    }
}

/// <summary>The shared body of the date/time inputs.</summary>
public abstract class DateTimeInputBase<TSelf> : Interaction<TSelf>
    where TSelf : DateTimeInputBase<TSelf>
{
    protected DateTimeInputBase(string displayName) : base(displayName)
    {
    }

    /// <summary>Which pickers the input offers: <c>"date"</c> and/or <c>"time"</c>.</summary>
    public IList<string>? Pickers { get; set; }

    /// <summary>Constrain values relative to now: <c>"past"</c> or <c>"future"</c>.</summary>
    public string? Direction { get; set; }

    /// <summary><c>maxPast</c>, milliseconds.</summary>
    public long? MaxPastMs { get; set; }

    /// <summary><c>maxFuture</c>, milliseconds.</summary>
    public long? MaxFutureMs { get; set; }

    private TSelf Self => (TSelf)this;

    public TSelf WithPickers(params string[] pickers)
    {
        Pickers = pickers.ToList();
        return Self;
    }

    public TSelf WithDirection(string direction)
    {
        Direction = direction;
        return Self;
    }

    /// <summary>How far in the past values may be (emitted as whole milliseconds).</summary>
    public TSelf WithMaxPast(TimeSpan maxPast)
    {
        MaxPastMs = (long)maxPast.TotalMilliseconds;
        return Self;
    }

    /// <summary>How far in the future values may be (emitted as whole milliseconds).</summary>
    public TSelf WithMaxFuture(TimeSpan maxFuture)
    {
        MaxFutureMs = (long)maxFuture.TotalMilliseconds;
        return Self;
    }

    /// <summary>
    /// pydoover <c>DatetimeInput.to_dict()</c>: interaction keys +
    /// <c>pickers?</c>, <c>direction?</c>, <c>maxPast?</c>, <c>maxFuture?</c>.
    /// </summary>
    public override JsonObject ToJson()
    {
        var json = InteractionJson();
        if (Pickers is { } pickers)
        {
            json["pickers"] = new JsonArray(pickers.Select(p => (JsonNode?)p).ToArray());
        }

        AddIfSet(json, "direction", Direction);

        if (MaxPastMs is { } maxPast)
        {
            json["maxPast"] = maxPast;
        }

        if (MaxFutureMs is { } maxFuture)
        {
            json["maxFuture"] = maxFuture;
        }

        return json;
    }
}

/// <summary>
/// A date-and-time input (pydoover <c>ui.DatetimeInput</c>, type
/// <c>uiDatetimeInput</c>). Values are integer epoch milliseconds in UTC.
/// </summary>
public sealed class DatetimeInput : DateTimeInputBase<DatetimeInput>
{
    public DatetimeInput(string displayName) : base(displayName)
    {
    }

    protected override string ElementType => "uiDatetimeInput";
}

/// <summary>
/// A time-of-day input (pydoover <c>ui.TimeInput</c>, type <c>uiTimeInput</c>).
/// Values are seconds into the local day.
/// </summary>
public sealed class TimeInput : DateTimeInputBase<TimeInput>
{
    public TimeInput(string displayName) : base(displayName)
    {
    }

    protected override string ElementType => "uiTimeInput";
}
