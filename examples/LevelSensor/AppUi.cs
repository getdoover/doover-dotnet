using Doover.Ui;

namespace LevelSensor;

/// <summary>
/// pydoover <c>AnalogLevelSensorUI(ui.UI)</c> — <c>app_ui.py</c>, class body.
/// <para>
/// The runtime promotion logic from pydoover's <c>UI.setup</c> lives in the
/// application rather than here: pydoover's <c>UI.export()</c> does not run
/// <c>setup()</c>, so the exported schema is the declaration alone.
/// </para>
/// </summary>
public sealed class AnalogLevelSensorUi : UiTree
{
    /// <summary>
    /// The boundary between the "Low" and "Good" colour bands, as a fraction of
    /// the gauge's full-scale value (<c>app_ui.py _LOW_BAND</c>).
    /// </summary>
    public const double LowBand = 0.15;

    public AnalogLevelSensorUi(AnalogLevelSensorTags tags)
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
