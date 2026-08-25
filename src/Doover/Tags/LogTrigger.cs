using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Tags;

/// <summary>Which crossings fire (pydoover <c>_Crossing._DIRECTIONS</c>).</summary>
internal enum CrossDirection
{
    Both,
    Rise,
    Fall,
}

/// <summary>The kinds of <c>log_on=</c> rule pydoover defines.</summary>
public enum LogTriggerKind
{
    Cross,
    Rise,
    Fall,
    DeltaAmount,
    DeltaPercent,
    AnyChange,
    Enter,
    Exit,
}

/// <summary>
/// One <c>log_on=</c> rule (a pydoover <c>_LogTrigger</c> descriptor).
/// <para>
/// On every single-tag set, every registered trigger for that tag path is
/// evaluated — so its private state stays consistent — and the write is
/// promoted to <c>log: true</c> if any fired (pydoover
/// <c>Tags._set_tag_value</c>). A fired trigger therefore lands in the runtime's
/// <em>immediate-log</em> bucket and becomes a <c>tag_values</c> channel message
/// at the end of the current loop iteration, with any pending periodic-log entry
/// for the same paths deduped.
/// </para>
/// <para>
/// Numeric tags (<c>number</c>/<c>integer</c>) accept the crossing and delta
/// triggers; boolean/string tags accept
/// <see cref="AnyChange"/>/<see cref="Enter"/>/<see cref="Exit"/> — checked at
/// declaration time like pydoover's <c>_allowed_log_on_for_type</c>.
/// </para>
/// </summary>
public sealed class LogTrigger
{
    private LogTrigger(LogTriggerKind kind)
    {
        Kind = kind;
    }

    public LogTriggerKind Kind { get; }

    /// <summary>Sorted thresholds, for the crossing triggers.</summary>
    public IReadOnlyList<double> Thresholds { get; private init; } = [];

    /// <summary>
    /// Hysteresis band for a crossing trigger: crossings only fire when the
    /// value moves at least <c>Deadband / 2</c> beyond the threshold.
    /// </summary>
    public double Deadband { get; private set; }

    /// <summary>The amount or percentage, for the delta triggers.</summary>
    public double Amount { get; private init; }

    /// <summary>The compared value, for <see cref="Enter"/> / <see cref="Exit"/>.</summary>
    public JsonNode? Value { get; private init; }

    internal CrossDirection Direction => Kind switch
    {
        LogTriggerKind.Rise => CrossDirection.Rise,
        LogTriggerKind.Fall => CrossDirection.Fall,
        _ => CrossDirection.Both,
    };

    /// <summary>
    /// pydoover <c>Cross(*thresholds)</c> — log on crossing any threshold in
    /// either direction.
    /// </summary>
    public static LogTrigger Cross(params double[] thresholds) =>
        new(LogTriggerKind.Cross) { Thresholds = SortThresholds("Cross", thresholds) };

    /// <summary>pydoover <c>Rise(*thresholds)</c> — only rising crossings.</summary>
    public static LogTrigger Rise(params double[] thresholds) =>
        new(LogTriggerKind.Rise) { Thresholds = SortThresholds("Rise", thresholds) };

    /// <summary>pydoover <c>Fall(*thresholds)</c> — only falling crossings.</summary>
    public static LogTrigger Fall(params double[] thresholds) =>
        new(LogTriggerKind.Fall) { Thresholds = SortThresholds("Fall", thresholds) };

    /// <summary>
    /// Set the hysteresis band of a crossing trigger (pydoover's
    /// <c>deadband=</c> keyword).
    /// </summary>
    public LogTrigger WithDeadband(double deadband)
    {
        if (Kind is not (LogTriggerKind.Cross or LogTriggerKind.Rise or LogTriggerKind.Fall))
        {
            throw new InvalidOperationException(
                $"deadband only applies to Cross/Rise/Fall, not {Kind}");
        }

        Deadband = deadband;
        return this;
    }

    /// <summary>
    /// pydoover <c>Delta(amount=…)</c> — log when the value moves at least this
    /// far from the last value this trigger fired on. The first set fires
    /// unconditionally and seeds the baseline.
    /// </summary>
    public static LogTrigger DeltaAmount(double amount) =>
        new(LogTriggerKind.DeltaAmount) { Amount = amount };

    /// <summary>
    /// pydoover <c>Delta(percent=…)</c> — as <see cref="DeltaAmount"/> but as a
    /// percentage of the baseline's magnitude; a zero baseline fires on any
    /// non-zero value.
    /// </summary>
    public static LogTrigger DeltaPercent(double percent) =>
        new(LogTriggerKind.DeltaPercent) { Amount = percent };

    /// <summary>pydoover <c>AnyChange()</c> — log on every value transition.</summary>
    public static LogTrigger AnyChange() => new(LogTriggerKind.AnyChange);

    /// <summary>pydoover <c>Enter(value)</c> — log only on entering the value.</summary>
    public static LogTrigger Enter(JsonNode? value) =>
        new(LogTriggerKind.Enter) { Value = JsonUtil.Clone(value) };

    /// <summary>pydoover <c>Exit(value)</c> — log only on exiting the value.</summary>
    public static LogTrigger Exit(JsonNode? value) =>
        new(LogTriggerKind.Exit) { Value = JsonUtil.Clone(value) };

    internal bool IsNumericTrigger => Kind
        is LogTriggerKind.Cross
        or LogTriggerKind.Rise
        or LogTriggerKind.Fall
        or LogTriggerKind.DeltaAmount
        or LogTriggerKind.DeltaPercent;

    internal string KindName => Kind switch
    {
        LogTriggerKind.DeltaAmount or LogTriggerKind.DeltaPercent => "Delta",
        _ => Kind.ToString(),
    };

    /// <summary>
    /// Evaluate one update. <paramref name="previous"/> is the manager's current
    /// value with the declared-default fallback already applied;
    /// <c>hasPrevious</c> false is pydoover's <c>NotSet</c>.
    /// </summary>
    internal bool Evaluate(JsonNode? previous, bool hasPrevious, JsonNode? updated, TriggerState state)
    {
        switch (Kind)
        {
            case LogTriggerKind.Cross:
            case LogTriggerKind.Rise:
            case LogTriggerKind.Fall:
                return EvaluateCrossing(updated, state);

            case LogTriggerKind.DeltaAmount:
                return EvaluateDelta(updated, state, (diff, _) => diff >= Amount);

            case LogTriggerKind.DeltaPercent:
                return EvaluateDelta(updated, state, (diff, last) => last == 0
                    // Percent change against zero is undefined; any non-zero new
                    // value is significant (pydoover).
                    ? diff != 0
                    : diff / Math.Abs(last) * 100.0 >= Amount);

            case LogTriggerKind.AnyChange:
                // pydoover: prev NotSet → None, fire when prev != new.
                return !TagEquals(hasPrevious ? previous : null, updated);

            case LogTriggerKind.Enter:
            {
                var prev = hasPrevious ? previous : null;
                return !TagEquals(prev, updated) && TagEquals(updated, Value);
            }

            case LogTriggerKind.Exit:
            {
                var prev = hasPrevious ? previous : null;
                return !TagEquals(prev, updated) && TagEquals(prev, Value);
            }

            default:
                return false;
        }
    }

    /// <summary>
    /// pydoover <c>_Crossing.evaluate</c>: the previous value is unused — the
    /// recorded side per threshold is the source of truth.
    /// </summary>
    private bool EvaluateCrossing(JsonNode? updated, TriggerState state)
    {
        // Non-numeric values (null, bools, strings, containers) never fire.
        if (!JsonUtil.IsNumber(updated) || JsonUtil.AsDouble(updated) is not { } value)
        {
            return false;
        }

        // sides[i]: whether the value is "above" thresholds[i]; every threshold
        // starts "below" (pydoover `sides.get(t, "below")`).
        state.Sides ??= new bool[Thresholds.Count];
        var halfBand = Deadband / 2.0;
        var fired = false;
        var direction = Direction;

        for (var i = 0; i < Thresholds.Count; i++)
        {
            var upper = Thresholds[i] + halfBand;
            var lower = Thresholds[i] - halfBand;
            if (value >= upper && !state.Sides[i])
            {
                state.Sides[i] = true;
                if (direction is CrossDirection.Both or CrossDirection.Rise)
                {
                    fired = true;
                }
            }
            else if (value <= lower && state.Sides[i])
            {
                state.Sides[i] = false;
                if (direction is CrossDirection.Both or CrossDirection.Fall)
                {
                    fired = true;
                }
            }
        }

        return fired;
    }

    /// <summary>
    /// pydoover <c>Delta.evaluate</c>: compares against the last value this
    /// trigger <em>fired</em> on; the first set fires unconditionally.
    /// </summary>
    private static bool EvaluateDelta(
        JsonNode? updated,
        TriggerState state,
        Func<double, double, bool> fires)
    {
        if (!JsonUtil.IsNumber(updated) || JsonUtil.AsDouble(updated) is not { } value)
        {
            return false;
        }

        if (state.LastLogged is not { } last)
        {
            state.LastLogged = value;
            return true;
        }

        var fired = fires(Math.Abs(value - last), last);
        if (fired)
        {
            state.LastLogged = value;
        }

        return fired;
    }

    /// <summary>
    /// JSON equality with Python's cross-representation numeric semantics
    /// (<c>1 == 1.0</c>). Note Python's <c>True == 1</c> is deliberately
    /// <em>not</em> replicated — pydoover's typed tags never compare bools
    /// against numbers.
    /// </summary>
    private static bool TagEquals(JsonNode? a, JsonNode? b)
    {
        if (JsonUtil.IsNumber(a) && JsonUtil.IsNumber(b))
        {
            return JsonUtil.AsDouble(a) == JsonUtil.AsDouble(b);
        }

        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        var aKind = a.GetValueKind();
        var bKind = b.GetValueKind();
        if (aKind != bKind)
        {
            return false;
        }

        return JsonUtil.PythonEquals(a, b);
    }

    /// <summary>Sort + validate thresholds (pydoover <c>_Crossing.__init__</c>).</summary>
    private static double[] SortThresholds(string kind, IReadOnlyList<double> thresholds)
    {
        if (thresholds.Count == 0)
        {
            throw new ArgumentException($"{kind} requires at least one threshold.", nameof(thresholds));
        }

        var sorted = thresholds.ToArray();
        Array.Sort(sorted);
        return sorted;
    }

    public override string ToString() => Kind switch
    {
        LogTriggerKind.Cross or LogTriggerKind.Rise or LogTriggerKind.Fall =>
            $"{Kind}({string.Join(", ", Thresholds)}, deadband={Deadband})",
        LogTriggerKind.DeltaAmount => $"Delta(amount={Amount})",
        LogTriggerKind.DeltaPercent => $"Delta(percent={Amount})",
        LogTriggerKind.Enter or LogTriggerKind.Exit => $"{Kind}({PythonJson.Dump(Value)})",
        _ => Kind.ToString(),
    };
}

/// <summary>
/// Per-trigger mutable state (pydoover's per-descriptor <c>state</c> dict, owned
/// by the <c>Tags</c> instance).
/// </summary>
internal sealed class TriggerState
{
    /// <summary>
    /// Crossing triggers: whether the value is above each (sorted) threshold;
    /// <c>null</c> until first evaluated.
    /// </summary>
    internal bool[]? Sides { get; set; }

    /// <summary>Delta triggers: the last value the trigger fired on.</summary>
    internal double? LastLogged { get; set; }
}

/// <summary>
/// Every trigger registered for one tag path, plus its state and the tag's
/// declared default (the <c>prev</c> fallback).
/// </summary>
internal sealed class TriggerSet
{
    private readonly IReadOnlyList<LogTrigger> _triggers;
    private readonly TriggerState[] _states;
    private readonly JsonNode? _default;
    private readonly bool _hasDefault;

    internal TriggerSet(IReadOnlyList<LogTrigger> triggers, JsonNode? declaredDefault, bool hasDefault)
    {
        _triggers = triggers;
        _states = Enumerable.Range(0, triggers.Count).Select(_ => new TriggerState()).ToArray();
        _default = declaredDefault;
        _hasDefault = hasDefault;
    }

    /// <summary>
    /// Evaluate one update against every trigger — all of them run so each
    /// updates its private state (pydoover <c>_evaluate_triggers</c>) — and OR
    /// the results. <paramref name="current"/> is the manager's stored value
    /// (<c>hasCurrent</c> false when the tag has never been set); the
    /// declared-default fallback is applied here, mirroring pydoover
    /// <c>Tags._get_tag_value</c>.
    /// </summary>
    internal bool Evaluate(JsonNode? current, bool hasCurrent, JsonNode? updated)
    {
        var previous = hasCurrent ? current : _default;
        var hasPrevious = hasCurrent || _hasDefault;

        var fired = false;
        for (var i = 0; i < _triggers.Count; i++)
        {
            if (_triggers[i].Evaluate(previous, hasPrevious, updated, _states[i]))
            {
                fired = true;
            }
        }

        return fired;
    }
}

/// <summary>Declaration-time validation of <c>log_on=</c> rules.</summary>
public static class LogTriggerValidation
{
    /// <summary>
    /// Validate triggers against a declared tag type — pydoover
    /// <c>_allowed_log_on_for_type</c> + <c>_normalise_log_on</c>, which raise
    /// <c>TypeError</c> at declaration time.
    /// </summary>
    public static void Validate(string tagType, IReadOnlyList<LogTrigger> triggers)
    {
        var numeric = tagType is "number" or "integer" or "float";
        var state = tagType is "boolean" or "string";
        if (!numeric && !state)
        {
            throw new InvalidOperationException(
                $"log_on is not supported for tag_type '{tagType}'; supported types are: "
                + "number, integer, float, boolean, string.");
        }

        foreach (var trigger in triggers)
        {
            if (numeric != trigger.IsNumericTrigger)
            {
                throw new InvalidOperationException(
                    $"{tagType} log_on accepts "
                    + (numeric ? "Cross, Rise, Fall, Delta" : "AnyChange, Enter, Exit")
                    + $" descriptors, got {trigger.KindName}.");
            }
        }
    }
}
