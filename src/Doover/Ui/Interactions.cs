using System.Text.Json.Nodes;
using Doover.Tags;
using Doover.Utils;

namespace Doover.Ui;

/// <summary>
/// The shared body of pydoover's <c>ui.Interaction</c> family — the elements
/// that accept commands.
/// </summary>
public abstract class Interaction<TSelf> : UiElement<TSelf>
    where TSelf : Interaction<TSelf>
{
    // Interactions default showActivity to unset (pydoover's
    // `Interaction.__init__` overrides Element's True with NotSet).
    protected Interaction(string displayName) : base(displayName, showActivity: null)
    {
        Value = UiValue.Missing;
    }

    /// <summary>The element type on the wire, e.g. <c>uiButton</c>.</summary>
    protected abstract string ElementType { get; }

    public override bool IsInteraction => true;

    /// <summary>
    /// The <c>currentValue</c> slot. Missing (the default) derives
    /// <c>$cmds.app().&lt;name&gt;</c> at serialization time, exactly like
    /// pydoover's <c>Interaction.__init__</c>.
    /// </summary>
    public UiValue Value { get; set; }

    /// <summary>
    /// The default command value; also appended to the derived
    /// <c>$cmds.app().&lt;name&gt;::&lt;default&gt;</c> reference.
    /// </summary>
    public JsonNode? Default { get; set; }

    /// <summary>
    /// A bare <c>true</c>/<c>false</c>, or a <see cref="ConfirmDialog"/>'s JSON
    /// (pydoover accepts <c>bool | ConfirmDialog</c>).
    /// </summary>
    public JsonNode? RequiresConfirm { get; set; }

    /// <summary>Emitted as <c>global</c>.</summary>
    public bool? GlobalInteraction { get; set; }

    /// <summary>Emitted as <c>commandTimeout</c> (pydoover <c>duration_ms</c>).</summary>
    public long? CommandTimeoutMs { get; set; }

    /// <summary>
    /// Emitted as <c>commandRetryTimeout</c>: the maximum <em>additional</em>
    /// time the site waits after the user accepts a retry of a timed-out
    /// command. Unset means the site reuses the command timeout.
    /// </summary>
    public long? CommandRetryTimeoutMs { get; set; }

    public bool? Direct { get; set; }

    private TSelf Self => (TSelf)this;

    /// <summary>
    /// Override the <c>currentValue</c> slot (pydoover <c>value=</c>, e.g. a tag
    /// reference). Unset derives <c>$cmds.app().&lt;name&gt;</c>.
    /// </summary>
    public TSelf WithValue(UiValue value)
    {
        Value = value;
        return Self;
    }

    public TSelf WithValue(ITag tag)
    {
        Value = UiValue.FromTag(tag);
        return Self;
    }

    public TSelf WithDefault(bool value) => WithDefault(JsonValue.Create(value));

    public TSelf WithDefault(string value) => WithDefault(JsonValue.Create(value));

    public TSelf WithDefault(double value) => WithDefault(JsonUtil.Number(value));

    public TSelf WithDefault(long value) => WithDefault(JsonUtil.Number(value));

    public TSelf WithDefault(JsonNode? value)
    {
        Default = JsonUtil.Clone(value);
        return Self;
    }

    /// <summary>Require a confirmation dialog, using the site's default one.</summary>
    public TSelf WithRequiresConfirm(bool requiresConfirm)
    {
        RequiresConfirm = JsonValue.Create(requiresConfirm);
        return Self;
    }

    /// <summary>Require a customized confirmation dialog.</summary>
    public TSelf WithRequiresConfirm(ConfirmDialog dialog)
    {
        RequiresConfirm = dialog.ToJson();
        return Self;
    }

    public TSelf WithGlobalInteraction(bool global)
    {
        GlobalInteraction = global;
        return Self;
    }

    /// <summary>
    /// How long the site waits for the device to acknowledge a command before
    /// marking it failed (emitted in milliseconds).
    /// </summary>
    public TSelf WithCommandTimeout(TimeSpan timeout)
    {
        CommandTimeoutMs = (long)timeout.TotalMilliseconds;
        return Self;
    }

    /// <summary>
    /// The maximum <em>additional</em> time the site waits after the user accepts
    /// a retry of a timed-out command (emitted in milliseconds). Unset means the
    /// site reuses the command timeout.
    /// </summary>
    public TSelf WithCommandRetryTimeout(TimeSpan timeout)
    {
        CommandRetryTimeoutMs = (long)timeout.TotalMilliseconds;
        return Self;
    }

    /// <summary>
    /// Write commands straight into the <c>ui_cmds</c> aggregate instead of
    /// going through the RPC transaction flow.
    /// </summary>
    public TSelf WithDirect(bool direct)
    {
        Direct = direct;
        return Self;
    }

    /// <summary>
    /// pydoover <c>Interaction.to_dict()</c>: base keys, then
    /// <c>currentValue</c>, <c>requiresConfirm</c>, <c>global</c>,
    /// <c>commandTimeout</c>, <c>commandRetryTimeout</c>, <c>direct</c>,
    /// <c>default</c> (<c>showActivity</c> lands in the base slot when set).
    /// </summary>
    protected JsonObject InteractionJson()
    {
        var json = BaseJson(ElementType);

        JsonNode? current;
        if (Value.IsMissing)
        {
            var reference = $"$cmds.app().{Name}";
            if (Default is not null)
            {
                reference += "::" + UiValue.PythonStr(Default);
            }

            current = JsonValue.Create(reference);
        }
        else
        {
            current = Value.ToJson();
        }

        json["currentValue"] = current;

        AddIfSet(json, "requiresConfirm", RequiresConfirm);

        if (GlobalInteraction is { } global)
        {
            json["global"] = global;
        }

        if (CommandTimeoutMs is { } timeout)
        {
            json["commandTimeout"] = timeout;
        }

        if (CommandRetryTimeoutMs is { } retryTimeout)
        {
            json["commandRetryTimeout"] = retryTimeout;
        }

        if (Direct is { } direct)
        {
            json["direct"] = direct;
        }

        AddIfSet(json, "default", Default);
        return json;
    }
}

/// <summary>A push button (pydoover <c>ui.Button</c>, type <c>uiButton</c>).</summary>
public sealed class Button : Interaction<Button>
{
    public Button(string displayName) : base(displayName)
    {
    }

    protected override string ElementType => "uiButton";

    public bool? Disabled { get; set; }

    /// <summary>Emitted as <c>labelString</c>.</summary>
    public string? LabelString { get; set; }

    public Button WithDisabled(bool disabled)
    {
        Disabled = disabled;
        return this;
    }

    public Button WithLabelString(string label)
    {
        LabelString = label;
        return this;
    }

    public override JsonObject ToJson()
    {
        var json = InteractionJson();
        if (Disabled is { } disabled)
        {
            json["disabled"] = disabled;
        }

        AddIfSet(json, "labelString", LabelString);
        return json;
    }
}

/// <summary>An on/off switch (pydoover <c>ui.Switch</c>, type <c>uiSwitch</c> — no extra keys).</summary>
public sealed class Switch : Interaction<Switch>
{
    public Switch(string displayName) : base(displayName)
    {
    }

    protected override string ElementType => "uiSwitch";

    public override JsonObject ToJson() => InteractionJson();
}

/// <summary>
/// A slider (pydoover <c>ui.Slider</c>, type <c>uiSlider</c>).
/// <c>min</c>/<c>max</c>/<c>stepSize</c>/<c>dualSlider</c>/<c>isInverted</c> are
/// always emitted, with pydoover's defaults.
/// </summary>
public sealed class Slider : Interaction<Slider>
{
    public Slider(string displayName) : base(displayName)
    {
    }

    protected override string ElementType => "uiSlider";

    // pydoover defaults: min_val=0, max_val=100 (ints), step_size=0.1.
    public UiNumber MinValue { get; set; } = 0;

    public UiNumber MaxValue { get; set; } = 100;

    public UiNumber StepSize { get; set; } = 0.1;

    public bool DualSlider { get; set; } = true;

    /// <summary>Emitted as <c>isInverted</c>.</summary>
    public bool Inverted { get; set; } = true;

    /// <summary>e.g. <c>"red,green,blue"</c>.</summary>
    public string? Colours { get; set; }

    public Slider WithMinValue(UiNumber min)
    {
        MinValue = min;
        return this;
    }

    public Slider WithMaxValue(UiNumber max)
    {
        MaxValue = max;
        return this;
    }

    public Slider WithStepSize(UiNumber step)
    {
        StepSize = step;
        return this;
    }

    public Slider WithDualSlider(bool dual)
    {
        DualSlider = dual;
        return this;
    }

    public Slider WithInverted(bool inverted)
    {
        Inverted = inverted;
        return this;
    }

    public Slider WithColours(string colours)
    {
        Colours = colours;
        return this;
    }

    public override JsonObject ToJson()
    {
        var json = InteractionJson();
        json["min"] = MinValue.ToJson();
        json["max"] = MaxValue.ToJson();
        json["stepSize"] = StepSize.ToJson();
        json["dualSlider"] = DualSlider;
        json["isInverted"] = Inverted;
        AddIfSet(json, "colours", Colours);
        return json;
    }
}

/// <summary>A dropdown selection (pydoover <c>ui.Select</c>, type <c>uiSelect</c>).</summary>
public sealed class Select : Interaction<Select>
{
    public Select(string displayName) : base(displayName)
    {
    }

    protected override string ElementType => "uiSelect";

    public IList<SelectOption> Options { get; } = new List<SelectOption>();

    public Select WithOptions(params SelectOption[] options)
    {
        Options.Clear();
        foreach (var option in options)
        {
            Options.Add(option);
        }

        return this;
    }

    /// <summary>Add one choice, by display name.</summary>
    public Select WithOption(string displayName) => WithOption(new SelectOption(displayName));

    public Select WithOption(SelectOption option)
    {
        Options.Add(option);
        return this;
    }

    public override JsonObject ToJson()
    {
        var json = InteractionJson();
        var options = new JsonObject();
        foreach (var option in Options)
        {
            options[option.Name] = option.ToJson();
        }

        json["options"] = options;
        return json;
    }
}

/// <summary>
/// A cancellable warning banner (pydoover <c>ui.WarningIndicator</c>, type
/// <c>uiWarningIndicator</c>; note the snake_case <c>can_cancel</c> wire key).
/// </summary>
public sealed class WarningIndicator : Interaction<WarningIndicator>
{
    public WarningIndicator(string displayName) : base(displayName)
    {
    }

    protected override string ElementType => "uiWarningIndicator";

    public bool CanCancel { get; set; } = true;

    public WarningIndicator WithCanCancel(bool canCancel)
    {
        CanCancel = canCancel;
        return this;
    }

    public override JsonObject ToJson()
    {
        var json = InteractionJson();
        json["can_cancel"] = CanCancel;
        return json;
    }
}
