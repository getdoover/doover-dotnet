using Doover.Cli;

namespace Doover.Tests;

/// <summary>
/// The argument parser. The contract it exists to keep is "anything pydoover's
/// argparse accepted still parses", so most of these are about accepting a
/// spelling rather than about the value that comes out.
/// </summary>
public class CommandLineTests
{
    [Fact]
    public void TheSectionAndCommandAreTheFirstTwoBareWords()
    {
        var parsed = CommandLine.Parse(["device_agent", "fetch_channel_aggregate", "ui_state"]);

        Assert.Equal("device_agent", parsed.Section);
        Assert.Equal("fetch_channel_aggregate", parsed.Command);
        Assert.Equal(["ui_state"], parsed.Positionals);
    }

    [Theory]
    [InlineData("device-agent", "fetch-channel-aggregate")]
    [InlineData("device_agent", "fetch_channel_aggregate")]
    public void KebabAndSnakeSpellingsBothLand(string section, string command)
    {
        var parsed = CommandLine.Parse([section, command]);

        Assert.Equal("device_agent", parsed.Section);
        Assert.Equal("fetch_channel_aggregate", parsed.Command);
    }

    [Theory]
    [InlineData("--dda-uri", "http://host:1")]
    [InlineData("--dda_uri", "http://host:1")]
    [InlineData("--dda-uri=http://host:1", null)]
    [InlineData("--dda_uri=http://host:1", null)]
    public void AnOptionTakesItsValueSeparatelyOrJoined(string first, string? second)
    {
        string[] args = second is null
            ? ["device_agent", "test_comms", first]
            : ["device_agent", "test_comms", first, second];

        Assert.Equal("http://host:1", CommandLine.Parse(args).GetString("dda_uri"));
    }

    [Fact]
    public void AGlobalOptionMayComeBeforeTheSection()
    {
        // argparse allowed it, so device scripts do it.
        var parsed = CommandLine.Parse(["--debug", "--app-key", "my_app", "device_agent", "test_comms"]);

        Assert.True(parsed.Debug);
        Assert.Equal("device_agent", parsed.Section);
        Assert.Equal("test_comms", parsed.Command);
        Assert.Equal("my_app", parsed.GetString("app_key"));
    }

    [Fact]
    public void AFlagDoesNotSwallowTheFollowingPositional()
    {
        // The bug this guards: treating --save-log as name/value would eat
        // "ui_state" and leave the command with no channel.
        var parsed = CommandLine.Parse(
            ["device_agent", "update_channel_aggregate", "--save-log", "ui_state", """{"a":1}"""]);

        Assert.True(parsed.HasFlag("save_log"));
        Assert.Equal(["ui_state", """{"a":1}"""], parsed.Positionals);
    }

    [Fact]
    public void AnOptionWithNoValueIsAUsageError()
    {
        var error = Assert.Throws<CommandLineException>(
            () => CommandLine.Parse(["device_agent", "test_comms", "--dda-uri"]));

        Assert.Contains("--dda-uri needs a value", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--service-name", "dda")]
    [InlineData("--dda-timeout", "10")]
    [InlineData("--max-conn-attempts", "3")]
    [InlineData("--time-between-connection-attempts", "1")]
    public void AnOptionThisClientNoLongerNeedsIsAcceptedAndDropped(string option, string value)
    {
        // Accepted so old device scripts keep parsing, and dropped rather than
        // stored so it isn't then reported as unknown.
        var parsed = CommandLine.Parse(["device_agent", "test_comms", option, value]);

        parsed.RejectUnknownOptions();
        Assert.Null(parsed.GetString(option.TrimStart('-').Replace('-', '_')));
    }

    [Theory]
    [InlineData("--json")]
    [InlineData("--enable-traceback")]
    public void AnIgnoredFlagIsAcceptedWithoutEatingAnArgument(string flag)
    {
        var parsed = CommandLine.Parse(["device_agent", "fetch_channel_aggregate", flag, "ui_state"]);

        parsed.RejectUnknownOptions();
        Assert.Equal(["ui_state"], parsed.Positionals);
    }

    [Fact]
    public void AnOptionThisCommandNeverReadIsRejected()
    {
        var parsed = CommandLine.Parse(["device_agent", "test_comms", "--qos", "0", "--nonsense", "x"]);

        // Reading qos marks it consumed; --nonsense is what's left.
        Assert.Equal(0, parsed.GetInt64("qos"));
        var error = Assert.Throws<CommandLineException>(parsed.RejectUnknownOptions);
        Assert.Contains("--nonsense", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("--qos", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShellModeIsRejectedWithAReasonRatherThanIgnored()
    {
        var error = Assert.Throws<CommandLineException>(
            () => CommandLine.Parse(["--shell", "device_agent", "test_comms"]));

        Assert.Contains("not supported", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATimestampTakesUnixMillisOrIso8601()
    {
        var millis = CommandLine.Parse(["a", "b", "--before", "1700000000000"]);
        Assert.Equal(1700000000000UL, millis.GetTimestampMs("before"));

        var iso = CommandLine.Parse(["a", "b", "--before", "2023-11-14T22:13:20Z"]);
        Assert.Equal(1700000000000UL, iso.GetTimestampMs("before"));

        // A bare local-looking stamp is read as UTC, not as this machine's zone,
        // so the same script gives the same bound wherever it runs.
        var naive = CommandLine.Parse(["a", "b", "--before", "2023-11-14T22:13:20"]);
        Assert.Equal(1700000000000UL, naive.GetTimestampMs("before"));
    }

    [Fact]
    public void AMalformedTimestampIsAUsageError()
    {
        var parsed = CommandLine.Parse(["a", "b", "--before", "yesterday"]);
        var error = Assert.Throws<CommandLineException>(() => parsed.GetTimestampMs("before"));

        Assert.Contains("--before must be unix milliseconds", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ListsAreCommaSeparated()
    {
        var parsed = CommandLine.Parse(
            ["a", "b", "--field-names", "level, pressure ,flow", "--registers", "1,2,3"]);

        Assert.Equal(["level", "pressure", "flow"], parsed.GetStringList("field_names"));
        Assert.Equal([1, 2, 3], parsed.GetInt32List("registers"));
        Assert.Null(parsed.GetStringList("missing"));
    }

    [Fact]
    public void AnUnparseableNumberNamesTheOptionThatWasWrong()
    {
        var parsed = CommandLine.Parse(["a", "b", "--limit", "lots", "--max-age-secs", "soon"]);

        Assert.Contains(
            "--limit must be an integer",
            Assert.Throws<CommandLineException>(() => parsed.GetInt64("limit")).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "--max-age-secs must be a number",
            Assert.Throws<CommandLineException>(() => parsed.GetSingle("max_age_secs")).Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("1", true)]
    [InlineData("yes", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("no", false)]
    public void ABooleanOptionTakesEitherSpelling(string text, bool expected)
    {
        var parsed = CommandLine.Parse(["a", "b", $"--tcp={text}"]);

        Assert.Equal(expected, parsed.GetBool("tcp"));
    }

    [Fact]
    public void ABooleanOptionIsAlsoAcceptedAsABareFlag()
    {
        Assert.True(CommandLine.Parse(["a", "b", "--tcp"]).GetBool("tcp"));
        // Absent is neither true nor false: the caller decides the default.
        Assert.Null(CommandLine.Parse(["a", "b"]).GetBool("tcp"));
    }

    [Fact]
    public void AJsonPositionalReportsWhereTheJsonIsBad()
    {
        var parsed = CommandLine.Parse(["a", "b", "{not json}"]);
        var error = Assert.Throws<CommandLineException>(() => parsed.PositionalJson(0, "payload"));

        Assert.Contains("payload is not valid JSON", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingPositionalNamesWhatWasExpected()
    {
        var parsed = CommandLine.Parse(["device_agent", "fetch_channel_aggregate"]);
        var error = Assert.Throws<CommandLineException>(() => parsed.Positional(0, "channel name"));

        Assert.Contains("missing argument: channel name", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARequiredOptionSaysWhichOneIsMissing()
    {
        var parsed = CommandLine.Parse(["a", "b"]);
        var error = Assert.Throws<CommandLineException>(() => parsed.RequireString("modbus_uri"));

        Assert.Contains("--modbus-uri is required", error.Message, StringComparison.Ordinal);
    }
}
