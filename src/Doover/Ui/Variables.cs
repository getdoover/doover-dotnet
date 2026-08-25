using System.Text.Json.Nodes;
using Doover.Tags;
using Doover.Utils;

namespace Doover.Ui;

/// <summary>
/// The shared body of pydoover's read-only <c>ui.Variable</c> family. The
/// subclasses add no extra keys — they differ only in <c>varType</c>.
/// </summary>
public abstract class Variable<TSelf> : UiElement<TSelf>
    where TSelf : Variable<TSelf>
{
    protected Variable(string displayName) : base(displayName, showActivity: true)
    {
        // pydoover's `value=None` emits `"currentValue": null`.
        Value = UiValue.Literal(null);
    }

    /// <summary>The <c>varType</c> this variable declares.</summary>
    protected abstract string VarType { get; }

    /// <summary>The <c>currentValue</c> slot.</summary>
    public UiValue Value { get; set; }

    /// <summary><c>decPrecision</c> — decimal places for display.</summary>
    public long? Precision { get; set; }

    public IList<UiRange>? Ranges { get; set; }

    public IList<Threshold>? Thresholds { get; set; }

    /// <summary><c>"line"</c>, <c>"zone"</c> or <c>"off"</c> (see <see cref="RangeView"/>).</summary>
    public string? DefaultRangeView { get; set; }

    /// <summary><c>earliestDataDate</c>, epoch seconds.</summary>
    public long? EarliestDataDate { get; set; }

    /// <summary><c>defaultRangeSince</c>, milliseconds.</summary>
    public long? DefaultRangeSinceMs { get; set; }

    public string? DefaultZoom { get; set; }

    /// <summary>Emitted inverted, as <c>notGraphable</c>.</summary>
    public bool? Graphable { get; set; }

    private TSelf Self => (TSelf)this;

    /// <summary>
    /// The variable's value: a literal, or a tag reference captured from a
    /// declared tag handle, which also carries the tag's live flag onto the
    /// emitted element.
    /// </summary>
    public TSelf WithValue(UiValue value)
    {
        Value = value;
        return Self;
    }

    /// <summary>Bind the variable to a declared tag (pydoover <c>value=self.tags.x</c>).</summary>
    public TSelf WithValue(ITag tag)
    {
        Value = UiValue.FromTag(tag);
        return Self;
    }

    /// <summary>Decimal places for display (<c>decPrecision</c>).</summary>
    public TSelf WithPrecision(long precision)
    {
        Precision = precision;
        return Self;
    }

    public TSelf WithRanges(params UiRange[] ranges)
    {
        Ranges = ranges.ToList();
        return Self;
    }

    public TSelf WithThresholds(params Threshold[] thresholds)
    {
        Thresholds = thresholds.ToList();
        return Self;
    }

    public TSelf WithDefaultRangeView(string view)
    {
        DefaultRangeView = view;
        return Self;
    }

    /// <summary>Earliest time data is available for this variable, in epoch seconds.</summary>
    public TSelf WithEarliestDataDate(long epochSeconds)
    {
        EarliestDataDate = epochSeconds;
        return Self;
    }

    /// <summary>
    /// How much history the plot shows on load (pydoover
    /// <c>default_range_since</c> — whole seconds, emitted as milliseconds).
    /// </summary>
    public TSelf WithDefaultRangeSince(TimeSpan since)
    {
        DefaultRangeSinceMs = (long)Math.Floor(since.TotalSeconds) * 1000;
        return Self;
    }

    public TSelf WithDefaultZoom(string zoom)
    {
        DefaultZoom = zoom;
        return Self;
    }

    public TSelf WithGraphable(bool graphable)
    {
        Graphable = graphable;
        return Self;
    }

    /// <summary>pydoover <c>Variable.to_dict()</c> (<c>form</c> sits in the base slot).</summary>
    public override JsonObject ToJson()
    {
        var json = BaseJson("uiVariable");
        json["varType"] = VarType;
        if (!Value.IsMissing)
        {
            json["currentValue"] = Value.ToJson();
        }

        if (Precision is { } precision)
        {
            json["decPrecision"] = precision;
        }

        if (EarliestDataDate is { } earliest)
        {
            json["earliestDataDate"] = earliest;
        }

        if (DefaultRangeSinceMs is { } since)
        {
            json["defaultRangeSince"] = since;
        }

        AddIfSet(json, "defaultZoom", DefaultZoom);

        if (Ranges is { } ranges)
        {
            json["ranges"] = new JsonArray(ranges.Select(r => (JsonNode?)r.ToJson()).ToArray());
        }

        if (Thresholds is { } thresholds)
        {
            json["thresholds"] = new JsonArray(thresholds.Select(t => (JsonNode?)t.ToJson()).ToArray());
        }

        AddIfSet(json, "defaultRangeView", DefaultRangeView);

        if (Graphable is { } graphable)
        {
            json["notGraphable"] = !graphable;
        }

        if (Value.IsLive)
        {
            json["live"] = true;
        }

        return json;
    }
}

/// <summary>A numeric read-only variable (pydoover <c>ui.NumericVariable</c>, <c>varType: "float"</c>).</summary>
public sealed class NumericVariable : Variable<NumericVariable>
{
    public NumericVariable(string displayName) : base(displayName)
    {
    }

    protected override string VarType => "float";
}

/// <summary>A text read-only variable (pydoover <c>ui.TextVariable</c>, <c>varType: "string"</c>).</summary>
public sealed class TextVariable : Variable<TextVariable>
{
    public TextVariable(string displayName) : base(displayName)
    {
    }

    protected override string VarType => "string";
}

/// <summary>A boolean read-only variable (pydoover <c>ui.BooleanVariable</c>, <c>varType: "bool"</c>).</summary>
public sealed class BooleanVariable : Variable<BooleanVariable>
{
    public BooleanVariable(string displayName) : base(displayName)
    {
    }

    protected override string VarType => "bool";
}

/// <summary>A date/time read-only variable (pydoover <c>ui.DateTimeVariable</c>, <c>varType: "time"</c>).</summary>
public sealed class DateTimeVariable : Variable<DateTimeVariable>
{
    public DateTimeVariable(string displayName) : base(displayName)
    {
    }

    protected override string VarType => "time";
}

/// <summary>
/// A relative/absolute timestamp display (pydoover <c>ui.Timestamp</c>, type
/// <c>uiTimestamp</c>, <c>varType: "timestamp"</c>). Values are epoch
/// <em>milliseconds</em> (pydoover converts <c>datetime</c> values to
/// <c>int(ts * 1000)</c>).
/// <para>
/// Quirk replicated verbatim: pydoover's <c>Timestamp.__init__</c> overwrites
/// the base <c>Variable.precision</c> slot with its own <em>string</em>
/// precision (<c>"second"</c>/<c>"minute"</c>), so <c>Variable.to_dict</c> emits
/// it as <c>decPrecision</c> <strong>and</strong> <c>Timestamp.to_dict</c>
/// appends it again as <c>precision</c> — a set precision appears under both
/// keys.
/// </para>
/// </summary>
public sealed class Timestamp : UiElement<Timestamp>
{
    public Timestamp(string displayName) : base(displayName, showActivity: true)
    {
        // Unlike the other variables, whose default is `None`/`null`, pydoover
        // leaves this NotSet — so an unset value omits the key.
        Value = UiValue.Missing;
    }

    /// <summary>The <c>currentValue</c> slot; epoch milliseconds, or a tag reference.</summary>
    public UiValue Value { get; set; }

    /// <summary>
    /// How often the frontend refreshes the relative label: <c>"second"</c> or
    /// <c>"minute"</c> (see the class docs for the doubled emission).
    /// </summary>
    public string? Precision { get; set; }

    /// <summary><c>absoluteFormat</c>.</summary>
    public string? AbsoluteFormat { get; set; }

    public Timestamp WithValue(UiValue value)
    {
        Value = value;
        return this;
    }

    public Timestamp WithValue(ITag tag)
    {
        Value = UiValue.FromTag(tag);
        return this;
    }

    public Timestamp WithPrecision(string precision)
    {
        Precision = precision;
        return this;
    }

    public Timestamp WithAbsoluteFormat(string format)
    {
        AbsoluteFormat = format;
        return this;
    }

    /// <summary>
    /// pydoover <c>Timestamp.to_dict()</c> over <c>Variable.to_dict()</c>: base
    /// keys, <c>varType</c>, <c>currentValue?</c>, <c>decPrecision?</c> (the
    /// quirk), <c>live?</c>, then <c>precision?</c> and <c>absoluteFormat?</c>.
    /// </summary>
    public override JsonObject ToJson()
    {
        var json = BaseJson("uiTimestamp");
        json["varType"] = "timestamp";
        if (!Value.IsMissing)
        {
            json["currentValue"] = Value.ToJson();
        }

        AddIfSet(json, "decPrecision", Precision);

        if (Value.IsLive)
        {
            json["live"] = true;
        }

        AddIfSet(json, "precision", Precision);
        AddIfSet(json, "absoluteFormat", AbsoluteFormat);
        return json;
    }
}
