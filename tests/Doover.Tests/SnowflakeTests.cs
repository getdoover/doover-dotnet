using Doover.Utils;

namespace Doover.Tests;

public class SnowflakeTests
{
    [Fact]
    public void BitLayoutMatchesPydoover()
    {
        var cases = Fixture.LoadCompatArray("snowflakes.json");
        Assert.NotEmpty(cases);

        foreach (var entry in cases)
        {
            var id = Snowflake.GenerateAt(
                JsonUtil.AsId(JsonUtil.Get(entry, "unix_millis"))!.Value,
                (SnowflakeType)JsonUtil.AsLong(JsonUtil.Get(entry, "type_id"))!.Value,
                (byte)JsonUtil.AsLong(JsonUtil.Get(entry, "region_id"))!.Value,
                (ushort)JsonUtil.AsLong(JsonUtil.Get(entry, "instance_id"))!.Value,
                useRand: false);

            Assert.Equal(JsonUtil.AsId(JsonUtil.Get(entry, "snowflake")), id);
        }
    }

    [Fact]
    public void RoundTripsTheEmbeddedTimestamp()
    {
        var at = Snowflake.DooverEpoch + 123_456_789;
        var id = Snowflake.GenerateAt(at, SnowflakeType.Message);

        Assert.Equal(at, Snowflake.UnixMillisFrom(id));
        Assert.Equal(0ul, id & 0xF);
    }

    [Fact]
    public void CurrentTimeIdsAreOrderedAndTyped()
    {
        var first = Snowflake.Generate(SnowflakeType.Channel);
        var second = Snowflake.Generate(SnowflakeType.Channel);

        Assert.True(second >= first);
        Assert.Equal((ulong)SnowflakeType.Channel, (first >> 4) & 0xF);
    }
    [Fact]
    public void ATimeBeforeTheEpochIsRejectedRatherThanWrapped()
    {
        // The epoch subtraction is unsigned: 2024 would wrap to an id above
        // every real one, so a `before` bound built from it would quietly match
        // everything. pydoover's signed subtraction fails at the proto layer
        // instead; this fails at the source.
        var error = Assert.Throws<ArgumentOutOfRangeException>(
            () => Snowflake.GenerateAt(Snowflake.DooverEpoch - 1));

        Assert.Contains("doover epoch", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheEpochItselfIsTheLowestValidStamp()
    {
        Assert.Equal(Snowflake.DooverEpoch, Snowflake.UnixMillisFrom(
            Snowflake.GenerateAt(Snowflake.DooverEpoch)));
    }
}
