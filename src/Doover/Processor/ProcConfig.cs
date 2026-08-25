using System.Text.Json.Nodes;
using Doover.Utils;
using Microsoft.Extensions.Logging;

namespace Doover.Processor;

/// <summary>
/// One destination for the per-invocation summary message (pydoover
/// <c>InvocationPublishTarget</c>).
/// </summary>
/// <param name="AgentId">
/// Agent to post on behalf of; <c>null</c> means this agent. It arrives as a
/// string or a number.
/// </param>
/// <param name="Channel">
/// Channel name on the target agent; <c>$app_id</c> is substituted with the
/// app's ID.
/// </param>
public sealed record InvocationPublishTarget(ulong? AgentId, string Channel);

/// <summary>
/// <c>dv_proc_config</c> — pydoover <c>ProcessorConfig</c> with its element
/// defaults.
/// <para>
/// Only the <em>consumption</em> side is ported here; declarative authoring of
/// processor config schemas (<c>SubscriptionConfig</c> / <c>ScheduleConfig</c> /
/// <c>IngestionEndpointConfig</c> / <c>ExtendedPermissionsConfig</c>) belongs to
/// the config module and is not in scope yet.
/// </para>
/// </summary>
public sealed class ProcConfig
{
    /// <summary>
    /// Root log level after setup (default <c>INFO</c>). Divergence: this
    /// library does not yet re-apply the level to the logger factory.
    /// </summary>
    public string LogLevel { get; init; } = "INFO";

    /// <summary>Per-logger level overrides. Parsed, not yet applied.</summary>
    public JsonObject LogOverrides { get; init; } = new();

    /// <summary>
    /// Agents/channels to fan the invocation summary out to. An empty list
    /// disables summaries; a missing key gives the pydoover default single
    /// target <c>{"agent_id": null, "channel": "dv-proc-inv-$app_id"}</c>.
    /// </summary>
    public IReadOnlyList<InvocationPublishTarget> InvocationTargets { get; init; } =
        [new InvocationPublishTarget(null, "dv-proc-inv-$app_id")];

    /// <summary>
    /// Stream logs to a channel during the invocation (unimplemented; the flag is
    /// parsed so configs round-trip).
    /// </summary>
    public bool LiveLogs { get; init; }

    /// <summary>
    /// Parse <c>deployment_config["dv_proc_config"]</c>; a missing, null or
    /// malformed value falls back to the defaults (pydoover <c>load_data</c>).
    /// </summary>
    public static ProcConfig FromJson(JsonNode? value, ILogger? logger = null)
    {
        if (value is not JsonObject config)
        {
            return new ProcConfig();
        }

        try
        {
            var parsed = new ProcConfig
            {
                LogLevel = JsonUtil.GetString(config, "log_level") ?? "INFO",
                LogOverrides = JsonUtil.Get(config, "log_overrides") is JsonObject overrides
                    ? (JsonObject)JsonUtil.Clone(overrides)!
                    : new JsonObject(),
                LiveLogs = JsonUtil.AsBool(JsonUtil.Get(config, "live_logs")) ?? false,
                InvocationTargets = ParseTargets(config),
            };
            return parsed;
        }
        catch (Exception e) when (e is DooverException or InvalidCastException)
        {
            (logger ?? DooverLog.For<ProcConfig>()).LogWarning(
                "invalid dv_proc_config, using defaults: {Error}", e.Message);
            return new ProcConfig();
        }
    }

    private static IReadOnlyList<InvocationPublishTarget> ParseTargets(JsonObject config)
    {
        if (JsonUtil.Get(config, "inv_targets") is not JsonArray targets)
        {
            return [new InvocationPublishTarget(null, "dv-proc-inv-$app_id")];
        }

        return targets
            .Select(target => new InvocationPublishTarget(
                JsonUtil.AsId(JsonUtil.Get(target, "agent_id")),
                JsonUtil.GetString(target, "channel")
                ?? throw new InvalidPayloadException("inv_target missing channel")))
            .ToList();
    }
}
