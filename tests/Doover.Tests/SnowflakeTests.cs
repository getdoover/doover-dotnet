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
}
