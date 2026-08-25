using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Models;

/// <summary>
/// The token-upgrade payload returned by the processor info endpoints
/// (<c>GET /processors/subscriptions/{id}</c> /
/// <c>GET /processors/schedules/{id}</c>) or embedded in the event as
/// <c>d.upgrade</c> — pydoover <c>SubscriptionInfo</c>.
/// <para>
/// It carries the full bearer token plus the seeded channels the processor
/// almost always needs (<c>ui_state</c>, <c>ui_cmds</c>, <c>tag_values</c>,
/// <c>deployment_config</c>), saving one round-trip each.
/// </para>
/// </summary>
public sealed class SubscriptionInfo
{
    public required ulong AgentId { get; init; }

    public ulong? OrganisationId { get; init; }

    public required string AppKey { get; init; }

    public JsonNode? DeploymentConfig { get; init; }

    public JsonNode? UiState { get; init; }

    public JsonNode? UiCmds { get; init; }

    public JsonNode? TagValues { get; init; }

    /// <summary>
    /// <c>{"config": {...}, "status": {...}}</c> — absent for organisation
    /// processors and freshly-created devices.
    /// </summary>
    public JsonNode? ConnectionData { get; init; }

    public required string Token { get; init; }

    /// <summary>
    /// pydoover <c>SubscriptionInfo.from_dict</c> — the ids coerce from a number
    /// or a string; the channel seeds default to null.
    /// </summary>
    public static SubscriptionInfo FromJson(JsonNode? data) => new()
    {
        AgentId = JsonUtil.AsId(JsonUtil.Get(data, "agent_id"))
            ?? throw new InvalidPayloadException("SubscriptionInfo missing agent_id"),
        OrganisationId = JsonUtil.AsId(JsonUtil.Get(data, "organisation_id")),
        AppKey = JsonUtil.GetString(data, "app_key")
            ?? throw new InvalidPayloadException("SubscriptionInfo missing app_key"),
        DeploymentConfig = JsonUtil.Clone(JsonUtil.Get(data, "deployment_config")),
        UiState = JsonUtil.Clone(JsonUtil.Get(data, "ui_state")),
        UiCmds = JsonUtil.Clone(JsonUtil.Get(data, "ui_cmds")),
        TagValues = JsonUtil.Clone(JsonUtil.Get(data, "tag_values")),
        ConnectionData = JsonUtil.Clone(JsonUtil.Get(data, "connection_data")),
        Token = JsonUtil.GetString(data, "token")
            ?? throw new InvalidPayloadException("SubscriptionInfo missing token"),
    };
}

/// <summary>
/// pydoover <c>ConnectionDetermination</c> — the server-facing verdict attached
/// to a connection ping.
/// </summary>
public enum ConnectionDetermination
{
    Online,
    Offline,
}

/// <summary>pydoover <c>ConnectionStatus</c> — how the agent's link is currently classed.</summary>
public enum ConnectionStatus
{
    ContinuousOnline,
    ContinuousOnlineNoPing,
    ContinuousOffline,
    ContinuousPending,

    /// <summary>The default for processor pings (pydoover <c>periodic_unknown</c>).</summary>
    PeriodicUnknown,
    Unknown,
}

/// <summary>Wire names for the connection enums.</summary>
public static class ConnectionEnums
{
    public static string Wire(this ConnectionDetermination determination) =>
        determination == ConnectionDetermination.Online ? "Online" : "Offline";

    public static string Wire(this ConnectionStatus status) => status switch
    {
        ConnectionStatus.ContinuousOnline => "ContinuousOnline",
        ConnectionStatus.ContinuousOnlineNoPing => "ContinuousOnlineNoPing",
        ConnectionStatus.ContinuousOffline => "ContinuousOffline",
        ConnectionStatus.ContinuousPending => "ContinuousPending",
        ConnectionStatus.PeriodicUnknown => "PeriodicUnknown",
        _ => "Unknown",
    };
}
