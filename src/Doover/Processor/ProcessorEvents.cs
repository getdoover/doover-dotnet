using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Processor;

/// <summary><c>{"agent_id": …, "name": …}</c> — pydoover <c>ChannelID</c>.</summary>
public sealed record ChannelId(ulong AgentId, string Name)
{
    internal static ChannelId FromJson(JsonNode? data) => new(
        JsonUtil.AsId(JsonUtil.Get(data, "agent_id")) ?? 0,
        JsonUtil.GetString(data, "name")
            ?? throw new InvalidPayloadException("channel missing name"));
}

/// <summary>
/// A channel message riding in an event — pydoover <c>Message</c> (the subset
/// events carry; attachments stay out).
/// </summary>
public sealed record EventMessage(ulong Id, ulong AuthorId, ChannelId Channel, JsonNode? Data)
{
    internal static EventMessage FromJson(JsonNode? data) => new(
        JsonUtil.AsId(JsonUtil.Get(data, "id")) ?? 0,
        JsonUtil.AsId(JsonUtil.Get(data, "author_id")) ?? 0,
        ChannelId.FromJson(
            JsonUtil.Get(data, "channel")
            ?? throw new InvalidPayloadException("message missing channel")),
        JsonUtil.Clone(JsonUtil.Get(data, "data")));
}

/// <summary>
/// The decoded, typed invocation payload — one subclass per <c>op</c>. This is
/// what the filters see.
/// </summary>
public abstract class ProcessorEvent
{
    /// <summary>The <c>op</c> string this event was decoded from.</summary>
    public abstract string Op { get; }

    /// <summary>
    /// The channel that triggered this invocation, for message and aggregate
    /// events (it drives the anti-recursion guard).
    /// </summary>
    public virtual string? InvokingChannel => null;
}

/// <summary>
/// <c>op = "on_message_create"</c> — pydoover
/// <c>MessageCreateEvent.from_dict</c>: <c>d</c> is either
/// <c>{"message": {…}}</c> or the message itself.
/// </summary>
public sealed class MessageCreateEvent : ProcessorEvent
{
    public required ChannelId Channel { get; init; }

    public required EventMessage Message { get; init; }

    public override string Op => "on_message_create";

    public override string? InvokingChannel => Channel.Name;

    internal static MessageCreateEvent FromJson(JsonNode? d)
    {
        var message = EventMessage.FromJson(JsonUtil.Get(d, "message") ?? d);
        return new MessageCreateEvent { Channel = message.Channel, Message = message };
    }
}

/// <summary>
/// <c>op = "on_aggregate_update"</c> — pydoover <c>AggregateUpdateEvent</c>.
/// <see cref="AggregateData"/> is the full merged state;
/// <see cref="RequestData"/> is the diff that triggered the event.
/// </summary>
public sealed class AggregateUpdateEvent : ProcessorEvent
{
    public required ulong AuthorId { get; init; }

    public required ChannelId Channel { get; init; }

    /// <summary>Full merged aggregate data.</summary>
    public JsonNode? AggregateData { get; init; }

    /// <summary>The write that triggered this event.</summary>
    public JsonNode? RequestData { get; init; }

    public ulong? OrganisationId { get; init; }

    public override string Op => "on_aggregate_update";

    public override string? InvokingChannel => Channel.Name;

    internal static AggregateUpdateEvent FromJson(JsonNode? d) => new()
    {
        AuthorId = JsonUtil.AsId(JsonUtil.Get(d, "author_id")) ?? 0,
        Channel = ChannelId.FromJson(
            JsonUtil.Get(d, "channel")
            ?? throw new InvalidPayloadException("event missing channel")),
        AggregateData = JsonUtil.Clone(JsonUtil.GetPath(d, "aggregate", "data")),
        RequestData = JsonUtil.Clone(JsonUtil.GetPath(d, "request_data", "data")),
        OrganisationId = JsonUtil.AsId(JsonUtil.Get(d, "organisation_id")),
    };
}

/// <summary><c>op = "on_deployment"</c> — the app was (re)deployed to an agent.</summary>
public sealed class DeploymentEvent : ProcessorEvent
{
    public required ulong AgentId { get; init; }

    public JsonNode? AppId { get; init; }

    public JsonNode? AppInstallId { get; init; }

    public required string AppKey { get; init; }

    public required string AppDisplayName { get; init; }

    public override string Op => "on_deployment";

    internal static DeploymentEvent FromJson(JsonNode? d) => new()
    {
        AgentId = JsonUtil.AsId(JsonUtil.Get(d, "agent_id")) ?? 0,
        AppId = JsonUtil.Clone(JsonUtil.Get(d, "app_id")),
        AppInstallId = JsonUtil.Clone(JsonUtil.Get(d, "app_install_id")),
        AppKey = JsonUtil.GetString(d, "app_key") ?? string.Empty,
        AppDisplayName = JsonUtil.GetString(d, "app_display_name") ?? string.Empty,
    };
}

/// <summary><c>op = "on_schedule"</c> — an EventBridge schedule fired.</summary>
public sealed class ScheduleEvent : ProcessorEvent
{
    public required string ScheduleId { get; init; }

    public override string Op => "on_schedule";

    internal static ScheduleEvent FromJson(JsonNode? d) => new()
    {
        ScheduleId = ProcessorEventDecoder.IdString(JsonUtil.Get(d, "schedule_id")) ?? string.Empty,
    };
}

/// <summary>
/// <c>op = "on_ingestion_endpoint"</c> — an HTTP ingestion endpoint was hit.
/// <see cref="Payload"/> is the raw (base64-wrapped) body from doover-data;
/// <see cref="Data"/> is what
/// <see cref="DooverProcessor.ParseIngestionPayload"/> made of it (by default
/// base64 then JSON).
/// </summary>
public sealed class IngestionEndpointEvent : ProcessorEvent
{
    public required string IngestionId { get; init; }

    public required ulong AgentId { get; init; }

    public ulong? OrganisationId { get; init; }

    /// <summary>The raw payload as delivered (base64-encoded body bytes).</summary>
    public required string Payload { get; init; }

    /// <summary>The decoded payload.</summary>
    public JsonNode? Data { get; init; }

    public string? InvocationUrl { get; init; }

    public string? ContentType { get; init; }

    public override string Op => "on_ingestion_endpoint";

    internal static IngestionEndpointEvent FromJson(JsonNode? d, JsonNode? parsed) => new()
    {
        IngestionId = ProcessorEventDecoder.IdString(JsonUtil.Get(d, "ingestion_id")) ?? string.Empty,
        AgentId = JsonUtil.AsId(JsonUtil.Get(d, "agent_id")) ?? 0,
        OrganisationId = JsonUtil.AsId(JsonUtil.Get(d, "organisation_id")),
        Payload = JsonUtil.GetString(d, "payload") ?? string.Empty,
        Data = parsed,
        InvocationUrl = JsonUtil.GetString(d, "invocation_url"),
        ContentType = JsonUtil.GetString(d, "content_type"),
    };
}

/// <summary><c>op = "on_manual_invoke"</c> — invoked by hand from the Doover UI or CLI.</summary>
public sealed class ManualInvokeEvent : ProcessorEvent
{
    public ulong? OrganisationId { get; init; }

    public JsonNode? Payload { get; init; }

    public override string Op => "on_manual_invoke";

    internal static ManualInvokeEvent FromJson(JsonNode? d) => new()
    {
        OrganisationId = JsonUtil.AsId(JsonUtil.Get(d, "organisation_id")),
        Payload = JsonUtil.Clone(JsonUtil.Get(d, "payload")),
    };
}

/// <summary>Decodes the invocation's <c>op</c> plus <c>d</c> into a typed event.</summary>
internal static class ProcessorEventDecoder
{
    /// <summary>Render an ID that may be a JSON string or number as a string.</summary>
    internal static string? IdString(JsonNode? value)
    {
        if (value is null)
        {
            return null;
        }

        return value.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.String => JsonUtil.AsString(value),
            System.Text.Json.JsonValueKind.Number => PythonJson.Dump(value),
            _ => null,
        };
    }

    /// <summary>Decode one event; <c>null</c> for an unknown <c>op</c>.</summary>
    internal static ProcessorEvent? Decode(DooverProcessor processor, string op, JsonNode? d) => op switch
    {
        "on_message_create" => MessageCreateEvent.FromJson(d),
        "on_aggregate_update" => AggregateUpdateEvent.FromJson(d),
        "on_deployment" => DeploymentEvent.FromJson(d),
        "on_schedule" => ScheduleEvent.FromJson(d),
        "on_ingestion_endpoint" => IngestionEndpointEvent.FromJson(
            d,
            processor.ParseIngestionPayload(JsonUtil.GetString(d, "payload") ?? string.Empty)),
        "on_manual_invoke" => ManualInvokeEvent.FromJson(d),
        _ => null,
    };
}
