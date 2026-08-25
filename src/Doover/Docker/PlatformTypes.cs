using System.Text.Json.Nodes;
using Doover.Utils;
using Pb = Doover.Protocol.Platform;

namespace Doover.Docker;

/// <summary>
/// A digital-input edge selector (<c>"rising"</c>, <c>"falling"</c> or
/// <c>"both"</c> in pydoover's string-typed APIs).
/// </summary>
public enum Edge
{
    Rising,
    Falling,
    Both,
}

public static class EdgeExtensions
{
    /// <summary>The pydoover wire string.</summary>
    public static string Wire(this Edge edge) => edge switch
    {
        Edge.Rising => "rising",
        Edge.Falling => "falling",
        Edge.Both => "both",
        _ => throw new ArgumentOutOfRangeException(nameof(edge), edge, null),
    };

    /// <summary>
    /// The rising/falling flag pair <c>getDIEventsRequest</c> wants (pydoover
    /// <c>fetch_di_events</c>'s edge unpacking).
    /// </summary>
    public static (bool Rising, bool Falling) Flags(this Edge edge) => edge switch
    {
        Edge.Rising => (true, false),
        Edge.Falling => (false, true),
        Edge.Both => (true, true),
        _ => throw new ArgumentOutOfRangeException(nameof(edge), edge, null),
    };

    public static Edge Parse(string text) => text switch
    {
        "rising" => Edge.Rising,
        "falling" => Edge.Falling,
        "both" => Edge.Both,
        _ => throw new DooverException($"invalid edge: \"{text}\""),
    };
}

/// <summary>
/// A device location fix (pydoover <c>platform_types.Location</c>).
/// <para>
/// Latitude and longitude are always present — a response missing either means
/// the device has no fix, which
/// <see cref="PlatformClient.FetchLocationAsync"/> reports as <c>null</c> rather
/// than a location sitting at the proto default <c>(0, 0)</c>. The rest of the
/// fields are genuinely optional: not every modem reports them.
/// </para>
/// </summary>
public sealed record Location(
    float Latitude,
    float Longitude,
    float? AltitudeMetres = null,
    float? AccuracyMetres = null,
    float? SpeedMetresPerSecond = null,
    float? HeadingDegrees = null,
    int? SatelliteCount = null,
    string? Timestamp = null);

/// <summary>
/// One IO channel in the flat namespace shared with
/// <see cref="PlatformClient.FetchDiAsync"/> /
/// <see cref="PlatformClient.SetDoAsync"/> and friends (pydoover
/// <c>platform_types.IoChannel</c>).
/// </summary>
public sealed record IoChannel
{
    /// <summary>
    /// The global flat channel number — the number you pass to
    /// <c>FetchDiAsync</c>, <c>SetDoAsync</c> and the rest.
    /// </summary>
    public required int Channel { get; init; }

    /// <summary>Channel number on the owning device (e.g. DI 0 of slave 2).</summary>
    public required int DeviceChannel { get; init; }

    /// <summary>One of <c>"DI"</c>, <c>"DO"</c>, <c>"AI"</c>, <c>"AO"</c>.</summary>
    public required string IoType { get; init; }

    /// <summary>
    /// Analog channels only: e.g. <c>"voltage"</c>, <c>"current"</c>,
    /// <c>"temperature"</c>.
    /// </summary>
    public string? Kind { get; init; }

    /// <summary>Display units, e.g. <c>"V"</c>, <c>"mA"</c>, <c>"degC"</c>.</summary>
    public string? Units { get; init; }

    /// <summary>Whether DI edge events work on this channel.</summary>
    public bool SupportsEvents { get; init; }

    /// <summary>Whether pulse counters work on this channel.</summary>
    public bool SupportsPulseCounter { get; init; }

    /// <summary>
    /// Whether DI config (PNP/NPN, debounce, wake-on-event) works on this
    /// channel.
    /// </summary>
    public bool SupportsDiConfig { get; init; }

    internal static IoChannel FromProto(Pb.IoChannelDetail channel) => new()
    {
        Channel = channel.Channel,
        DeviceChannel = channel.DeviceChannel,
        IoType = channel.IoType,
        Kind = channel.HasKind ? channel.Kind : null,
        Units = channel.HasUnits ? channel.Units : null,
        SupportsEvents = channel.SupportsEvents,
        SupportsPulseCounter = channel.SupportsPulseCounter,
        SupportsDiConfig = channel.SupportsDiConfig,
    };
}

/// <summary>
/// The master or one slave, with the channels it contributes to the flat
/// namespace (pydoover <c>platform_types.IoDevice</c>).
/// </summary>
public sealed record IoDevice
{
    /// <summary><c>"master"</c>, or the slave's configured name.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// Driver type, e.g. <c>"doovit"</c>, <c>"moxa1242"</c>, <c>"point_io"</c>.
    /// Empty when synthesized from a platform interface that only supports
    /// <see cref="PlatformClient.FetchIoTableAsync"/>.
    /// </summary>
    public required string TypeName { get; init; }

    /// <summary>
    /// Slave index; 0 for the master — check <see cref="IsMaster"/>, not the
    /// index.
    /// </summary>
    public required int Index { get; init; }

    public required bool IsMaster { get; init; }

    /// <summary>Best-effort connectivity to the device.</summary>
    public required bool Online { get; init; }

    /// <summary>The channels this device contributes, in flat-channel order.</summary>
    public required IReadOnlyList<IoChannel> Channels { get; init; }

    /// <summary>
    /// This device's channels of one IO type — pydoover
    /// <c>IoDevice.channels_of</c>. Unsorted: it keeps the device's own order.
    /// </summary>
    public IReadOnlyList<IoChannel> ChannelsOf(string ioType) =>
        Channels.Where(c => c.IoType == ioType).ToList();

    internal static IoDevice FromProto(Pb.IoDeviceDetail device) => new()
    {
        Name = device.Name,
        // pydoover's dataclass field is `type`, which C# can't spell as a member.
        TypeName = device.Type,
        Index = device.Index,
        IsMaster = device.IsMaster,
        Online = device.Online,
        Channels = device.Channels.Select(IoChannel.FromProto).ToList(),
    };
}

/// <summary>
/// The full IO layout of a device: the master plus any configured slaves
/// (pydoover <c>platform_types.IoDetails</c>).
/// <para>
/// This is the discovery result for apps that adapt to whatever IO the device
/// actually has, rather than hardcoding channel counts.
/// </para>
/// </summary>
public sealed record IoDetails(IReadOnlyList<IoDevice> Devices)
{
    /// <summary>The master device, or <c>null</c> if the layout marks no master.</summary>
    public IoDevice? Master => Devices.FirstOrDefault(d => d.IsMaster);

    /// <summary>
    /// All channels of one IO type across every device, in flat-channel order
    /// (pydoover <c>IoDetails.channels</c>).
    /// </summary>
    public IReadOnlyList<IoChannel> Channels(string ioType) =>
        Devices.SelectMany(d => d.Channels)
            .Where(c => c.IoType == ioType)
            .OrderBy(c => c.Channel)
            .ToList();

    internal static IoDetails FromProto(IEnumerable<Pb.IoDeviceDetail> devices) =>
        new(devices.Select(IoDevice.FromProto).ToList());

    /// <summary>
    /// Synthesize an <see cref="IoDetails"/> from a
    /// <see cref="PlatformClient.FetchIoTableAsync"/> mapping (pydoover
    /// <c>IoDetails.from_io_table</c>).
    /// <para>
    /// This is the fallback for platform interfaces that predate
    /// <c>getIoDetails</c>: the table only lists flat channel numbers per IO
    /// type, so everything lands on one anonymous master device with no
    /// per-channel metadata or capability flags. Non-numeric entries are skipped
    /// rather than guessed at.
    /// </para>
    /// </summary>
    public static IoDetails FromIoTable(JsonNode? ioTable)
    {
        var channels = new List<IoChannel>();
        if (ioTable is JsonObject table)
        {
            foreach (var (ioType, entries) in table)
            {
                if (entries is not JsonArray list)
                {
                    continue;
                }

                foreach (var entry in list)
                {
                    // pydoover's `int(ch)` accepts an int or a numeric string.
                    var number = JsonUtil.AsLong(entry)
                                 ?? (long.TryParse(JsonUtil.AsString(entry), out var parsed) ? parsed : null);
                    if (number is not { } value)
                    {
                        continue;
                    }

                    channels.Add(new IoChannel
                    {
                        Channel = (int)value,
                        DeviceChannel = (int)value,
                        IoType = ioType,
                    });
                }
            }
        }

        return new IoDetails([
            new IoDevice
            {
                Name = "master",
                TypeName = string.Empty,
                Index = 0,
                IsMaster = true,
                Online = true,
                Channels = channels,
            },
        ]);
    }
}

/// <summary>
/// A platform event (pydoover <c>platform_types.Event</c>), e.g. a digital-input
/// edge recorded while the compute module was asleep.
/// </summary>
public sealed record PlatformEvent(
    int EventId,
    string Event,
    int Pin,
    string Value,
    long Time,
    bool? Cm4Online)
{
    internal static PlatformEvent FromProto(Pb.EventDetail e) => new(
        e.EventId,
        e.Event,
        e.Pin,
        e.Value,
        e.Time,
        e.HasCm4Online ? e.Cm4Online : null);
}

/// <summary>One item from the <c>startPulseCounter</c> server stream.</summary>
public sealed record DiPulse(int? Di, bool? Value, float? DeltaSeconds);

/// <summary>
/// What a pulse/event listener delivers to its callback — the argument tuple of
/// pydoover's <c>PulseCounterCallback</c> as a record (events-mode callbacks
/// additionally get the event timestamp).
/// </summary>
public sealed record PulseCounterUpdate
{
    /// <summary>The pin the pulse was received on.</summary>
    public required int Pin { get; init; }

    /// <summary>The digital-input value (true = high).</summary>
    public required bool Value { get; init; }

    /// <summary>Time since the previous pulse, in seconds.</summary>
    public required double DeltaSeconds { get; init; }

    /// <summary>
    /// Unix timestamp of the pulse (events mode only; live pulses are "now").
    /// </summary>
    public double? Timestamp { get; init; }

    /// <summary>Total pulses counted so far.</summary>
    public required ulong Count { get; init; }

    /// <summary>The edge the pulse was received on (<c>null</c> for non-DI events).</summary>
    public Edge? Edge { get; init; }
}

/// <summary>
/// Patch for a digital input's stored configuration, applied by
/// <see cref="PlatformClient.SetDiConfigAsync"/>. Only the fields you set are
/// changed; leaving one unset keeps the existing stored value (pydoover
/// <c>set_di_config</c> kwargs).
/// </summary>
public sealed class DiConfigUpdate
{
    /// <summary>Whether the input is in PNP (sourcing) mode.</summary>
    public bool? PnpMode { get; set; }

    /// <summary>The edges that trigger an interrupt/event on this pin.</summary>
    public Edge? IrqEdge { get; set; }

    /// <summary>Debounce time in milliseconds.</summary>
    public int? DebounceMs { get; set; }

    /// <summary>
    /// Whether an event on this pin should wake the device from shutdown.
    /// </summary>
    public bool? WakeOnEvent { get; set; }
}
