using System.Text.Json.Nodes;
using Doover.Ui;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// Replays the pydoover-generated UI-element fixtures: each case constructs the
/// equivalent element and compares its serialized JSON — key order included —
/// with pydoover's own <c>to_dict()</c>.
/// <para>
/// Positions are assigned the way the generator does: pydoover's global position
/// counter is reset to 50 per case, so each element here is walked with a fresh
/// counter.
/// </para>
/// </summary>
public class UiElementTests
{
    /// <summary>A <c>$tag.app()</c> reference like the generator's tag bindings.</summary>
    private static UiValue TagRef(string name, string tagType, JsonNode? declaredDefault, bool hasDefault, bool live) =>
        UiValue.TagReference(name, tagType, declaredDefault, hasDefault, live);

    /// <summary>The children shared by the container cases.</summary>
    private static UiElement[] SubmoduleChildren() =>
    [
        new NumericVariable("Speed").WithValue(TagRef("speed", "number", null, true, true)),
        new Button("Reset"),
    ];

    /// <summary>Build the C# equivalent of one generator case.</summary>
    private static UiElement? Build(string caseName) => caseName switch
    {
        // -- containers --
        "container_plain" => new Container("Group").WithChildren(SubmoduleChildren()),
        "container_explicit_position_child" => new Container("Group")
            .WithChild(new TextVariable("Status").WithPosition(7))
            .WithChild(new Switch("Pump"))
            .WithPosition(99),
        "container_nested" => new Container("Outer")
            .WithChild(new NumericVariable("Top"))
            .WithChild(new Container("Inner").WithChild(new Button("Deep")))
            .WithChild(new BooleanVariable("Flag")),
        "submodule_plain" => new Submodule("Pump Details").WithChildren(SubmoduleChildren()),
        "submodule_status_and_collapsed" => new Submodule("Pump Details")
            .WithStatus("OK")
            .WithIsCollapsed(true),
        "submodule_status_none" => new Submodule("Pump Details").WithNullStatus(),
        "submodule_default_open_beats_is_collapsed" => new Submodule("Pump Details")
            .WithIsCollapsed(true)
            .WithDefaultOpen(true),
        "submodule_default_open_tag" => new Submodule("Pump Details")
            .WithDefaultOpen(TagRef("pump_open", "boolean", JsonValue.Create(false), true, false)),
        "tabs_plain" => new TabContainer("Views").WithChildren(SubmoduleChildren()),
        "tabs_default_page" => new TabContainer("Views")
            .WithChild(new TextVariable("A"))
            .WithDefaultPage(1),
        "remote_component_plain" => new RemoteComponent("Widget", "https://example.com/c.js"),
        "remote_component_extras" => new RemoteComponent("Widget", "https://example.com/c.js")
            .WithChild(new Button("Go"))
            .WithExtra("foo", "bar")
            .WithExtra("answer", JsonUtil.Number(42)),

        // -- cameras --
        "camera_live_view" => new CameraLiveView("front", "hls", true),
        "camera_live_view_named" => new CameraLiveView("Front Camera", "front", "rtsp", false),
        "camera_history" => new CameraHistory("front"),
        "camera_history_named" => new CameraHistory("Back History", "back"),

        // -- connection info --
        "connection_info_default" => new ConnectionInfo(ConnectionType.Constant),
        "connection_info_periodic_full" => new ConnectionInfo(ConnectionType.Periodic)
            .WithConnectionPeriod(600)
            .WithNextConnection(300)
            .WithOfflineAfter(3600)
            .WithAllowedMisses(3),
        "connection_info_offline_after_only" =>
            new ConnectionInfo(ConnectionType.Constant).WithOfflineAfter(7200),

        // -- multiplot --
        "multiplot_minimal" => new Multiplot("Trends").WithSeries(
            new Series("Level", TagRef("level", "number", null, true, false))),
        "multiplot_full" => new Multiplot("Trends")
            .WithSeries(new Series("Level", TagRef("level", "number", null, true, true))
                .WithDataType("number")
                .WithActive(true)
                .WithColour(Colour.Blue)
                .WithIcon("droplet")
                .WithSharedAxis(true)
                .WithUnits("%")
                .WithAxisRange(JsonUtil.Number(0), JsonValue.Create("auto"))
                .WithRanges(new UiRange("Low", 0, 15.0, Colour.Blue))
                .WithThresholds(new Threshold("High", 80, Colour.Red)))
            .WithSeries(new Series("Pump State", TagRef("pump", "boolean", null, false, false))
                .WithName("pump_series")
                .WithDataType("boolean")
                .WithSharedAxis("left")
                .WithStepLabels("Off", "On"))
            .WithSeries(new Series("No Lookup", UiValue.Missing))
            .WithEarliestDataTime(1_767_323_045)
            .WithDefaultZoom("7d")
            .WithDefaultRangeView(RangeView.Zone),

        // -- timestamp --
        "timestamp_unset" => new Timestamp("Last Seen"),
        "timestamp_int_ms" => new Timestamp("Last Seen").WithValue(1_700_000_000_000L),
        // pydoover converts the datetime to epoch milliseconds.
        "timestamp_datetime" => new Timestamp("Last Seen").WithValue(1_767_323_045_000L),
        "timestamp_precision_quirk" => new Timestamp("Next Run")
            .WithValue(1_700_000_000_000L)
            .WithPrecision("second")
            .WithAbsoluteFormat("%Y-%m-%d %H:%M"),
        "timestamp_tag_live" => new Timestamp("Last Report")
            .WithValue(TagRef("last_report", "number", null, true, true)),

        // -- parameter inputs --
        "float_input_plain" => new FloatInput("Target Level"),
        "float_input_bounds_flavours" => new FloatInput("Target Level")
            .WithMinValue(0)
            .WithMaxValue(1.5),
        "float_input_full_interaction" => new FloatInput("Target Level")
            .WithMinValue(-10.5)
            .WithMaxValue(100)
            .WithDefault(42L)
            .WithRequiresConfirm(true)
            .WithShowActivity(false)
            .WithUnits("%"),
        "text_input_plain" => new TextInput("Notes"),
        "text_input_area" => new TextInput("Notes").WithIsTextArea(true),
        "datetime_input_plain" => new DatetimeInput("Start At"),
        "datetime_input_full" => new DatetimeInput("Start At")
            .WithPickers("date")
            .WithDirection("past")
            .WithMaxPast(TimeSpan.FromDays(7))
            .WithMaxFuture(TimeSpan.FromHours(1)),
        "time_input_plain" => new TimeInput("Run At"),

        // -- regression coverage for the rest of the element surface --
        "numeric_variable_full" => new NumericVariable("Level")
            .WithValue(TagRef("level", "number", null, true, true))
            .WithPrecision(1)
            .WithForm(Widget.Radial)
            .WithRanges(new UiRange("Low", 0, 15.0, Colour.Blue))
            .WithUnits("%"),
        "button_with_default" => new Button("Pump").WithDefault(true).WithDisabled(false),
        "slider_defaults" => new Slider("Speed Limit"),
        "select_options" => new Select("Mode")
            .WithOption("Fast Mode")
            .WithOption("Slow Mode"),
        "warning_indicator" => new WarningIndicator("Low Level"),

        // -- command audit / retry --
        "button_command_retry_timeout" => new Button("Restart")
            .WithCommandTimeout(TimeSpan.FromSeconds(10))
            .WithCommandRetryTimeout(TimeSpan.FromSeconds(30)),
        "button_confirm_audit_flag" => new Button("Reset")
            .WithRequiresConfirm(new ConfirmDialog().WithTitle("Sure?").WithAudit(true)),
        "switch_confirm_audit_config" => new Switch("Bypass")
            .WithRequiresConfirm(new ConfirmDialog()
                .WithTitle("Bypass interlock?")
                .WithWarningReason("This disables a safety interlock.")
                .WithAudit(new AuditConfig()
                    .WithRequired(true)
                    .WithLabel("Why?")
                    .WithPlaceholder("e.g. leak test"))),

        _ => null,
    };

    [Fact]
    public void UiElementsMatchPydoover()
    {
        var cases = Fixture.LoadCompatArray("ui_elements.json");
        Assert.True(cases.Count >= 42, $"fixture corpus unexpectedly small: {cases.Count}");

        foreach (var entry in cases)
        {
            var id = JsonUtil.GetString(entry, "case")!;
            var element = Build(id)
                ?? throw new InvalidOperationException($"fixture case '{id}' has no C# construction");

            // The generator resets pydoover's global position counter to 50
            // before each case; replicate with a fresh depth-first walk.
            AssignPositions(element);

            var actual = PythonJson.Dump(element.ToJson());
            var expected = PythonJson.Dump(JsonUtil.Get(entry, "expected"));
            Assert.Equal(expected, actual);
        }
    }

    /// <summary>
    /// The same depth-first walk <see cref="UiTree.AssignPositions"/> performs,
    /// applied to one element with its own counter.
    /// </summary>
    private static void AssignPositions(UiElement element)
    {
        var tree = new SingleElementTree(element);
        tree.AssignPositions();
    }

    private sealed class SingleElementTree : UiTree
    {
        private readonly UiElement _element;

        internal SingleElementTree(UiElement element)
        {
            _element = element;
        }

        protected override IReadOnlyList<UiElement> CollectChildren() => [_element];
    }
}
