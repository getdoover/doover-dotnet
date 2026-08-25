using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover;

/// <summary>The <c>event_name</c> strings the agent emits.</summary>
public static class EventNames
{
    public const string AggregateUpdate = "AggregateUpdate";
    public const string MessageCreate = "MessageCreate";
    public const string MessageUpdate = "MessageUpdate";
    public const string OneShotMessage = "OneShotMessage";
    public const string ChannelSync = "ChannelSync";
}

/// <summary>
/// Which event kinds a subscriber wants delivered — pydoover's
/// <c>EventSubscription</c> flag.
/// </summary>
[Flags]
public enum EventSubscriptions
{
    None = 0,
    MessageCreate = 1 << 0,
    MessageUpdate = 1 << 1,
    AggregateUpdate = 1 << 2,
    OneShotMessage = 1 << 3,
    ChannelSync = 1 << 4,
    All = MessageCreate | MessageUpdate | AggregateUpdate | OneShotMessage | ChannelSync,
}

/// <summary>
/// A channel event delivered over <c>ChannelEventSubscription</c>.
/// <para>
/// The agent sends the whole event payload as a JSON string in
/// <c>data_json</c> (we always subscribe with <c>WIRE_FORMAT_JSON_ONLY</c>, so
/// the protobuf <c>Struct</c> is never built — matching pydoover's default).
/// Rather than model every payload shape as a rigid class (they drift), the
/// parsed JSON is kept as-is with typed accessors for the fields apps read.
/// </para>
/// </summary>
public sealed class ChannelEvent
{
    public ChannelEvent(string eventName, string channel, JsonNode? payload)
    {
        EventName = eventName;
        Channel = channel;
        Payload = payload;
    }

    public string EventName { get; }

    public string Channel { get; }

    /// <summary>The full decoded payload (<c>data_json</c>).</summary>
    public JsonNode? Payload { get; }

    /// <summary>
    /// Synthesize a <c>ChannelSync</c> event from the initial aggregate fetched
    /// on subscription, so subscribers get the channel's boot state through the
    /// same delivery path as live events (pydoover <c>ChannelSyncEvent</c>).
    /// </summary>
    public static ChannelEvent SynthesizeChannelSync(string channel, JsonNode? aggregateData) =>
        new(
            EventNames.ChannelSync,
            channel,
            new JsonObject
            {
                ["aggregate"] = new JsonObject { ["data"] = JsonUtil.Clone(aggregateData) },
            });

    public bool IsAggregateUpdate => EventName == EventNames.AggregateUpdate;

    public bool IsMessageCreate => EventName == EventNames.MessageCreate;

    public bool IsMessageUpdate => EventName == EventNames.MessageUpdate;

    public bool IsOneShot => EventName == EventNames.OneShotMessage;

    public bool IsChannelSync => EventName == EventNames.ChannelSync;

    /// <summary>
    /// The <see cref="EventSubscriptions"/> flag this event corresponds to, or
    /// <see cref="EventSubscriptions.None"/> for an unrecognised event name
    /// (pydoover <c>_event_type_to_flag</c>).
    /// </summary>
    public EventSubscriptions SubscriptionFlag => EventName switch
    {
        EventNames.MessageCreate => EventSubscriptions.MessageCreate,
        EventNames.MessageUpdate => EventSubscriptions.MessageUpdate,
        EventNames.AggregateUpdate => EventSubscriptions.AggregateUpdate,
        EventNames.OneShotMessage => EventSubscriptions.OneShotMessage,
        EventNames.ChannelSync => EventSubscriptions.ChannelSync,
        _ => EventSubscriptions.None,
    };

    /// <summary>
    /// For AggregateUpdate / ChannelSync: the full merged aggregate data
    /// (<c>payload.aggregate.data</c>).
    /// </summary>
    public JsonNode? AggregateData => JsonUtil.GetPath(Payload, "aggregate", "data");

    /// <summary>
    /// For AggregateUpdate: just the diff that triggered this event
    /// (<c>payload.request_data.data</c>).
    /// </summary>
    public JsonNode? AggregateDiff => JsonUtil.GetPath(Payload, "request_data", "data");

    /// <summary>
    /// For MessageCreate / MessageUpdate / OneShotMessage: the message body
    /// (<c>payload.data</c>).
    /// </summary>
    public JsonNode? MessageData => JsonUtil.Get(Payload, "data");

    /// <summary>The message / one-shot id, if present.</summary>
    public ulong? MessageId => JsonUtil.AsId(JsonUtil.Get(Payload, "id"));

    /// <summary>The author id (agent id or cloud-user id), if present.</summary>
    public ulong? AuthorId => JsonUtil.AsId(JsonUtil.Get(Payload, "author_id"));

    public override string ToString() => $"{EventName} on '{Channel}'";
}
