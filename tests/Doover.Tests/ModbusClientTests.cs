using Doover.Docker;
using Pb = Doover.Protocol.Modbus;

namespace Doover.Tests;

/// <summary>
/// The modbus client over real gRPC against an in-process sidecar.
/// <para>
/// What matters here is the request the sidecar receives — buses open on demand,
/// so the connection settings ride on every read and write, and getting the oneof
/// or the retry field wrong means the sidecar silently uses a different bus. Plus
/// the one place this client deliberately diverges from pydoover: a failed read
/// throws rather than returning <c>None</c>.
/// </para>
/// </summary>
public class ModbusClientTests
{
    private static async Task<(FakeGrpcHost Host, FakeModbusState State, ModbusClient Client)> StartAsync()
    {
        var state = new FakeModbusState();
        var host = await FakeGrpcHost.StartAsync<FakeModbusService, FakeModbusState>(state);
        return (host, state, new ModbusClient(host.Uri));
    }

    [Fact]
    public async Task TheDefaultRangeMatchesPydoovers()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        await client.ReadRegistersAsync(new RegisterRange());

        // Device 1, register type 4 (typically holding registers), address 0, one
        // register — and no bus settings, so the sidecar uses its default bus.
        var read = Assert.Single(state.Snapshot(state.Reads));
        Assert.Equal(1, read.ModbusId);
        Assert.Equal(4, read.RegisterType);
        Assert.Equal(0, read.Address);
        Assert.Equal(1, read.Count);
        Assert.Equal(Pb.readRegisterRequest.BusSettingsOneofCase.None, read.BusSettingsCase);
        Assert.False(read.HasRetries);
    }

    [Fact]
    public async Task SerialBusSettingsRideOnTheRequest()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        await client.ReadRegistersAsync(new RegisterRange
        {
            ModbusId = 7,
            StartAddress = 100,
            NumRegisters = 2,
            Retries = 0,
            Bus = BusSettings.FromSerial(new SerialBusSettings { Port = "/dev/ttyS3", Baud = 19200 }),
        });

        var read = Assert.Single(state.Snapshot(state.Reads));
        Assert.Equal(Pb.readRegisterRequest.BusSettingsOneofCase.SerialSettings, read.BusSettingsCase);
        Assert.Equal("/dev/ttyS3", read.SerialSettings.Port);
        Assert.Equal(19200, read.SerialSettings.Baud);
        // The defaults pydoover applies when you don't say otherwise.
        Assert.Equal("rtu", read.SerialSettings.ModbusMethod);
        Assert.Equal(8, read.SerialSettings.DataBits);
        Assert.Equal("N", read.SerialSettings.Parity);
        Assert.Equal(1, read.SerialSettings.StopBits);
        Assert.Equal(0.3f, read.SerialSettings.Timeout);

        // Retries of 0 is a real instruction ("fail fast"), so it must reach the
        // wire rather than being treated as unset.
        Assert.True(read.HasRetries);
        Assert.Equal(0, read.Retries);
    }

    [Fact]
    public async Task TcpBusSettingsUseTheOtherOneofArm()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        await client.ReadRegistersAsync(new RegisterRange
        {
            Bus = BusSettings.FromTcp(new TcpBusSettings { Ip = "10.0.0.5", Port = 502 }),
        });

        var read = Assert.Single(state.Snapshot(state.Reads));
        Assert.Equal(Pb.readRegisterRequest.BusSettingsOneofCase.EthernetSettings, read.BusSettingsCase);
        Assert.Equal("10.0.0.5", read.EthernetSettings.Ip);
        Assert.Equal(502, read.EthernetSettings.Port);
        Assert.Equal(2.0f, read.EthernetSettings.Timeout);
    }

    [Fact]
    public async Task ASingleRegisterReadReturnsTheScalar()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        state.Values = [42, 99];
        Assert.Equal(42, await client.ReadRegisterAsync(new RegisterRange { StartAddress = 10 }));

        // It forces a count of one regardless of what the range said.
        Assert.Equal(1, Assert.Single(state.Snapshot(state.Reads)).Count);
    }

    [Fact]
    public async Task AFailedReadThrowsRatherThanReturningNothing()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        // The deliberate divergence: pydoover hands a failed read back to the
        // caller as None, which is indistinguishable from a legitimately empty
        // result until it isn't.
        state.FailNext = new FakeGrpcHost.FailWith(504, "slave did not answer");
        var error = await Assert.ThrowsAsync<HttpException>(
            () => client.ReadRegistersAsync(new RegisterRange()));

        Assert.Equal(504, error.Code);
        Assert.Contains("slave did not answer", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedWriteThrowsToo()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        state.FailNext = new FakeGrpcHost.FailWith(500, "bus busy");
        await Assert.ThrowsAsync<HttpException>(
            () => client.WriteRegistersAsync(new RegisterRange(), [1, 2]));
    }

    [Fact]
    public async Task AWriteSendsTheValuesAndIgnoresTheRegisterCount()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        // NumRegisters is ignored on a write: the value count decides how many
        // registers are written.
        await client.WriteRegistersAsync(
            new RegisterRange { ModbusId = 3, StartAddress = 40, NumRegisters = 99 },
            [10, 20, 30]);

        var write = Assert.Single(state.Snapshot(state.Writes));
        Assert.Equal(3, write.ModbusId);
        Assert.Equal(40, write.Address);
        Assert.Equal([10, 20, 30], write.Values);
    }

    [Fact]
    public async Task BusStatusReportsFalseForAFailedHeaderRatherThanThrowing()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        Assert.True(await client.FetchBusStatusAsync("bus-0"));

        state.BusOpen = false;
        Assert.False(await client.FetchBusStatusAsync("bus-0"));

        // pydoover's fetch_bus_status is `header.success and status.open`, so a
        // failed header is a closed bus, not an error.
        state.FailNext = new FakeGrpcHost.FailWith(500, "no such bus");
        Assert.False(await client.FetchBusStatusAsync("bus-9"));
    }

    [Fact]
    public async Task ListingBusesSurfacesTheRawStatuses()
    {
        var (host, _, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        var buses = await client.ListBusesAsync();
        Assert.Equal("bus-0", Assert.Single(buses).BusId);
    }

    [Fact]
    public async Task ASubscriptionYieldsValuesAndNullForAFailedPoll()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        state.Values = [11, 22];
        var polls = new List<IReadOnlyList<int>?>();
        await foreach (var values in client.SubscribeReadRegistersAsync(
                           new RegisterRange { NumRegisters = 2 }, 5, timeout.Token))
        {
            polls.Add(values);
        }

        Assert.Equal(2, polls.Count);
        Assert.Equal([11, 22], polls[0]);

        // The poll interval reaches the sidecar — it does the polling, not us.
        Assert.Equal(5, Assert.Single(state.Snapshot(state.Subscriptions)).PollSecs);
    }

    [Fact]
    public async Task AFailedPollIsDeliveredAsNullNotAsAnException()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // A failed poll is normal on a flaky bus; the subscription has to keep
        // running, so it reports the failure in-band.
        state.SubscriptionPollsFail = true;
        state.SubscriptionPolls = 1;

        var polls = new List<IReadOnlyList<int>?>();
        await foreach (var values in client.SubscribeReadRegistersAsync(new RegisterRange(), 1, timeout.Token))
        {
            polls.Add(values);
        }

        Assert.Null(Assert.Single(polls));
    }

    [Fact]
    public async Task TheBackgroundSubscriptionReRegistersWhenTheStreamEnds()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // The fake ends each stream after one poll, so a client that didn't
        // re-register would deliver exactly one callback and then go quiet.
        state.SubscriptionPolls = 1;

        var callbacks = 0;
        using var subscription = client.AddReadRegisterSubscription(
            new RegisterRange(), 1, _ => Interlocked.Increment(ref callbacks));

        while (Volatile.Read(ref callbacks) < 2)
        {
            timeout.Token.ThrowIfCancellationRequested();
            await Task.Delay(50, timeout.Token);
        }

        Assert.True(state.Snapshot(state.Subscriptions).Count >= 2);
    }

    [Fact]
    public async Task StoppingASubscriptionThenTheClientIsSafeInEitherOrder()
    {
        var (host, _, client) = await StartAsync();
        await using var _host = host;

        var subscription = client.AddReadRegisterSubscription(new RegisterRange(), 1, _ => { });
        subscription.Dispose();
        Assert.True(subscription.IsStopped);

        subscription.Dispose();
        client.Dispose();
    }

    [Theory]
    // word1 is the low word, word2 the high word: word1 + word2 * 65536.
    [InlineData((ushort)0x1234, (ushort)0x5678, false, 0x5678_1234u)]
    [InlineData((ushort)0x1234, (ushort)0x5678, true, 0x1234_5678u)]
    [InlineData((ushort)0, (ushort)0, false, 0u)]
    [InlineData((ushort)1, (ushort)1, false, 65537u)]
    [InlineData((ushort)0xFFFF, (ushort)0xFFFF, false, uint.MaxValue)]
    public void TwoWordsCombineLowThenHigh(ushort word1, ushort word2, bool swap, uint expected) =>
        Assert.Equal(expected, ModbusClient.TwoWordsTo32Bit(word1, word2, swap));
}
