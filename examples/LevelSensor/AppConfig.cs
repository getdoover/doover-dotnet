using Doover.Config;

namespace LevelSensor;

/// <summary>pydoover <c>VolumeCurvePoint(config.Object)</c> — <c>app_config.py</c>.</summary>
public sealed class VolumeCurvePoint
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
public enum SensorType
{
    Submersible,
    Radar,
    RadarInverted,
}

/// <summary>
/// pydoover <c>AnalogLevelSensorConfig(config.Schema)</c> — <c>app_config.py</c>.
/// <para>
/// Property order is the schema's element order, and every
/// <c>Description</c> is the element's operator-facing help text. Export it with
/// <c>level-sensor export</c>.
/// </para>
/// </summary>
public sealed class AnalogLevelSensorConfig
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
        Description = "Maximum tank volume in the configured volume units, used when no volume "
                      + "curve is configured",
        Default = 100000.0)]
    public double MaxVolume { get; set; }

    [Config(
        Description = "Units to display the volume reading in (e.g. L, kL, gal)",
        Default = "L")]
    public string VolumeUnits { get; set; } = "L";

    [Config(Description = "Number of decimal places to show for the volume reading", Default = 0)]
    public long VolumeDecimalPrecision { get; set; }

    // Only read at deploy time (it drives the app's slot in the UI); the marker
    // element supplies its own canonical title and description.
    public ApplicationPosition Position { get; set; }
}
