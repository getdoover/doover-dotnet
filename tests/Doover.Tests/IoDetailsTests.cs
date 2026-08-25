using System.Text.Json.Nodes;
using Doover.Docker;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// <see cref="IoDetails.FromIoTable"/> — the fallback a platform interface
/// predating <c>getIoDetails</c> takes. The synthesized device is one anonymous
/// master with no per-channel metadata, and the type-filtered view sorts by flat
/// channel number even though the table's own order is arbitrary.
/// </summary>
public class IoDetailsTests
{
    [Fact]
    public void FromIoTableMatchesPydoover()
    {
        var cases = Fixture.LoadCompatArray("io_details.json");
        Assert.True(cases.Count >= 5, "fixture corpus unexpectedly small");

        foreach (var entry in cases)
        {
            var details = IoDetails.FromIoTable(JsonUtil.Get(entry, "io_table"));
            var expected = (JsonArray)JsonUtil.GetPath(entry, "details", "devices")!;

            Assert.Equal(expected.Count, details.Devices.Count);

            foreach (var (device, want) in details.Devices.Zip(expected))
            {
                Assert.Equal(JsonUtil.GetString(want, "name"), device.Name);
                // pydoover's dataclass field is `type`.
                Assert.Equal(JsonUtil.GetString(want, "type"), device.TypeName);
                Assert.Equal(JsonUtil.AsLong(JsonUtil.Get(want, "index")), device.Index);
                Assert.Equal(JsonUtil.AsBool(JsonUtil.Get(want, "is_master")), device.IsMaster);
                Assert.Equal(JsonUtil.AsBool(JsonUtil.Get(want, "online")), device.Online);

                var wantChannels = (JsonArray)JsonUtil.Get(want, "channels")!;
                Assert.Equal(wantChannels.Count, device.Channels.Count);

                foreach (var (channel, wantChannel) in device.Channels.Zip(wantChannels))
                {
                    // Channel order within a device follows the table's own key
                    // order, not a sort — only the type-filtered view sorts.
                    Assert.Equal(JsonUtil.AsLong(JsonUtil.Get(wantChannel, "channel")), channel.Channel);
                    Assert.Equal(
                        JsonUtil.AsLong(JsonUtil.Get(wantChannel, "device_channel")),
                        channel.DeviceChannel);
                    Assert.Equal(JsonUtil.GetString(wantChannel, "io_type"), channel.IoType);
                    Assert.Null(channel.Kind);
                    Assert.Null(channel.Units);
                    Assert.False(channel.SupportsEvents);
                    Assert.False(channel.SupportsPulseCounter);
                    Assert.False(channel.SupportsDiConfig);
                }
            }

            // The synthesized master is found in every case.
            Assert.Equal(JsonUtil.Get(entry, "master") is not null, details.Master is not null);

            // And the type-filtered view is sorted by flat channel number.
            foreach (var (ioType, want) in (JsonObject)JsonUtil.Get(entry, "channels_by_type")!)
            {
                Assert.Equal(
                    ((JsonArray)want!).Select(JsonUtil.AsLong).ToArray(),
                    details.Channels(ioType).Select(c => (long?)c.Channel).ToArray());
            }
        }
    }

    [Fact]
    public void ChannelsOfIsThePerDeviceFilterAndKeepsTheDevicesOrder()
    {
        var details = IoDetails.FromIoTable(new JsonObject
        {
            ["AI"] = new JsonArray(3, 1),
            ["DI"] = new JsonArray(0),
        });

        var master = Assert.IsType<IoDevice>(details.Master);

        Assert.Equal([3, 1], master.ChannelsOf("AI").Select(c => c.Channel).ToArray());
        Assert.Single(master.ChannelsOf("DI"));
        Assert.Empty(master.ChannelsOf("AO"));

        // Whereas the details-level view sorts.
        Assert.Equal([1, 3], details.Channels("AI").Select(c => c.Channel).ToArray());
    }
}
