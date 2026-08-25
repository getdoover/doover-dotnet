using System.Text.Json.Nodes;

namespace Doover;

/// <summary>
/// How hard the device agent should try to get a write to the cloud
/// (pydoover's <c>QOS_AT_MOST_ONCE</c> / <c>QOS_DEFAULT</c>).
/// <para>
/// QoS governs <em>cloud</em> delivery only. The local write, the local cache
/// update and the local event fan-out are identical at every level, so an app
/// writing at <see cref="AtMostOnce"/> still sees its own event and still reads
/// its own value back.
/// </para>
/// <para>
/// The proto field is an <c>optional uint32</c> rather than an enum precisely
/// because absent must mean <c>1</c>: a proto3 enum's zero value is unavoidably
/// its default, which would silently reclassify every existing client's writes
/// as fire-and-forget. <see cref="QosExtensions.Wire"/> therefore omits the
/// field on the default path.
/// </para>
/// </summary>
public enum Qos
{
    /// <summary>
    /// 0 — fire-and-forget. Attempted once if the cloud is reachable at write
    /// time, otherwise dropped. Never queued to disk, never retried.
    /// </summary>
    AtMostOnce = 0,

    /// <summary>
    /// 1 — the agent's normal durability routing. The default, and what every
    /// client got before <c>qos</c> existed (pydoover <c>QOS_DEFAULT</c>).
    /// </summary>
    Standard = 1,
}

public static class QosExtensions
{
    /// <summary>
    /// The proto field value, or <c>null</c> when it carries the default meaning
    /// and should be omitted so the request matches a pre-<c>qos</c> client's bytes.
    /// </summary>
    public static uint? Wire(this Qos qos) => qos == Qos.Standard ? null : 0u;

    /// <summary>The numeric level, always present (pydoover's module constants).</summary>
    public static uint Value(this Qos qos) => (uint)qos;

    /// <summary>
    /// Parse a numeric level, as it arrives on the wire. An absent field is
    /// <see cref="Qos.Standard"/>; an unknown level is rejected rather than guessed.
    /// </summary>
    public static Qos FromValue(uint value) => value switch
    {
        0 => Qos.AtMostOnce,
        1 => Qos.Standard,
        _ => throw new InvalidPayloadException($"unknown qos level {value}"),
    };
}

/// <summary>A file attached to an aggregate or message (pydoover <c>Attachment</c>).</summary>
/// <param name="Filename">The attachment's file name.</param>
/// <param name="ContentType">Absent when the agent doesn't know the type.</param>
/// <param name="Size">Size in bytes.</param>
/// <param name="Url">Where the bytes can be fetched from.</param>
public sealed record Attachment(string Filename, string? ContentType, ulong Size, string Url)
{
    /// <summary>
    /// The pydoover <c>Attachment.to_dict()</c> shape — note <c>size</c>, not
    /// the proto's <c>size_bytes</c>.
    /// </summary>
    public JsonObject ToJson() => new()
    {
        ["filename"] = Filename,
        ["content_type"] = ContentType,
        ["size"] = Size,
        ["url"] = Url,
    };
}

/// <summary>
/// A channel aggregate: the whole object, not just its payload. <c>Data</c> is
/// the current state; the attachments and update stamp are part of the aggregate
/// too, and pydoover's <c>Aggregate</c> carries all three.
/// <para>
/// Callers that only ever want the payload take the
/// <see cref="IChannelBackend.FetchChannelDataAsync"/> path instead.
/// </para>
/// </summary>
public sealed class ChannelAggregate
{
    public ChannelAggregate(JsonNode? data, IReadOnlyList<Attachment> attachments, ulong? lastUpdated)
    {
        Data = data;
        Attachments = attachments;
        LastUpdated = lastUpdated;
    }

    public JsonNode? Data { get; }

    public IReadOnlyList<Attachment> Attachments { get; }

    /// <summary>Unix epoch milliseconds of the last write, as the agent reports it.</summary>
    public ulong? LastUpdated { get; }

    /// <summary>
    /// The pydoover <c>Aggregate.to_dict()</c> shape, which the CLI prints
    /// verbatim. <c>last_updated</c> is a float there (a <c>datetime</c> scaled
    /// to milliseconds), so it stays a float here.
    /// </summary>
    public JsonObject ToJson() => new()
    {
        ["data"] = Utils.JsonUtil.Clone(Data),
        ["attachments"] = new JsonArray(Attachments.Select(a => (JsonNode?)a.ToJson()).ToArray()),
        ["last_updated"] = LastUpdated is { } ms ? (double)ms : null,
    };
}

/// <summary>Options for an aggregate write (<c>update_channel_aggregate</c>).</summary>
public sealed class AggregateOptions
{
    /// <summary>
    /// Coalesce with other writes to this channel and flush at most this old
    /// (seconds). 0 = publish immediately.
    /// </summary>
    public float MaxAgeSecs { get; set; }

    /// <summary>Log a historical datapoint in addition to updating current state.</summary>
    public bool SaveLog { get; set; }

    /// <summary>Replace the whole aggregate rather than merge-patch it.</summary>
    public bool ReplaceData { get; set; }

    public bool ClearAttachments { get; set; }

    /// <summary>
    /// Dotted key paths to <em>replace</em> (rather than merge) within an
    /// otherwise merge-patch write — pydoover's <c>replace_keys</c>
    /// (<c>?replace=</c> on the HTTP aggregate endpoint, <c>replace_keys</c> on
    /// <c>UpdateAggregateRequest</c>), used by the processor's
    /// <c>publish_ui_schema</c> clear path (<c>state.children.&lt;app_key&gt;</c>).
    /// <para>Honoured by both backends: the device agent gained the proto field
    /// in pydoover 1.11.</para>
    /// </summary>
    public IList<string> ReplaceKeys { get; } = new List<string>();

    /// <summary>
    /// Ask the server not to echo the updated aggregate back — pydoover's
    /// <c>suppress_response</c> (<c>?suppress_response=true</c>), the HTTP
    /// equivalent of the device agent's <c>return_aggregate=false</c>.
    /// <para>Only meaningful on the HTTP backend, and only to callers that use
    /// the returned aggregate; the <see cref="IChannelBackend"/> method discards
    /// it either way, so it sets this itself.</para>
    /// </summary>
    public bool SuppressResponse { get; set; }

    /// <summary>
    /// How hard the device agent should try to get this write to the cloud
    /// (pydoover's <c>qos</c>).
    /// <para>Device-agent only, like <see cref="MaxAgeSecs"/>: an HTTP write goes
    /// to the cloud itself, so there is no delivery for the agent to route and
    /// the cloud backend ignores this.</para>
    /// </summary>
    public Qos Qos { get; set; } = Qos.Standard;
}

/// <summary>Options for <c>update_message</c>.</summary>
public sealed class UpdateMessageOptions
{
    /// <summary>Replace the whole payload rather than merge-patch it.</summary>
    public bool ReplaceData { get; set; }

    public bool ClearAttachments { get; set; }

    /// <summary>
    /// How hard the device agent should try to get this write to the cloud.
    /// Device-agent only — see <see cref="AggregateOptions.Qos"/>.
    /// </summary>
    public Qos Qos { get; set; } = Qos.Standard;
}

/// <summary>
/// Async channel reads/writes, independent of the transport.
/// <para>
/// pydoover shares its RPC/UI/tags managers between the device agent and the
/// processor by duck typing; this interface makes that contract explicit so the
/// managers (<see cref="Rpc.RpcManager"/>, <see cref="Ui.UiRuntime"/>) are
/// written once. Implemented by
/// <see cref="Docker.DeviceAgentClient"/> (gRPC, persistent connection) and by
/// <see cref="Api.DataClient"/> (HTTP, for processors).
/// </para>
/// </summary>
public interface IChannelBackend
{
    /// <summary>
    /// Current aggregate <em>data</em> for a channel, or <c>null</c> if it
    /// doesn't exist.
    /// <para>Only the payload: the managers behind this interface never need the
    /// attachments or update stamp, and the subscription cache backing some
    /// implementations only holds data. For the whole aggregate, use
    /// <see cref="Docker.DeviceAgentClient.FetchChannelAggregateAsync"/>.</para>
    /// </summary>
    Task<JsonNode?> FetchChannelDataAsync(string channel, CancellationToken cancellationToken = default);

    /// <summary>Merge-write (or replace, per the options) a channel aggregate.</summary>
    Task UpdateChannelAggregateAsync(
        string channel,
        JsonNode? data,
        AggregateOptions options,
        CancellationToken cancellationToken = default);

    /// <summary>Append a message to a channel; returns the minted message id.</summary>
    Task<ulong> CreateMessageAsync(
        string channel,
        JsonNode? data,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Update an existing message's payload (merge unless
    /// <see cref="UpdateMessageOptions.ReplaceData"/>).
    /// </summary>
    Task UpdateMessageAsync(
        string channel,
        ulong messageId,
        JsonNode? data,
        UpdateMessageOptions options,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether this backend holds a live event connection (docker: yes;
    /// processor over HTTP: no — pydoover's <c>is_processor</c> checks gate
    /// subscription-dependent behaviour on this).
    /// </summary>
    bool HasPersistentConnection { get; }
}
