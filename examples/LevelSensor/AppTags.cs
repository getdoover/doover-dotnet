using Doover.Tags;

namespace LevelSensor;

/// <summary>pydoover <c>AnalogLevelSensorTags(Tags)</c> — <c>app_tags.py</c>.</summary>
public sealed class AnalogLevelSensorTags : TagsCollection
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
