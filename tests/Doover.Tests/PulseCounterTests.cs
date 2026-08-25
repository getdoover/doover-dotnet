using Doover.Docker;

namespace Doover.Tests;

/// <summary>
/// The pulse counter's own arithmetic: turning offline DI events into counted
/// pulses, the rate window, and the refusal to mix live and offline modes.
/// <para>
/// It talks to a platform client for the live-pulse path only, so the event path
/// and the windowing are testable without any transport.
/// </para>
/// </summary>
public class PulseCounterTests
{
    private static PulseCounter Counter(
        out List<PulseCounterUpdate> seen,
        double rateWindowSeconds = 60.0)
    {
        var updates = new List<PulseCounterUpdate>();
        seen = updates;

        // Pointed at a port nothing listens on: the event path never dials, and
        // this test never starts the live listener.
        var client = new PlatformClient("http://127.0.0.1:1");
        return client.CreatePulseCounter(
            di: 0,
            edge: Edge.Rising,
            callback: updates.Add,
            rateWindowSeconds: rateWindowSeconds,
            autoStart: false);
    }

    private static PlatformEvent DiEvent(string name, long timeMs) =>
        new(EventId: 1, Event: name, Pin: 0, Value: "1", Time: timeMs, Cm4Online: null);

    [Fact]
    public void EventsAreCountedDedupedAndTimestamped()
    {
        var counter = Counter(out var seen);

        counter.ReceiveEvents(
        [
            DiEvent("DI_R", 10_000),
            DiEvent("DI_F", 12_000),
            // Within 10 ms of the newest pulse: dropped as an out-of-order event.
            DiEvent("DI_R", 12_005),
            // A system event doesn't count as a pulse.
            DiEvent("CM4_ON", 13_000),
            DiEvent("DI_R", 14_000),
        ]);

        Assert.Equal(3ul, counter.Count);
        Assert.Equal(3, seen.Count);

        // The first pulse has no predecessor, so no delta.
        Assert.Equal(0.0, seen[0].DeltaSeconds);
        Assert.Equal(Edge.Rising, seen[0].Edge);
        Assert.True(seen[0].Value);

        // The second is two seconds after the first.
        Assert.Equal(2.0, seen[1].DeltaSeconds);
        Assert.Equal(Edge.Falling, seen[1].Edge);
        Assert.False(seen[1].Value);

        Assert.Equal(3ul, seen[2].Count);
        // Events carry the event's own timestamp; live pulses don't.
        Assert.Equal(14.0, seen[2].Timestamp);
    }

    [Fact]
    public void ASystemEventReachesTheSystemEventCallback()
    {
        var counter = Counter(out _);
        var systemEvents = new List<PlatformEvent>();
        counter.SystemEventCallback = systemEvents.Add;

        counter.ReceiveEvents([DiEvent("DI_R", 1_000), DiEvent("IO_BOARD_RESET", 2_000)]);

        Assert.Equal(1ul, counter.Count);
        Assert.Equal("IO_BOARD_RESET", Assert.Single(systemEvents).Event);
    }

    [Fact]
    public void AVoltageEventCountsAsAPulseWithNoEdge()
    {
        var counter = Counter(out var seen);
        counter.ReceiveEvents([DiEvent("VI", 1_000)]);

        Assert.Equal(1ul, counter.Count);
        Assert.Null(Assert.Single(seen).Edge);
    }

    [Fact]
    public void TheRateWindowIsMeasuredBackFromTheNewestPulse()
    {
        var counter = Counter(out _);

        // Four pulses ten seconds apart. A 60 s window from the newest (t=130)
        // covers everything after t=70, so all four.
        counter.AddExistingEvents([100.0, 110.0, 120.0, 130.0]);

        Assert.Equal(4ul, counter.Count);
        Assert.Equal(4, counter.PulsesInWindow().Count);
        Assert.Equal(4.0, counter.PulsesPerMinute());

        // Shrink it: only pulses newer than 130 - 15 = 115 remain.
        counter.RateWindowSeconds = 15.0;
        Assert.Equal([120.0, 130.0], counter.PulsesInWindow());
        Assert.Equal(8.0, counter.PulsesPerMinute());
    }

    [Fact]
    public void AnEmptyCounterHasNoWindowAndNoRate()
    {
        var counter = Counter(out _);
        Assert.Empty(counter.PulsesInWindow());
        Assert.Equal(0.0, counter.PulsesPerMinute());
    }

    [Fact]
    public void TheTwoModesAreMutuallyExclusive()
    {
        var counter = Counter(out _);

        // Seeding events puts it in offline-event mode...
        counter.AddExistingEvents([1.0]);

        // ...so the live-pulse listener refuses to start rather than
        // interleaving two sources into one count.
        counter.StartListeningForPulses();
        Assert.False(counter.IsReceivingPulses);
    }

    [Fact]
    public void TheCountCanBeSeededForAResumingApp()
    {
        var counter = Counter(out _);
        counter.Count = 5_000;
        counter.ReceiveEvents([DiEvent("DI_R", 1_000)]);
        Assert.Equal(5_001ul, counter.Count);
    }
}
