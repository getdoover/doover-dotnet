using Doover;
using Doover.Docker;
using Doover.Ui;
using Microsoft.Extensions.Logging;

namespace LevelSensor;

/// <summary>
/// pydoover <c>AnalogLevelSensorApplication</c> — <c>application.py</c>.
/// <para>
/// Read an analog-input pin (mA) from the platform interface, convert it to a
/// level (m) / filled percentage / volume through the typed deployment config
/// (volume curve included), and publish the three as declared tags that the
/// declared UI references. The UI mirrors <c>AnalogLevelSensorUI.setup</c>'s
/// volume-promotion logic at runtime.
/// </para>
/// </summary>
public sealed class AnalogLevelSensorApp
    : DooverApplication<AnalogLevelSensorConfig, AnalogLevelSensorTags, AnalogLevelSensorUi>
{
    private readonly ILogger _logger = DooverLog.For<AnalogLevelSensorApp>();

    /// <summary>
    /// Set <c>SIMULATE_AI=1</c> to synthesise a noisy 4–20 mA signal instead of
    /// reading the platform interface — handy for driving the UI without hardware.
    /// </summary>
    private readonly bool _simulate =
        Environment.GetEnvironmentVariable("SIMULATE_AI") is { Length: > 0 } value && value != "0";

    private PlatformClient? _platform;
    private ulong _rng = (ulong)DateTimeOffset.UtcNow.Ticks | 1;
    private ulong _tick;

    protected override AnalogLevelSensorUi BuildUi(AnalogLevelSensorTags tags) => new(tags);

    /// <summary>pydoover setup: <c>loop_target_period = 1 / polling_frequency</c>.</summary>
    public override TimeSpan LoopTargetPeriod =>
        Config.PollingFrequency > 0
            ? TimeSpan.FromSeconds(1.0 / Config.PollingFrequency)
            : TimeSpan.FromSeconds(1);

    protected override async Task SetupAsync(DooverContext context, CancellationToken cancellationToken)
    {
        if (_simulate)
        {
            _logger.LogWarning(
                "SIMULATE_AI set: synthesising AI values (the platform interface is NOT read)");
        }
        else
        {
            var uri = Environment.GetEnvironmentVariable("PLT_URI") ?? PlatformClient.DefaultUri;
            _logger.LogInformation("connecting to the platform interface at {Uri}", uri);
            _platform = new PlatformClient(uri);
        }

        // pydoover `AnalogLevelSensorApplication.setup`.
        await SetPowerPinAsync(true, cancellationToken);

        // pydoover `AnalogLevelSensorUI.setup` — the runtime UI mutations.
        Ui.Volume.Units = Config.VolumeUnits;
        if (!Config.HideVolume)
        {
            // Volume display enabled: promote volume to the primary radial gauge
            // and demote the percentage level to a plain reading below it.
            var maxVolume = GaugeMaxVolume();
            Ui.Volume.WithHidden(false)
                .WithPrecision(Config.VolumeDecimalPrecision)
                .WithForm(Widget.Radial)
                .WithRanges(
                    new UiRange("Low", 0, AnalogLevelSensorUi.LowBand * maxVolume, Colour.Blue),
                    new UiRange("Good", AnalogLevelSensorUi.LowBand * maxVolume, maxVolume, Colour.Green))
                .WithPosition(10);

            Ui.Percentage.Form = null;
            Ui.Percentage.Ranges = null;
            Ui.Percentage.WithPosition(20);

            Ui.LevelReading.WithPosition(30);
        }
    }

    protected override async Task MainLoopAsync(DooverContext context, CancellationToken cancellationToken)
    {
        var reading = _simulate
            ? SimulatedMilliamps()
            : await _platform!.FetchAiAsync((int)Config.AiPin, cancellationToken);

        _logger.LogInformation("Level sensor reading: {Reading}", reading);

        // pydoover: below the mA floor means no sensor, or a fault; skip the tags.
        if (reading < Config.SensorMinimumMa)
        {
            return;
        }

        await SetPowerPinAsync(true, cancellationToken);

        if (FilledPercentage(reading) is { } percentage)
        {
            await Tags.LevelFilledPercentage.SetAsync(percentage, cancellationToken);
        }

        await Tags.LevelReading.SetAsync(LevelReading(reading), cancellationToken);
        await Tags.RawLevelReading.SetAsync(reading, cancellationToken);

        if (!Config.HideVolume && Volume(reading) is { } volume)
        {
            await Tags.LevelVolume.SetAsync(volume, cancellationToken);
        }
    }

    /// <summary>pydoover <c>on_shutdown_at</c>: de-power the sensor.</summary>
    protected override async Task OnShutdownAsync(
        DooverContext context,
        CancellationToken cancellationToken)
    {
        await SetPowerPinAsync(false, cancellationToken);
        _platform?.Dispose();
    }

    // -----------------------------------------------------------------------
    // The conversion chain, from application.py
    // -----------------------------------------------------------------------

    /// <summary>Sorted level/volume pairs (Python <c>_get_volume</c>'s <c>points</c>).</summary>
    private List<(double Level, double Volume)> CurvePoints() =>
        Config.VolumeCurve
            .Select(point => (point.Level, point.Volume))
            .OrderBy(point => point.Level)
            .ThenBy(point => point.Volume)
            .ToList();

    /// <summary>
    /// Python <c>_map_value</c>: a linear map, inverted for Radar sensors when
    /// inversion is requested.
    /// </summary>
    private double MapValue(
        double value,
        double lowA,
        double highA,
        double lowB,
        double highB,
        bool invert)
    {
        if (invert && Config.SensorType == SensorType.Radar)
        {
            return (highB - lowB) - ((value - lowA) / (highA - lowA) * (highB - lowB));
        }

        return ((value - lowA) / (highA - lowA) * (highB - lowB)) + lowB;
    }

    private double SensorPercentage(double reading) =>
        MapValue(reading, Config.SensorMinimumMa, Config.SensorMaximumMa, 0, 100, invert: true);

    private double LevelReading(double reading) => MapValue(
        SensorPercentage(reading),
        0,
        100,
        Config.SensorMinimumMetres,
        Config.SensorMaximumMetres,
        invert: false);

    private double? FilledPercentage(double reading)
    {
        var level = LevelReading(reading);
        var points = CurvePoints();
        if (points.Count < 2)
        {
            return MapValue(level, Config.EmptyLevel, Config.FullLevel, 0, 100, invert: false);
        }

        if (InterpolateVolume(level, points) is not { } volume)
        {
            return null;
        }

        var maxVolume = points.Max(point => point.Volume);
        return Math.Round(volume / maxVolume * 100.0 * 1000.0) / 1000.0;
    }

    private double? Volume(double reading)
    {
        var points = CurvePoints();
        if (points.Count >= 2)
        {
            return InterpolateVolume(LevelReading(reading), points);
        }

        return FilledPercentage(reading) is { } percentage
            ? Config.MaxVolume * (percentage / 100.0)
            : null;
    }

    /// <summary>
    /// The full-scale value for the volume gauge (<c>app_ui.py
    /// _gauge_max_volume</c>): the top of the volume curve when one is
    /// configured, else the max volume.
    /// </summary>
    private double GaugeMaxVolume()
    {
        var points = CurvePoints();
        return points.Count >= 2 ? points.Max(point => point.Volume) : Config.MaxVolume;
    }

    /// <summary>
    /// Python <c>_get_volume</c>: interpolate within the curve, extrapolating off
    /// the nearest end segment outside it — so a misconfiguration shows up rather
    /// than being hidden.
    /// </summary>
    private static double? InterpolateVolume(double level, List<(double Level, double Volume)> points)
    {
        if (points.Count == 0)
        {
            return null;
        }

        for (var i = 0; i + 1 < points.Count; i++)
        {
            var (x1, y1) = points[i];
            var (x2, y2) = points[i + 1];
            if (x1 <= level && level <= x2)
            {
                return y1 + ((level - x1) * (y2 - y1) / (x2 - x1));
            }
        }

        if (points.Count < 2)
        {
            return points[0].Volume;
        }

        var (ex1, ey1) = level < points[0].Level ? points[0] : points[^2];
        var (ex2, ey2) = level < points[0].Level ? points[1] : points[^1];
        return ey1 + ((level - ex1) * (ey2 - ey1) / (ex2 - ex1));
    }

    private async Task SetPowerPinAsync(bool high, CancellationToken cancellationToken)
    {
        if (Config.PowerPin is { } pin && _platform is { } platform)
        {
            await platform.SetDoAsync((int)pin, high, cancellationToken);
        }
    }

    /// <summary>A cheap xorshift64 in [0, 1) — enough entropy for visible sensor noise.</summary>
    private double NextRandom()
    {
        var x = _rng;
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        _rng = x;
        return (x >> 11) / (double)(1UL << 53);
    }

    /// <summary>A plausible 4–20 mA signal: a mid-range base plus slow drift and noise.</summary>
    private double SimulatedMilliamps()
    {
        _tick++;
        var drift = 6.0 * Math.Sin(_tick * 0.01);
        var noise = (NextRandom() - 0.5) * 1.0;
        return Math.Clamp(12.0 + drift + noise, 4.0, 20.0);
    }
}
