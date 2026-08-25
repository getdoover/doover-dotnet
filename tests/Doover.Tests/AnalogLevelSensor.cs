using Doover.Config;
using Doover.Docker;
using Doover.Tags;
using Doover.Ui;

namespace Doover.Tests;

/// <summary>
/// A C# replica of the Python <c>analog-level-sensor</c> app's declarations
/// (<c>app_config.py</c> / <c>app_tags.py</c> / <c>app_ui.py</c>), used by the
/// golden-file tests.
/// <para>
/// It exists to be compared against that app's real, pydoover-generated
/// <c>doover_config.json</c> — which makes it the strongest parity check in the
/// suite: a whole app's config and UI schema, byte for byte, through the same
/// export path a C# app would use.
/// </para>
/// </summary>
internal static class AnalogLevelSensor
{
    /// <summary>
    /// Boundary between the "Low" and "Good" colour bands, as a fraction of the
    /// gauge's full-scale value (<c>app_ui.py _LOW_BAND</c>).
    /// </summary>
    internal const double LowBand = 0.15;

    /// <summary>pydoover <c>VolumeCurvePoint(config.Object)</c>.</summary>
    internal sealed class VolumeCurvePoint
    {
        [Config(Description = "Level / depth in metres")]
        public double Level { get; set; }

        [Config(Description = "Volume in configured volume units")]
        public double Volume { get; set; }
    }

    /// <summary>
    /// pydoover <c>config.Enum(choices=["Submersible", "Radar", "Radar Inverted"])</c>
    /// — the choice strings come from splitting the member names on camel case.
    /// </summary>
    internal enum SensorType
    {
        Submersible,
        Radar,
        RadarInverted,
    }

    /// <summary>pydoover <c>AnalogLevelSensorConfig(config.Schema)</c>.</summary>
    internal sealed class Config
    {
        [Config(Title = "AI Pin", Description = "Analog input pin number")]
        public long AiPin { get; set; }

        [Config(Description = "Maximum sensor depth (m)")]
        public double SensorMaximumMetres { get; set; }

        [Config(Description = "Level reading when full (m)")]
        public double FullLevel { get; set; }

        [Config(Title = "Sensor Minimum mA", Description = "Minimum sensor output (mA)", Default = 4.0)]
        public double SensorMinimumMa { get; set; }

        [Config(Title = "Sensor Maximum mA", Description = "Maximum sensor output (mA)", Default = 20.0)]
        public double SensorMaximumMa { get; set; }

        [Config(Description = "Minimum sensor depth (m)", Default = 0.0)]
        public double SensorMinimumMetres { get; set; }

        [Config(Description = "Level reading when empty (m)", Default = 0.0)]
        public double EmptyLevel { get; set; }

        [Config(Description = "Digital output pin to power the sensor")]
        public long? PowerPin { get; set; }

        [Config(Description = "How often to poll the sensor (Hz)", Default = 1.0)]
        public double PollingFrequency { get; set; }

        [Config(
            Description = "Type of sensor. Radar inverted reads like a submersible sensor.",
            Default = SensorType.Submersible)]
        public SensorType SensorType { get; set; }

        [Config(ItemTitle = "Volume Curve Point")]
        public List<VolumeCurvePoint> VolumeCurve { get; set; } = [];

        [Config(Description = "Whether to hide the tank volume in the UI", Default = true)]
        public bool HideVolume { get; set; }

        [Config(
            Description = "Maximum tank volume in the configured volume units, used when no "
                          + "volume curve is configured",
            Default = 100000.0)]
        public double MaxVolume { get; set; }

        [Config(
            Description = "Units to display the volume reading in (e.g. L, kL, gal)",
            Default = "L")]
        public string VolumeUnits { get; set; } = "L";

        [Config(
            Description = "Number of decimal places to show for the volume reading",
            Default = 0)]
        public long VolumeDecimalPrecision { get; set; }

        // Only read at deploy time (it drives the app's slot in the UI); the
        // marker element supplies its own canonical title and description.
        public ApplicationPosition Position { get; set; }
    }

    /// <summary>pydoover <c>AnalogLevelSensorTags(Tags)</c> — <c>app_tags.py</c>.</summary>
    internal sealed class Tags : TagsCollection
    {
        [Tag(Live = true, DefaultNull = true)]
        public Tag<double> LevelFilledPercentage { get; private set; } = null!;

        [Tag(Live = true, DefaultNull = true)]
        public Tag<double> LevelReading { get; private set; } = null!;

        [Tag(DefaultNull = true)]
        public Tag<double> RawLevelReading { get; private set; } = null!;

        [Tag(DefaultNull = true)]
        public Tag<double> LevelVolume { get; private set; } = null!;
    }

    /// <summary>
    /// pydoover <c>AnalogLevelSensorUI(ui.UI)</c> — <c>app_ui.py</c>, class body
    /// only. pydoover's <c>UI.export()</c> does not run <c>setup()</c>, so the
    /// runtime volume-promotion logic lives in the application, not here.
    /// </summary>
    internal sealed class Ui : UiTree
    {
        public Ui(Tags tags)
        {
            Percentage = new NumericVariable("Level")
                .WithUnits("%")
                .WithValue(tags.LevelFilledPercentage)
                .WithPrecision(1)
                .WithForm(Widget.Radial)
                .WithRanges(
                    new UiRange("Low", 0, LowBand * 100.0, Colour.Blue),
                    new UiRange("Good", LowBand * 100.0, 100, Colour.Green));

            LevelReading = new NumericVariable("Level Reading")
                .WithUnits("m")
                .WithValue(tags.LevelReading)
                .WithPrecision(2);

            Volume = new NumericVariable("Volume")
                .WithUnits("L")
                .WithValue(tags.LevelVolume)
                .WithPrecision(0)
                .WithHidden(true);
        }

        public NumericVariable Percentage { get; }

        public NumericVariable LevelReading { get; }

        public NumericVariable Volume { get; }
    }

    /// <summary>
    /// The application shell — enough of it for the host's export path to run
    /// end to end.
    /// </summary>
    internal sealed class App : DooverApplication<Config, Tags, Ui>
    {
        protected override Ui BuildUi(Tags tags) => new(tags);

        protected override Task MainLoopAsync(DooverContext context, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
