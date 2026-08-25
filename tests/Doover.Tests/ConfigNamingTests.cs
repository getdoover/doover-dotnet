using Doover.Config;

namespace Doover.Tests;

/// <summary>
/// The name conversions that keep a C# schema and a Python one describing the
/// same config. A drift here silently renames a deployment-config key, so each
/// rule gets a case.
/// </summary>
public class ConfigNamingTests
{
    [Theory]
    [InlineData("Sensor Minimum mA", "sensor_minimum_ma")]
    [InlineData("AI Pin", "ai_pin")]
    [InlineData("Volume Curve Point", "volume_curve_point")]
    // Everything outside [0-9a-zA-Z_ ] is dropped, not transliterated.
    [InlineData("weird-Name (v2)!", "weirdname_v2")]
    [InlineData("Level", "level")]
    public void SanitizeDisplayNameMatchesPydoover(string title, string expected) =>
        Assert.Equal(expected, ConfigNaming.SanitizeDisplayName(title));

    [Theory]
    [InlineData("AiPin", "ai_pin")]
    // A run of capitals is one word, so an acronym doesn't shatter.
    [InlineData("AIPin", "ai_pin")]
    [InlineData("SensorMinimumMA", "sensor_minimum_ma")]
    [InlineData("SensorMaximumMetres", "sensor_maximum_metres")]
    [InlineData("VolumeDecimalPrecision", "volume_decimal_precision")]
    [InlineData("Level", "level")]
    public void PropertyNamesConvertToConfigKeys(string property, string expected) =>
        Assert.Equal(expected, ConfigNaming.ToSnakeCase(property));

    [Theory]
    [InlineData("AiPin", "Ai Pin")]
    [InlineData("AIPin", "AI Pin")]
    [InlineData("SensorType", "Sensor Type")]
    [InlineData("Level", "Level")]
    public void PropertyNamesConvertToDisplayTitles(string property, string expected) =>
        Assert.Equal(expected, ConfigNaming.ToDisplayTitle(property));

    [Theory]
    [InlineData("RadarInverted", "Radar Inverted")]
    [InlineData("Submersible", "Submersible")]
    [InlineData("OnlyChanged", "Only Changed")]
    public void EnumMemberNamesConvertToChoiceStrings(string member, string expected) =>
        Assert.Equal(expected, ConfigNaming.CamelToTitle(member));

    /// <summary>
    /// The invariant that ties the two directions together: a property's derived
    /// title must sanitize back to its derived key, or C# and Python would
    /// disagree on the key for the same declaration.
    /// </summary>
    [Theory]
    [InlineData("AiPin")]
    [InlineData("AIPin")]
    [InlineData("SensorMinimumMa")]
    [InlineData("VolumeDecimalPrecision")]
    [InlineData("Level")]
    public void ADerivedTitleSanitizesBackToTheDerivedKey(string property) =>
        Assert.Equal(
            ConfigNaming.ToSnakeCase(property),
            ConfigNaming.SanitizeDisplayName(ConfigNaming.ToDisplayTitle(property)));

    [Theory]
    [InlineData("ai_pin", true)]
    [InlineData("Sensor Minimum mA", true)]
    [InlineData("kebab-case", true)]
    [InlineData("dots.bad", false)]
    [InlineData("", false)]
    public void KeyValidationMatchesPydooverCheckKey(string key, bool valid) =>
        Assert.Equal(valid, ConfigNaming.IsValidKey(key));
}
