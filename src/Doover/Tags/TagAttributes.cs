using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Tags;

/// <summary>
/// Declares one tag on a <see cref="Tag{T}"/> property of a
/// <see cref="TagsCollection"/> — the C# spelling of pydoover's
/// <c>Tag("number", default=None, live=True)</c>.
/// <para>The property name is the tag name unless <see cref="Name"/> overrides it.</para>
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class TagAttribute : Attribute
{
    /// <summary>Tag name override. Defaults to the property name in snake_case.</summary>
    public string? Name { get; set; }

    /// <summary>
    /// pydoover <c>live=True</c> — the tag is republished as a one-shot message
    /// each loop iteration while some user is watching it.
    /// </summary>
    public bool Live { get; set; }

    /// <summary>
    /// The declared default. The boxed CLR type decides the JSON flavour, so
    /// <c>Default = 0</c> and <c>Default = 0.0</c> differ.
    /// </summary>
    public object? Default { get; set; }

    /// <summary>
    /// Declare <c>default=None</c> — a JSON <c>null</c> default, which is
    /// pydoover's most common tag declaration and is <em>not</em> the same as
    /// declaring no default at all (that is <c>NotSet</c>, and omits the
    /// <c>:default</c> suffix from the tag's UI reference).
    /// </summary>
    public bool DefaultNull { get; set; }
}

/// <summary>
/// Base of the <c>log_on=</c> attributes: an auto-logging rule declared on a
/// tag property. Several may be applied to one tag; they are OR-ed.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = true)]
public abstract class LogOnAttribute : Attribute
{
    internal abstract LogTrigger Build();
}

/// <summary>
/// pydoover <c>Cross(*thresholds, deadband=…)</c> — log on crossing any
/// threshold in either direction. Numeric tags only.
/// </summary>
public sealed class LogOnCrossAttribute : LogOnAttribute
{
    public LogOnCrossAttribute(params double[] thresholds)
    {
        Thresholds = thresholds;
    }

    public double[] Thresholds { get; }

    /// <summary>Hysteresis band; crossings fire only beyond <c>Deadband / 2</c>.</summary>
    public double Deadband { get; set; }

    internal override LogTrigger Build() => LogTrigger.Cross(Thresholds).WithDeadband(Deadband);
}

/// <summary>pydoover <c>Rise(*thresholds)</c> — rising crossings only.</summary>
public sealed class LogOnRiseAttribute : LogOnAttribute
{
    public LogOnRiseAttribute(params double[] thresholds)
    {
        Thresholds = thresholds;
    }

    public double[] Thresholds { get; }

    public double Deadband { get; set; }

    internal override LogTrigger Build() => LogTrigger.Rise(Thresholds).WithDeadband(Deadband);
}

/// <summary>pydoover <c>Fall(*thresholds)</c> — falling crossings only.</summary>
public sealed class LogOnFallAttribute : LogOnAttribute
{
    public LogOnFallAttribute(params double[] thresholds)
    {
        Thresholds = thresholds;
    }

    public double[] Thresholds { get; }

    public double Deadband { get; set; }

    internal override LogTrigger Build() => LogTrigger.Fall(Thresholds).WithDeadband(Deadband);
}

/// <summary>
/// pydoover <c>Delta(amount=…)</c> or <c>Delta(percent=…)</c> — exactly one of
/// the two. Numeric tags only.
/// </summary>
public sealed class LogOnDeltaAttribute : LogOnAttribute
{
    /// <summary>Absolute movement from the last value this trigger fired on.</summary>
    public object? Amount { get; set; }

    /// <summary>Movement as a percentage of the baseline's magnitude.</summary>
    public object? Percent { get; set; }

    internal override LogTrigger Build() => (Amount, Percent) switch
    {
        (not null, null) => LogTrigger.DeltaAmount(Convert.ToDouble(Amount)),
        (null, not null) => LogTrigger.DeltaPercent(Convert.ToDouble(Percent)),
        _ => throw new InvalidOperationException(
            "LogOnDelta requires exactly one of Amount or Percent"),
    };
}

/// <summary>pydoover <c>AnyChange()</c>. Boolean/string tags only.</summary>
public sealed class LogOnAnyChangeAttribute : LogOnAttribute
{
    internal override LogTrigger Build() => LogTrigger.AnyChange();
}

/// <summary>pydoover <c>Enter(value)</c>. Boolean/string tags only.</summary>
public sealed class LogOnEnterAttribute : LogOnAttribute
{
    public LogOnEnterAttribute(object value)
    {
        Value = value;
    }

    public object Value { get; }

    internal override LogTrigger Build() => LogTrigger.Enter(JsonUtil.FromClr(Value));
}

/// <summary>pydoover <c>Exit(value)</c>. Boolean/string tags only.</summary>
public sealed class LogOnExitAttribute : LogOnAttribute
{
    public LogOnExitAttribute(object value)
    {
        Value = value;
    }

    public object Value { get; }

    internal override LogTrigger Build() => LogTrigger.Exit(JsonUtil.FromClr(Value));
}
