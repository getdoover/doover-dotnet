using Microsoft.Extensions.Logging;

namespace Doover.Docker;

/// <summary>
/// Counts pulses on a digital-input pin (pydoover
/// <c>docker.platform.PulseCounter</c>).
/// <para>
/// Create one through <see cref="PlatformClient.CreatePulseCounter"/> (live
/// pulses via the <c>startPulseCounter</c> stream) or
/// <see cref="PlatformClient.CreateEventCounterAsync"/> (offline events via
/// <c>getDIEvents</c>). As in pydoover, one counter must not mix the two modes —
/// the second mode to be started is refused and logged.
/// </para>
/// </summary>
public sealed class PulseCounter
{
    /// <summary>
    /// Pulses arriving within this many seconds of the listener starting are
    /// ignored (pydoover <c>PulseCounter.pulse_grace_period</c>).
    /// </summary>
    private const double PulseGracePeriod = 0.2;

    private readonly PlatformClient _client;
    private readonly Action<PulseCounterUpdate>? _callback;
    private readonly ILogger _logger;
    private readonly object _gate = new();

    private readonly List<double> _pulseTimestamps = [];
    private ulong _count;
    private double _rateWindowSeconds;
    private bool _receivingPulses;
    private bool _receivingEvents;
    private double _startTime = UnixNow();

    internal PulseCounter(
        PlatformClient client,
        int pin,
        Edge edge,
        Action<PulseCounterUpdate>? callback,
        double rateWindowSeconds,
        ILogger logger)
    {
        _client = client;
        Pin = pin;
        Edge = edge;
        _callback = callback;
        _rateWindowSeconds = rateWindowSeconds;
        _logger = logger;
    }

    public int Pin { get; }

    public Edge Edge { get; }

    /// <summary>
    /// A hook called for system events seen while collecting offline events
    /// (pydoover <c>PulseCounter.handle_system_event</c>, an overridable method
    /// there).
    /// </summary>
    public Action<PlatformEvent>? SystemEventCallback { get; set; }

    /// <summary>The total pulses counted (pydoover <c>get_counter</c>).</summary>
    public ulong Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }

        set
        {
            lock (_gate)
            {
                _count = value;
            }
        }
    }

    /// <summary>The rate-window size in seconds (pydoover <c>get_rate_window</c>).</summary>
    public double RateWindowSeconds
    {
        get
        {
            lock (_gate)
            {
                return _rateWindowSeconds;
            }
        }

        set
        {
            lock (_gate)
            {
                _rateWindowSeconds = value;
            }
        }
    }

    internal bool IsReceivingPulses
    {
        get
        {
            lock (_gate)
            {
                return _receivingPulses;
            }
        }
    }

    /// <summary>
    /// Start listening for live pulses on the pin (pydoover
    /// <c>start_listener_pulses</c> plus <c>receive_pulse</c>). Not compatible
    /// with a counter already receiving offline events.
    /// </summary>
    public void StartListeningForPulses()
    {
        ulong startCount;
        lock (_gate)
        {
            if (_receivingEvents)
            {
                _logger.LogError("using a pulse counter for both pulses and offline events");
                return;
            }

            _receivingPulses = true;
            _startTime = UnixNow();
            startCount = _count;
        }

        // The port of pydoover `receive_pulse`: grace period, count, record the
        // timestamp, then invoke the user callback with *this* counter's count —
        // the listener's own counter is ignored, as in pydoover.
        _client.StartDiPulseListener(Pin, Edge, startCount, update =>
        {
            PulseCounterUpdate delivered;
            lock (_gate)
            {
                var now = UnixNow();
                if (now - _startTime < PulseGracePeriod)
                {
                    _logger.LogInformation(
                        "ignoring pulse on di={Pin} with dt={Delta}s", Pin, update.DeltaSeconds);
                    return;
                }

                _logger.LogDebug(
                    "received pulse on di={Pin} with dt={Delta}s", Pin, update.DeltaSeconds);
                _count++;
                _pulseTimestamps.Add(now);
                delivered = update with { Count = _count, Timestamp = null };
            }

            _callback?.Invoke(delivered);
        });
    }

    /// <summary>
    /// Fetch and process stored offline events for the pin (pydoover
    /// <c>update_events</c>). Not compatible with a counter already receiving
    /// live pulses.
    /// </summary>
    public async Task UpdateEventsAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_receivingPulses)
            {
                _logger.LogError("using a pulse counter for both pulses and offline events");
                return;
            }

            _receivingEvents = true;
        }

        var (_, events) = await _client.FetchDiEventsAsync(
            Pin, Edge, includeSystemEvents: true, eventsFrom: 0, cancellationToken);
        ReceiveEvents(events);
    }

    /// <summary>
    /// Seed the counter from already-known pulse timestamps (pydoover
    /// <c>add_existing_events</c>).
    /// </summary>
    public void AddExistingEvents(IEnumerable<double> timestamps)
    {
        lock (_gate)
        {
            if (_receivingPulses)
            {
                _logger.LogError("using a pulse counter for both pulses and offline events");
                return;
            }

            _receivingEvents = true;
            _pulseTimestamps.AddRange(timestamps);
            _count = (ulong)_pulseTimestamps.Count;
        }
    }

    /// <summary>
    /// Process a batch of platform events into pulses (pydoover
    /// <c>receive_events</c>): <c>DI_R</c>/<c>DI_F</c> count as rising/falling
    /// pulses, out-of-order events (within 10 ms of the newest) are dropped, and
    /// anything else goes to <see cref="SystemEventCallback"/>.
    /// </summary>
    public void ReceiveEvents(IEnumerable<PlatformEvent> events)
    {
        lock (_gate)
        {
            if (_receivingPulses)
            {
                _logger.LogError("using a pulse counter for both pulses and offline events");
                return;
            }

            _receivingEvents = true;
        }

        foreach (var platformEvent in events)
        {
            bool value;
            Edge? edge;
            switch (platformEvent.Event)
            {
                case "DI_R":
                    (value, edge) = (true, Docker.Edge.Rising);
                    break;
                case "DI_F":
                    (value, edge) = (false, Docker.Edge.Falling);
                    break;
                case "VI":
                    // Voltage events count as pulses with no DI edge (pydoover's
                    // handling of these is a latent TypeError; we count them).
                    (value, edge) = (false, null);
                    break;
                default:
                    // Could be a system event.
                    SystemEventCallback?.Invoke(platformEvent);
                    continue;
            }

            PulseCounterUpdate update;
            lock (_gate)
            {
                var timestamp = platformEvent.Time / 1000.0;
                if (timestamp == 0.0)
                {
                    timestamp = UnixNow();
                }

                var delta = 0.0;
                if (_pulseTimestamps.Count > 0)
                {
                    var last = _pulseTimestamps[^1];
                    if (timestamp <= last + 0.01)
                    {
                        _logger.LogWarning(
                            "ignoring old event on di={Pin} t={Timestamp} latest event: {Last}",
                            platformEvent.Pin,
                            timestamp,
                            last);
                        continue;
                    }

                    delta = timestamp - last;
                }

                _logger.LogInformation(
                    "received event on di={Pin} with t={Delta}s", platformEvent.Pin, delta);
                _count++;
                _pulseTimestamps.Add(timestamp);
                update = new PulseCounterUpdate
                {
                    Pin = Pin,
                    Value = value,
                    DeltaSeconds = delta,
                    Timestamp = timestamp,
                    Count = _count,
                    Edge = edge,
                };
            }

            _callback?.Invoke(update);
        }
    }

    /// <summary>
    /// The pulse timestamps within the rate window, measured back from the newest
    /// pulse (pydoover <c>get_pulses_in_window</c>).
    /// </summary>
    public IReadOnlyList<double> PulsesInWindow()
    {
        lock (_gate)
        {
            if (_pulseTimestamps.Count == 0)
            {
                return [];
            }

            var cutoff = _pulseTimestamps[^1] - _rateWindowSeconds;
            return _pulseTimestamps.Where(t => t > cutoff).ToList();
        }
    }

    /// <summary>Pulses per minute over the rate window (pydoover <c>get_pulses_per_minute</c>).</summary>
    public double PulsesPerMinute() => PulsesInWindow().Count * 60.0 / RateWindowSeconds;

    private static double UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}
