using Doover.Docker;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The platform-interface client over real gRPC against an in-process sidecar.
/// <para>
/// The interesting behaviour is not the round trip — it's the value-broadcast
/// rules, optional-field presence (a platform that doesn't support a reading must
/// read as <c>null</c>, not <c>0</c>), the "no fix" location case, and the
/// fallback for a sidecar predating <c>getIoDetails</c>.
/// </para>
/// </summary>
public class PlatformClientTests
{
    private static async Task<(FakeGrpcHost Host, FakePlatformState State, PlatformClient Client)> StartAsync()
    {
        var state = new FakePlatformState();
        var host = await FakeGrpcHost.StartAsync<FakePlatformService, FakePlatformState>(state);
        return (host, state, new PlatformClient(host.Uri));
    }

    [Fact]
    public async Task SinglePinReadsUnwrapTheListForm()
    {
        var (host, _, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        // The fake reads odd pins high.
        Assert.True(await client.FetchDiAsync(1));
        Assert.False(await client.FetchDiAsync(2));

        Assert.Equal(7.0f, await client.FetchAiAsync(3));
        Assert.Equal(4.5f, await client.FetchAoAsync(3));
        Assert.Equal(0.75f, await client.FetchDoCurrentAsync(3));
    }

    [Fact]
    public async Task MultiPinReadsComeBackInRequestOrder()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        Assert.Equal([true, false, true], await client.FetchDisAsync([1, 2, 3]));

        // And the request carried the pins as asked, not reordered.
        Assert.Equal([1, 2, 3], Assert.Single(state.Snapshot(state.DiReads)).Di);
    }

    [Fact]
    public async Task ASingleValueBroadcastsToEveryPin()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        await client.SetDosAsync([1, 4, 2], [true]);

        // pydoover's _cast_pin_values: one value fans out, so the wire carries a
        // value per pin rather than the sidecar having to guess.
        var write = Assert.Single(state.Snapshot(state.DoWrites));
        Assert.Equal([1, 4, 2], write.Do);
        Assert.Equal([true, true, true], write.Value);
    }

    [Fact]
    public async Task MismatchedPinAndValueCountsAreRejectedBeforeTheWire()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        await Assert.ThrowsAsync<DooverException>(
            () => client.SetDosAsync([1, 2, 3], [true, false]));
        await Assert.ThrowsAsync<DooverException>(
            () => client.SetAosAsync([1, 2, 3], [1.0f, 2.0f]));

        Assert.Empty(state.Snapshot(state.DoWrites));
        Assert.Empty(state.Snapshot(state.AoWrites));
    }

    [Fact]
    public async Task ScheduledWritesCarryTheDelay()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        await client.ScheduleDoAsync(2, true, 600);

        var schedule = Assert.Single(state.Snapshot(state.DoSchedules));
        Assert.Equal([2], schedule.Do);
        Assert.Equal([true], schedule.Value);
        Assert.Equal(600f, schedule.TimeSecs);
    }

    [Fact]
    public async Task AnUnsupportedReadingIsNullRatherThanZero()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        // The platform doesn't report these at all.
        Assert.Null(await client.FetchSystemVoltageAsync());
        Assert.Null(await client.FetchSystemTemperatureAsync());

        state.Voltage = 24.3f;
        state.Temperature = 41.5f;
        Assert.Equal(24.3f, await client.FetchSystemVoltageAsync());
        Assert.Equal(41.5f, await client.FetchSystemTemperatureAsync());

        // Zero is a real reading, and must not be confused with "unsupported".
        state.Voltage = 0f;
        Assert.Equal(0f, await client.FetchSystemVoltageAsync());
    }

    [Fact]
    public async Task NoFixReadsAsNullNotAsPositionZeroZero()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        // The proto carries the fix as flat optional fields, so a missing
        // latitude/longitude would otherwise surface as a real position off West
        // Africa.
        Assert.Null(await client.FetchLocationAsync());

        state.Location = (-27.47f, 153.03f);
        var location = await client.FetchLocationAsync();

        Assert.NotNull(location);
        Assert.Equal(-27.47f, location.Latitude);
        Assert.Equal(153.03f, location.Longitude);
        Assert.Equal(9, location.SatelliteCount);
        // The fields the modem didn't report stay null.
        Assert.Null(location.AltitudeMetres);
        Assert.Null(location.Timestamp);
    }

    [Fact]
    public async Task AFailureHeaderMapsToATypedException()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        state.FailNext = new FakeGrpcHost.FailWith(404, "no such pin");
        var notFound = await Assert.ThrowsAsync<NotFoundException>(() => client.FetchDiAsync(99));
        Assert.Contains("no such pin", notFound.Message, StringComparison.Ordinal);

        state.FailNext = new FakeGrpcHost.FailWith(503, "io board offline");
        var http = await Assert.ThrowsAsync<HttpException>(() => client.FetchDiAsync(1));
        Assert.Equal(503, http.Code);
    }

    [Fact]
    public async Task IoDetailsReportsPerChannelMetadataAndCapabilities()
    {
        var (host, _, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        var details = await client.FetchIoDetailsAsync();

        Assert.NotNull(details);
        var master = Assert.IsType<IoDevice>(details.Master);
        Assert.Equal("doovit", master.TypeName);

        var analog = Assert.Single(details.Channels("AI"));
        Assert.Equal("current", analog.Kind);
        Assert.Equal("mA", analog.Units);
        Assert.False(analog.SupportsPulseCounter);

        var digital = Assert.Single(details.Channels("DI"));
        Assert.True(digital.SupportsEvents);
        Assert.True(digital.SupportsPulseCounter);
        Assert.True(digital.SupportsDiConfig);
        // An unset optional string field is absent, not empty.
        Assert.Null(digital.Kind);
    }

    [Fact]
    public async Task AnOlderSidecarFallsBackToTheIoTable()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        state.IoDetailsUnimplemented = true;
        state.IoTableJson = """{"AI": [0, 1], "DI": [2]}""";

        var details = await client.FetchIoDetailsAsync();

        // Everything lands on one synthesized anonymous master, with no
        // per-channel metadata to invent.
        Assert.NotNull(details);
        var master = Assert.IsType<IoDevice>(details.Master);
        Assert.Equal("master", master.Name);
        Assert.Equal(string.Empty, master.TypeName);
        Assert.Equal([0, 1], details.Channels("AI").Select(c => c.Channel).ToArray());
        Assert.Equal([2], details.Channels("DI").Select(c => c.Channel).ToArray());
        Assert.Null(details.Channels("AI")[0].Units);
    }

    [Fact]
    public async Task AnOlderSidecarWithNoIoTableEitherReportsNothing()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        state.IoDetailsUnimplemented = true;
        state.IoTableJson = null;

        Assert.Null(await client.FetchIoDetailsAsync());
    }

    [Fact]
    public async Task ADiConfigPatchSendsOnlyTheFieldsItSets()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        await client.SetDiConfigAsync(3, new DiConfigUpdate
        {
            DebounceMs = 25,
            IrqEdge = Edge.Both,
        });

        // The unset fields must stay absent, or the patch silently overwrites the
        // sidecar's stored values with defaults.
        var write = Assert.Single(state.Snapshot(state.DiConfigWrites));
        Assert.Equal(3, write.Pin);
        Assert.True(write.HasDebounceMs);
        Assert.Equal(25, write.DebounceMs);
        Assert.True(write.HasIrqEdge);
        Assert.Equal("both", write.IrqEdge);
        Assert.False(write.HasPnpMode);
        Assert.False(write.HasWakeOnEvent);
    }

    [Fact]
    public async Task DiEventsReportTheSyncFlagAlongsideTheEvents()
    {
        var (host, _, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        var (synced, events) = await client.FetchDiEventsAsync(
            4, Edge.Both, includeSystemEvents: true);

        Assert.True(synced);
        var platformEvent = Assert.Single(events);
        Assert.Equal("DI_R", platformEvent.Event);
        Assert.Equal(4, platformEvent.Pin);
        Assert.Null(platformEvent.Cm4Online);
    }

    [Fact]
    public async Task ClearingWakeOnVoltageOmitsTheFieldEntirely()
    {
        var (host, _, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        // Setting a threshold echoes it back...
        Assert.Equal(11.5f, await client.SetWakeOnVoltageAsync(11.5f));

        // ...and clearing it comes back as null, not 0 — the difference between
        // "wake below 0 V" (never) and "don't wake on voltage".
        Assert.Null(await client.SetWakeOnVoltageAsync(null));
    }

    [Fact]
    public async Task VoidCallsSucceedQuietlyAndSurfaceFailures()
    {
        var (host, state, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        await client.SyncRtcAsync();

        state.FailNext = new FakeGrpcHost.FailWith(500, "no rtc");
        await Assert.ThrowsAsync<HttpException>(() => client.SyncRtcAsync());
    }

    [Fact]
    public async Task TheHealthProbeAnswersFalseForAServiceThatIsNotServing()
    {
        var (host, _, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;

        // The fake serves the platform service but not grpc.health.v1, so the
        // probe must report unhealthy rather than throwing.
        Assert.False(await client.HealthCheckAsync());
    }

    [Fact]
    public async Task APulseStreamSkipsTheZeroDeltaAndCountsTheRest()
    {
        var (host, _, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var pulses = new List<DiPulse>();
        await foreach (var pulse in client.SubscribeDiPulsesAsync(1, Edge.Rising, timeout.Token))
        {
            pulses.Add(pulse);
        }

        // The raw stream hands over everything the sidecar sent, dt=0 included.
        Assert.Equal(3, pulses.Count);
        Assert.Equal([0f, 1.5f, 2.0f], pulses.Select(p => p.DeltaSeconds).ToArray());
        Assert.All(pulses, pulse => Assert.Equal(1, pulse.Di));
    }

    [Fact]
    public async Task ThePulseListenerCountsOnlyPositiveDeltas()
    {
        var (host, _, client) = await StartAsync();
        await using var _host = host;
        using var _client = client;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var updates = new List<PulseCounterUpdate>();
        using var listener = client.StartDiPulseListener(1, Edge.Rising, 0, update =>
        {
            lock (updates)
            {
                updates.Add(update);
            }
        });

        // pydoover only counts pulses with dt > 0, so the stream's leading dt=0
        // is dropped and the count starts at 1.
        while (true)
        {
            lock (updates)
            {
                if (updates.Count >= 2)
                {
                    break;
                }
            }

            timeout.Token.ThrowIfCancellationRequested();
            await Task.Delay(20, timeout.Token);
        }

        lock (updates)
        {
            Assert.Equal(1.5, updates[0].DeltaSeconds);
            Assert.Equal(1ul, updates[0].Count);
            Assert.Equal(2ul, updates[1].Count);
            Assert.Equal(Edge.Rising, updates[0].Edge);
            // A live pulse is "now", so it carries no event timestamp.
            Assert.Null(updates[0].Timestamp);
        }
    }

    [Fact]
    public async Task StoppingAListenerThenTheClientIsSafeInEitherOrder()
    {
        var (host, _, client) = await StartAsync();
        await using var _host = host;

        // Disposing the handle first must not leave the client holding something
        // stopped that its own Close then trips over. Returning the raw
        // CancellationTokenSource used to make exactly this throw.
        var listener = client.StartDiPulseListener(1, Edge.Rising, 0, _ => { });
        listener.Dispose();
        Assert.True(listener.IsStopped);

        // Idempotent, and the client still disposes cleanly.
        listener.Dispose();
        client.Dispose();
    }

    [Fact]
    public async Task ClosingTheClientStopsListenersItStillOwns()
    {
        var (host, _, client) = await StartAsync();
        await using var _host = host;

        var listener = client.StartDiPulseListener(1, Edge.Rising, 0, _ => { });
        Assert.False(listener.IsStopped);

        client.Close();
        Assert.True(listener.IsStopped);

        // And disposing the already-stopped handle afterwards is a no-op.
        listener.Dispose();
        client.Dispose();
    }
}
