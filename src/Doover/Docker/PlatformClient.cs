using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Doover.Utils;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Pb = Doover.Protocol.Platform;

namespace Doover.Docker;

/// <summary>
/// A client for the platform-interface sidecar
/// (<c>platform_iface.platformIface</c>, default <c>127.0.0.1:50053</c>) — the
/// equivalent of pydoover's <c>PlatformInterface</c>
/// (<c>docker/platform/platform.py</c>).
/// <para>
/// Some implementations are platform-specific, and it is your responsibility to
/// ensure that all hardware your application is compatible with implements the
/// methods you are trying to fetch. Most methods return <c>null</c> — or throw —
/// if they are not supported or you pass a bad input, e.g. requesting digital
/// input #10 on a Doovit that only supports 4.
/// </para>
/// <para>
/// Unary calls share one persistent channel with per-call deadlines and a
/// rebuild-and-retry-once path for <c>Unavailable</c>; see
/// <see cref="SharedGrpcChannel"/>.
/// </para>
/// </summary>
public sealed class PlatformClient : IDisposable
{
    /// <summary>The default platform-interface endpoint.</summary>
    public const string DefaultUri = "http://127.0.0.1:50053";

    /// <summary>Health-check service name (pydoover <c>PlatformInterface.service_name</c>).</summary>
    public const string ServiceName = "doover.PlatformInterface";

    private readonly SharedGrpcChannel _shared;
    private readonly ILogger _logger;
    private readonly object _gate = new();

    /// <summary>
    /// Running DI pulse listeners (pydoover <c>pulse_counter_listeners</c>),
    /// stopped by <see cref="Close"/>.
    /// </summary>
    private readonly List<SubscriptionHandle> _listeners = [];

    public PlatformClient(string? uri = null, ILogger? logger = null)
    {
        _logger = logger ?? DooverLog.For<PlatformClient>();
        _shared = new SharedGrpcChannel(uri ?? DefaultUri, ServiceName, logger: _logger);
    }

    private Pb.platformIface.platformIfaceClient Client(Grpc.Net.Client.GrpcChannel channel) =>
        new(channel);

    /// <summary>One-shot <c>grpc.health.v1</c> probe (pydoover <c>health_check</c>).</summary>
    public Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default) =>
        _shared.HealthCheckAsync(cancellationToken);

    /// <summary>
    /// Poll until the sidecar reports healthy (pydoover
    /// <c>wait_until_healthy</c>); never gives up on its own — pass a
    /// cancellation token if you need a deadline.
    /// </summary>
    public Task WaitUntilHealthyAsync(
        TimeSpan? interval = null,
        CancellationToken cancellationToken = default) =>
        _shared.WaitUntilHealthyAsync(interval, cancellationToken);

    /// <summary>Stop all running DI pulse listeners (pydoover <c>close</c>).</summary>
    public void Close()
    {
        List<SubscriptionHandle> running;
        lock (_gate)
        {
            running = [.. _listeners];
            _listeners.Clear();
        }

        foreach (var listener in running)
        {
            listener.StopFromOwner();
        }
    }

    public void Dispose()
    {
        Close();
        _shared.Dispose();
    }

    /// <summary>
    /// Map a platform <c>ResponseHeader</c> to a typed exception (pydoover
    /// <c>process_response</c>).
    /// </summary>
    private static void Check(Pb.ResponseHeader? header)
    {
        if (header is not null)
        {
            SharedGrpcChannel.CheckResponseHeader(
                header.Success,
                header.HasResponseCode ? header.ResponseCode : null,
                header.HasMessage ? header.Message : null);
        }
    }

    /// <summary>Liveness echo (pydoover <c>test_comms</c>).</summary>
    public async Task<string> TestCommsAsync(string message, CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).TestCommsAsync(
                new Pb.TestCommsRequest { Message = message }, options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.Response;
    }

    // -----------------------------------------------------------------------
    // Digital / analog IO
    // -----------------------------------------------------------------------

    /// <summary>Read one digital-input pin: true = high.</summary>
    public async Task<bool> FetchDiAsync(int pin, CancellationToken cancellationToken = default) =>
        (await FetchDisAsync([pin], cancellationToken)).FirstOrDefault();

    /// <summary>Read several digital-input pins in one transaction.</summary>
    public async Task<IReadOnlyList<bool>> FetchDisAsync(
        IReadOnlyList<int> pins,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) =>
            {
                var request = new Pb.getDIRequest();
                request.Di.AddRange(pins);
                return Client(channel).getDIAsync(request, options);
            },
            cancellationToken);
        Check(response.ResponseHeader);
        return response.Di.ToList();
    }

    /// <summary>Read one analog-input pin (mA).</summary>
    public async Task<float> FetchAiAsync(int pin, CancellationToken cancellationToken = default) =>
        (await FetchAisAsync([pin], cancellationToken)).FirstOrDefault();

    /// <summary>Read several analog-input pins in one transaction.</summary>
    public async Task<IReadOnlyList<float>> FetchAisAsync(
        IReadOnlyList<int> pins,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) =>
            {
                var request = new Pb.getAIRequest();
                request.Ai.AddRange(pins);
                return Client(channel).getAIAsync(request, options);
            },
            cancellationToken);
        Check(response.ResponseHeader);
        return response.Ai.ToList();
    }

    /// <summary>Read one digital-output pin.</summary>
    public async Task<bool> FetchDoAsync(int pin, CancellationToken cancellationToken = default) =>
        (await FetchDosAsync([pin], cancellationToken)).FirstOrDefault();

    /// <summary>Read several digital-output pins in one transaction.</summary>
    public async Task<IReadOnlyList<bool>> FetchDosAsync(
        IReadOnlyList<int> pins,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) =>
            {
                var request = new Pb.getDORequest();
                request.Do.AddRange(pins);
                return Client(channel).getDOAsync(request, options);
            },
            cancellationToken);
        Check(response.ResponseHeader);
        return response.Do.ToList();
    }

    /// <summary>
    /// The measured output current of one digital-output pin, in amps
    /// (<c>getDOCurrent</c>).
    /// </summary>
    public async Task<float> FetchDoCurrentAsync(int pin, CancellationToken cancellationToken = default) =>
        (await FetchDoCurrentAsync([pin], cancellationToken)).FirstOrDefault();

    /// <summary>
    /// The measured output current of one or more digital-output pins, in amps
    /// (<c>getDOCurrent</c>).
    /// <para>
    /// Newer than the rest of this surface — a platform interface that predates
    /// it answers <c>Unimplemented</c>, which surfaces as a
    /// <see cref="StatusException"/> rather than being swallowed, so an app can
    /// tell "no current sensing" from "zero current".
    /// </para>
    /// </summary>
    public async Task<IReadOnlyList<float>> FetchDoCurrentAsync(
        IReadOnlyList<int> pins,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) =>
            {
                var request = new Pb.getDOCurrentRequest();
                request.Do.AddRange(pins);
                return Client(channel).getDOCurrentAsync(request, options);
            },
            cancellationToken);
        Check(response.ResponseHeader);
        return response.Current.ToList();
    }

    /// <summary>Set one digital-output pin; returns the value that was set.</summary>
    public async Task<bool> SetDoAsync(int pin, bool value, CancellationToken cancellationToken = default) =>
        (await SetDosAsync([pin], [value], cancellationToken)).FirstOrDefault();

    /// <summary>
    /// Set several digital-output pins in one transaction. A single value
    /// broadcasts to every pin, otherwise the lists must be the same length
    /// (pydoover <c>set_do</c> / <c>_cast_pin_values</c>).
    /// </summary>
    public async Task<IReadOnlyList<bool>> SetDosAsync(
        IReadOnlyList<int> pins,
        IReadOnlyList<bool> values,
        CancellationToken cancellationToken = default)
    {
        var broadcast = BroadcastValues(pins, values, "digital output");
        var response = await _shared.CallAsync(
            (channel, options) =>
            {
                var request = new Pb.setDORequest();
                request.Do.AddRange(pins);
                request.Value.AddRange(broadcast);
                return Client(channel).setDOAsync(request, options);
            },
            cancellationToken);
        Check(response.ResponseHeader);
        return response.Do.ToList();
    }

    /// <summary>Schedule one digital-output pin to change in <paramref name="inSeconds"/>.</summary>
    public Task ScheduleDoAsync(
        int pin,
        bool value,
        uint inSeconds,
        CancellationToken cancellationToken = default) =>
        ScheduleDosAsync([pin], [value], inSeconds, cancellationToken);

    /// <summary>
    /// Schedule several digital-output pins to change in
    /// <paramref name="inSeconds"/>; single values broadcast as in
    /// <see cref="SetDosAsync"/>.
    /// </summary>
    public async Task<IReadOnlyList<bool>> ScheduleDosAsync(
        IReadOnlyList<int> pins,
        IReadOnlyList<bool> values,
        uint inSeconds,
        CancellationToken cancellationToken = default)
    {
        var broadcast = BroadcastValues(pins, values, "digital output");
        var response = await _shared.CallAsync(
            (channel, options) =>
            {
                var request = new Pb.scheduleDORequest { TimeSecs = inSeconds };
                request.Do.AddRange(pins);
                request.Value.AddRange(broadcast);
                return Client(channel).scheduleDOAsync(request, options);
            },
            cancellationToken);
        Check(response.ResponseHeader);
        return response.Do.ToList();
    }

    /// <summary>Read one analog-output pin.</summary>
    public async Task<float> FetchAoAsync(int pin, CancellationToken cancellationToken = default) =>
        (await FetchAosAsync([pin], cancellationToken)).FirstOrDefault();

    /// <summary>Read several analog-output pins in one transaction.</summary>
    public async Task<IReadOnlyList<float>> FetchAosAsync(
        IReadOnlyList<int> pins,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) =>
            {
                var request = new Pb.getAORequest();
                request.Ao.AddRange(pins);
                return Client(channel).getAOAsync(request, options);
            },
            cancellationToken);
        Check(response.ResponseHeader);
        return response.Ao.ToList();
    }

    /// <summary>Set one analog-output pin; returns the value that was set.</summary>
    public async Task<float> SetAoAsync(int pin, float value, CancellationToken cancellationToken = default) =>
        (await SetAosAsync([pin], [value], cancellationToken)).FirstOrDefault();

    /// <summary>
    /// Set several analog-output pins in one transaction. A single value
    /// broadcasts to every pin, otherwise the lists must be the same length.
    /// </summary>
    public async Task<IReadOnlyList<float>> SetAosAsync(
        IReadOnlyList<int> pins,
        IReadOnlyList<float> values,
        CancellationToken cancellationToken = default)
    {
        var broadcast = BroadcastValues(pins, values, "analogue output");
        var response = await _shared.CallAsync(
            (channel, options) =>
            {
                var request = new Pb.setAORequest();
                request.Ao.AddRange(pins);
                request.Value.AddRange(broadcast);
                return Client(channel).setAOAsync(request, options);
            },
            cancellationToken);
        Check(response.ResponseHeader);
        return response.Ao.ToList();
    }

    /// <summary>Schedule one analog-output pin to change in <paramref name="inSeconds"/>.</summary>
    public Task ScheduleAoAsync(
        int pin,
        float value,
        uint inSeconds,
        CancellationToken cancellationToken = default) =>
        ScheduleAosAsync([pin], [value], inSeconds, cancellationToken);

    /// <summary>
    /// Schedule several analog-output pins to change in
    /// <paramref name="inSeconds"/>; single values broadcast as in
    /// <see cref="SetAosAsync"/>.
    /// </summary>
    public async Task<IReadOnlyList<float>> ScheduleAosAsync(
        IReadOnlyList<int> pins,
        IReadOnlyList<float> values,
        uint inSeconds,
        CancellationToken cancellationToken = default)
    {
        var broadcast = BroadcastValues(pins, values, "analogue output");
        var response = await _shared.CallAsync(
            (channel, options) =>
            {
                var request = new Pb.scheduleAORequest { TimeSecs = inSeconds };
                request.Ao.AddRange(pins);
                request.Value.AddRange(broadcast);
                return Client(channel).scheduleAOAsync(request, options);
            },
            cancellationToken);
        Check(response.ResponseHeader);
        return response.Ao.ToList();
    }

    // -----------------------------------------------------------------------
    // System status
    // -----------------------------------------------------------------------

    /// <summary>
    /// The system input voltage in volts, typically from a power supply or
    /// battery; <c>null</c> when unsupported.
    /// </summary>
    public async Task<float?> FetchSystemVoltageAsync(CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).getInputVoltageAsync(
                new Pb.getInputVoltageRequest(), options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.HasVoltage ? response.Voltage : null;
    }

    /// <summary>The system input power in watts; <c>null</c> when unsupported.</summary>
    public async Task<float?> FetchSystemPowerAsync(CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).getSystemPowerAsync(
                new Pb.getSystemPowerRequest(), options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.HasPowerWatts ? response.PowerWatts : null;
    }

    /// <summary>
    /// The system temperature in degrees Celsius — on a Doovit, the Raspberry Pi
    /// CM4's; <c>null</c> when unsupported.
    /// </summary>
    public async Task<float?> FetchSystemTemperatureAsync(CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).getTemperatureAsync(
                new Pb.getTemperatureRequest(), options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.HasTemperature ? response.Temperature : null;
    }

    /// <summary>
    /// The device location, or <c>null</c> when the device has no fix. Doovits
    /// with 4G cards generally implement this via ModemManager.
    /// <para>
    /// <c>getLocationResponse</c> carries the fix as flat optional fields, so a
    /// missing latitude or longitude is "no fix" — never a location at the proto
    /// default <c>(0, 0)</c>, which reads as a real position off West Africa.
    /// </para>
    /// </summary>
    public async Task<Location?> FetchLocationAsync(CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).getLocationAsync(
                new Pb.getLocationRequest(), options),
            cancellationToken);
        Check(response.ResponseHeader);

        if (!response.HasLatitude || !response.HasLongitude)
        {
            return null;
        }

        return new Location(
            response.Latitude,
            response.Longitude,
            response.HasAltitudeM ? response.AltitudeM : null,
            response.HasAccuracyM ? response.AccuracyM : null,
            response.HasSpeedMps ? response.SpeedMps : null,
            response.HasHeadingDeg ? response.HeadingDeg : null,
            response.HasSatCount ? response.SatCount : null,
            response.HasTimestamp ? response.Timestamp : null);
    }

    /// <summary>
    /// The IO table advertised by the platform, as JSON; <c>null</c> when
    /// unsupported.
    /// </summary>
    public async Task<JsonNode?> FetchIoTableAsync(CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).getIoTableAsync(
                new Pb.getIoTableRequest(), options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.HasIoTable ? JsonUtil.Parse(response.IoTable) : null;
    }

    /// <summary>
    /// The full IO layout — the master plus any configured slaves — for apps that
    /// adapt to whatever IO the device actually has.
    /// <para>
    /// Prefer this over <see cref="FetchIoTableAsync"/>: it also reports which
    /// device owns each channel, plus per-channel metadata and capability flags.
    /// </para>
    /// <para>
    /// Against a platform interface that predates <c>getIoDetails</c> this falls
    /// back to the IO table and synthesizes a single anonymous master device with
    /// no per-channel metadata. Returns <c>null</c> only when that fallback also
    /// came back empty.
    /// </para>
    /// </summary>
    public async Task<IoDetails?> FetchIoDetailsAsync(CancellationToken cancellationToken = default)
    {
        Pb.getIoDetailsResponse response;
        try
        {
            response = await _shared.CallAsync(
                (channel, options) => Client(channel).getIoDetailsAsync(
                    new Pb.getIoDetailsRequest(), options),
                cancellationToken);
        }
        catch (StatusException e) when (e.StatusCode == StatusCode.Unimplemented)
        {
            // An older sidecar doesn't have the method at all. Everything else —
            // including a failure header on a sidecar that does — propagates.
            var table = await FetchIoTableAsync(cancellationToken);
            return table is null ? null : IoDetails.FromIoTable(table);
        }

        Check(response.ResponseHeader);
        return IoDetails.FromProto(response.Devices);
    }

    /// <summary>
    /// Synchronize the real-time clock with the system (network) time. On Doovits
    /// <c>doovitd</c> does this automatically.
    /// </summary>
    public async Task SyncRtcAsync(CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).syncRtcTimeAsync(
                new Pb.syncRtcTimeRequest(), options),
            cancellationToken);
        Check(response.ResponseHeader);
    }

    // -----------------------------------------------------------------------
    // Shutdown / wake management
    // -----------------------------------------------------------------------

    /// <summary>
    /// Reboot the device. You should <strong>not</strong> call this directly —
    /// see <see href="https://docs.doover.com/guide/app-shutdown"/> for how to
    /// safely initiate a shutdown from an application.
    /// </summary>
    public async Task RebootAsync(CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).rebootAsync(new Pb.rebootRequest(), options),
            cancellationToken);
        Check(response.ResponseHeader);
    }

    /// <summary>
    /// Shut the device down. You should <strong>not</strong> call this directly —
    /// see <see href="https://docs.doover.com/guide/app-shutdown"/>.
    /// </summary>
    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).shutdownAsync(new Pb.shutdownRequest(), options),
            cancellationToken);
        Check(response.ResponseHeader);
    }

    /// <summary>Seconds for which the device ignores shutdown requests.</summary>
    public async Task<int?> FetchImmunitySecondsAsync(CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).getShutdownImmunityAsync(
                new Pb.getShutdownImmunityRequest(), options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.HasImmunitySecs ? response.ImmunitySecs : null;
    }

    /// <summary>Set the number of seconds the device ignores shutdown requests for.</summary>
    public async Task<int?> SetImmunitySecondsAsync(
        int immunitySeconds,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).setShutdownImmunityAsync(
                new Pb.setShutdownImmunityRequest { ImmunitySecs = immunitySeconds }, options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.HasImmunitySecs ? response.ImmunitySecs : null;
    }

    /// <summary>The input-voltage threshold at which the device wakes from shutdown.</summary>
    public async Task<float?> FetchWakeOnVoltageAsync(CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).getWakeOnVoltageAsync(
                new Pb.getWakeOnVoltageRequest(), options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.HasVoltage ? response.Voltage : null;
    }

    /// <summary>
    /// Set the input-voltage threshold at which the device wakes from shutdown;
    /// <c>null</c> disables it.
    /// </summary>
    public async Task<float?> SetWakeOnVoltageAsync(
        float? voltage,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) =>
            {
                var request = new Pb.setWakeOnVoltageRequest();
                if (voltage is { } value)
                {
                    request.Voltage = value;
                }

                return Client(channel).setWakeOnVoltageAsync(request, options);
            },
            cancellationToken);
        Check(response.ResponseHeader);
        return response.HasVoltage ? response.Voltage : null;
    }

    /// <summary>
    /// Why the device was most recently woken from shutdown: one of <c>rpc</c>,
    /// <c>button</c>, <c>voltage</c>, <c>di_&lt;pin&gt;_event</c>,
    /// <c>scheduled</c>, <c>max_off</c>, <c>external</c> or <c>reboot</c>;
    /// <c>null</c> if never woken.
    /// </summary>
    public async Task<string?> FetchWakeReasonAsync(CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).getWakeReasonAsync(
                new Pb.getWakeReasonRequest(), options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.HasWakeReason ? response.WakeReason : null;
    }

    /// <summary>
    /// Schedule the device to start up in <paramref name="timeSeconds"/>; returns
    /// the scheduled delay.
    /// </summary>
    public async Task<float?> ScheduleStartupAsync(
        uint timeSeconds,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).scheduleStartupAsync(
                new Pb.scheduleStartupRequest { TimeSecs = timeSeconds }, options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.HasTimeSecs ? response.TimeSecs : null;
    }

    /// <summary>
    /// Schedule the device to shut down in <paramref name="timeSeconds"/>;
    /// returns the scheduled delay.
    /// </summary>
    public async Task<float?> ScheduleShutdownAsync(
        uint timeSeconds,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).scheduleShutdownAsync(
                new Pb.scheduleShutdownRequest { TimeSecs = timeSeconds }, options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.HasTimeSecs ? response.TimeSecs : null;
    }

    // -----------------------------------------------------------------------
    // Sleep log
    // -----------------------------------------------------------------------

    /// <summary>
    /// System-status snapshots captured while the device was asleep, oldest
    /// first. <paramref name="since"/> is epoch milliseconds; 0 returns all
    /// stored snapshots (capped at 100, oldest dropped first). Returns the raw
    /// proto entries, like pydoover.
    /// </summary>
    public async Task<IReadOnlyList<Pb.SleepLogEntry>> FetchSleepLogAsync(
        long since = 0,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).getSleepLogAsync(
                new Pb.getSleepLogRequest { Since = since }, options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.Entries.ToList();
    }

    /// <summary>
    /// The interval between sleep-log snapshots in seconds; 0 means sleep logging
    /// is disabled.
    /// </summary>
    public async Task<int?> FetchSleepLogIntervalAsync(CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).getSleepLogIntervalAsync(
                new Pb.getSleepLogIntervalRequest(), options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.HasIntervalSecs ? response.IntervalSecs : null;
    }

    /// <summary>
    /// Set the interval between sleep-log snapshots; 0 disables sleep logging.
    /// Returns the interval that was set.
    /// </summary>
    public async Task<int?> SetSleepLogIntervalAsync(
        int intervalSeconds,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).setSleepLogIntervalAsync(
                new Pb.setSleepLogIntervalRequest { IntervalSecs = intervalSeconds }, options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.HasIntervalSecs ? response.IntervalSecs : null;
    }

    // -----------------------------------------------------------------------
    // Events + DI config
    // -----------------------------------------------------------------------

    /// <summary>
    /// All platform events from <paramref name="eventsFrom"/> (an event id or
    /// epoch milliseconds; 0 = all available).
    /// </summary>
    public async Task<IReadOnlyList<PlatformEvent>> FetchEventsAsync(
        long eventsFrom = 0,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).getEventsAsync(
                new Pb.getEventsRequest { EventsFrom = eventsFrom }, options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.Events.Select(PlatformEvent.FromProto).ToList();
    }

    /// <summary>
    /// Digital-input events for a pin: whether the event log is synced, and the
    /// events. <paramref name="includeSystemEvents"/> adds events like the CM4 or
    /// IO board power-cycling; <paramref name="eventsFrom"/> is a starting event
    /// id or epoch-milliseconds timestamp (0 = all).
    /// </summary>
    public async Task<(bool Synced, IReadOnlyList<PlatformEvent> Events)> FetchDiEventsAsync(
        int pin,
        Edge edge = Edge.Rising,
        bool includeSystemEvents = false,
        long eventsFrom = 0,
        CancellationToken cancellationToken = default)
    {
        var (rising, falling) = edge.Flags();
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).getDIEventsAsync(
                new Pb.getDIEventsRequest
                {
                    Pin = pin,
                    Rising = rising,
                    Falling = falling,
                    IncludeSystemEvents = includeSystemEvents,
                    EventsFrom = eventsFrom,
                },
                options),
            cancellationToken);
        Check(response.ResponseHeader);
        return (
            response.HasEventsSynced && response.EventsSynced,
            response.Events.Select(PlatformEvent.FromProto).ToList());
    }

    /// <summary>
    /// The stored configuration for a digital-input pin, as the raw proto
    /// message, like pydoover.
    /// </summary>
    public async Task<Pb.DIConfig?> FetchDiConfigAsync(
        int pin,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).getDIConfigAsync(
                new Pb.getDIConfigRequest { Pin = pin }, options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.Config;
    }

    /// <summary>
    /// Patch the configuration for a digital-input pin; unset fields keep their
    /// stored values. Returns the resulting configuration.
    /// </summary>
    public async Task<Pb.DIConfig?> SetDiConfigAsync(
        int pin,
        DiConfigUpdate update,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) =>
            {
                var request = new Pb.setDIConfigRequest { Pin = pin };
                if (update.PnpMode is { } pnp)
                {
                    request.PnpMode = pnp;
                }

                if (update.IrqEdge is { } irqEdge)
                {
                    request.IrqEdge = irqEdge.Wire();
                }

                if (update.DebounceMs is { } debounce)
                {
                    request.DebounceMs = debounce;
                }

                if (update.WakeOnEvent is { } wake)
                {
                    request.WakeOnEvent = wake;
                }

                return Client(channel).setDIConfigAsync(request, options);
            },
            cancellationToken);
        Check(response.ResponseHeader);
        return response.Config;
    }

    // -----------------------------------------------------------------------
    // DI pulse streaming
    // -----------------------------------------------------------------------

    /// <summary>
    /// Subscribe to live pulses on a digital-input pin — the raw
    /// <c>startPulseCounter</c> server stream on a channel of its own, like
    /// pydoover's per-stream channel. The stream ends when the sidecar closes it
    /// or the connection drops; callers should reconnect, or use
    /// <see cref="StartDiPulseListener"/>, which does.
    /// </summary>
    public async IAsyncEnumerable<DiPulse> SubscribeDiPulsesAsync(
        int di,
        Edge edge = Edge.Rising,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Stream keepalive settings, without which a half-open connection
        // surfaces nothing to the reader and the reconnect loop in
        // StartDiPulseListener can never fire.
        using var channel = _shared.CreateStreamChannel();
        using var call = Client(channel).startPulseCounter(
            new Pb.pulseCounterRequest { Di = di, Edge = edge.Wire() },
            cancellationToken: cancellationToken);

        await foreach (var response in call.ResponseStream.ReadAllAsync(cancellationToken))
        {
            Check(response.ResponseHeader);
            yield return new DiPulse(
                response.HasDi ? response.Di : null,
                response.HasValue ? response.Value : null,
                response.HasDtSecs ? response.DtSecs : null);
        }
    }

    /// <summary>
    /// Start a background task that listens for pulses on a digital-input pin
    /// forever, reconnecting on stream failure, counting pulses from
    /// <paramref name="startCount"/>, and invoking
    /// <paramref name="callback"/> for each pulse with a positive delta.
    /// <para>
    /// Dispose the returned handle to stop just this listener;
    /// <see cref="Close"/> stops all of them.
    /// </para>
    /// </summary>
    public SubscriptionHandle StartDiPulseListener(
        int di,
        Edge edge,
        ulong startCount,
        Action<PulseCounterUpdate> callback)
    {
        SubscriptionHandle handle = null!;
        handle = new SubscriptionHandle(stopped =>
        {
            lock (_gate)
            {
                _listeners.Remove(stopped);
            }
        });

        // Read the token before starting the task: it is unavailable once the
        // handle is stopped, and a caller may stop it immediately.
        var token = handle.Token;
        lock (_gate)
        {
            _listeners.Add(handle);
        }

        _ = Task.Run(async () =>
        {
            var counter = startCount;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await foreach (var pulse in SubscribeDiPulsesAsync(di, edge, token))
                    {
                        var delta = pulse.DeltaSeconds ?? 0f;
                        // pydoover only counts pulses with dt > 0.
                        if (delta <= 0)
                        {
                            continue;
                        }

                        counter++;
                        callback(new PulseCounterUpdate
                        {
                            Pin = di,
                            Value = pulse.Value ?? false,
                            DeltaSeconds = delta,
                            Count = counter,
                            Edge = edge,
                        });
                    }

                    _logger.LogInformation("pulseCounter for di={Di} ended.", di);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception e)
                {
                    _logger.LogError("error receiving pulses for di={Di}: {Error}", di, e.Message);
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }, CancellationToken.None);

        return handle;
    }

    /// <summary>
    /// Create a <see cref="PulseCounter"/> counting live pulses on a
    /// digital-input pin (pydoover <c>get_new_pulse_counter</c>). With
    /// <paramref name="autoStart"/> the listener starts immediately; otherwise
    /// call <see cref="PulseCounter.StartListeningForPulses"/>.
    /// </summary>
    public PulseCounter CreatePulseCounter(
        int di,
        Edge edge = Edge.Rising,
        Action<PulseCounterUpdate>? callback = null,
        double rateWindowSeconds = 60.0,
        bool autoStart = true)
    {
        var counter = new PulseCounter(this, di, edge, callback, rateWindowSeconds, _logger);
        if (autoStart)
        {
            counter.StartListeningForPulses();
        }

        return counter;
    }

    /// <summary>
    /// Create a <see cref="PulseCounter"/> counting <em>offline</em> DI events
    /// (pydoover <c>get_new_event_counter</c>). With
    /// <paramref name="autoCollect"/> the stored events are fetched and processed
    /// immediately.
    /// </summary>
    public async Task<PulseCounter> CreateEventCounterAsync(
        int di,
        Edge edge = Edge.Rising,
        Action<PulseCounterUpdate>? callback = null,
        double rateWindowSeconds = 60.0,
        bool autoCollect = true,
        CancellationToken cancellationToken = default)
    {
        var counter = new PulseCounter(this, di, edge, callback, rateWindowSeconds, _logger);
        if (autoCollect)
        {
            await counter.UpdateEventsAsync(cancellationToken);
        }

        return counter;
    }

    /// <summary>
    /// Broadcast a single value across all pins, or require matching lengths
    /// (pydoover <c>_cast_pin_values</c> / <c>_cast_ao_pin_values</c>).
    /// </summary>
    internal static IReadOnlyList<T> BroadcastValues<T>(
        IReadOnlyList<int> pins,
        IReadOnlyList<T> values,
        string kind)
    {
        if (values.Count == pins.Count)
        {
            return values;
        }

        if (values.Count == 1)
        {
            return Enumerable.Repeat(values[0], pins.Count).ToList();
        }

        throw new DooverException($"{kind} and value lists are not the same length");
    }
}
