using System.Diagnostics;
using System.Text.Json.Nodes;
using Doover.Api;
using Doover.Models;
using Doover.Tags;
using Doover.Utils;
using Microsoft.Extensions.Logging;

namespace Doover.Processor;

/// <summary>
/// Lambda invocation metadata surfaced in the summary (<c>requestId</c>,
/// <c>function_name</c>, <c>function_version</c>) — pydoover captures these from
/// the Lambda context in <c>handler.run_app</c>.
/// </summary>
public sealed class LambdaMeta
{
    public string? RequestId { get; set; }

    public string? FunctionName { get; set; }

    public string? FunctionVersion { get; set; }
}

/// <summary>Options for driving one invocation (tests, local dev, Lambda).</summary>
public sealed class ProcessorOptions
{
    /// <summary>
    /// Data API base URL; defaults to <c>$DOOVER_DATA_ENDPOINT</c> or the
    /// production endpoint.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>Reuse an existing HTTP connection pool.</summary>
    public HttpClient? HttpClient { get; set; }

    /// <summary>Invocation metadata for the summary.</summary>
    public LambdaMeta Lambda { get; set; } = new();
}

/// <summary>
/// The processor entry points — the port of pydoover
/// <c>pydoover/processor/handler.py</c> plus its invocation pipeline.
/// <para>
/// Event unwrapping matches <c>handler.run_app</c>: an <c>aws:sns</c> record
/// carries the invocation JSON in <c>Records[0].Sns.Message</c> (with the
/// subscription ARN as the subscription ID); anything without
/// <c>Records[0].EventSource</c> passes through as-is (EventBridge schedules,
/// direct invokes); any other <c>EventSource</c> is an error.
/// </para>
/// <para>
/// The Lambda bootstrap itself lives in the separate <c>Doover.Lambda</c>
/// package, so a processor's core logic — and this host — carry no AWS
/// dependency and stay testable without one.
/// </para>
/// </summary>
public static class ProcessorHost
{
    /// <summary>
    /// Run one invocation: unwrap the event, drive the full pipeline against the
    /// data API, and return the invocation-summary body.
    /// </summary>
    public static async Task<JsonNode> HandleEventAsync<TProcessor>(
        JsonNode? rawEvent,
        ProcessorOptions? options = null,
        CancellationToken cancellationToken = default)
        where TProcessor : DooverProcessor, new()
    {
        options ??= new ProcessorOptions();
        var (data, subscriptionId) = UnwrapEvent(rawEvent);

        var baseUrl = options.BaseUrl
            ?? (Environment.GetEnvironmentVariable(DataClient.DataEndpointVariable) is { Length: > 0 } fromEnv
                ? fromEnv
                : DataClient.DefaultDataEndpoint);

        using var api = new DataClient(baseUrl, options.HttpClient);
        var processor = new TProcessor();
        return await RunInvocationAsync(
            processor, data, subscriptionId, api, options.Lambda, cancellationToken);
    }

    /// <summary>
    /// pydoover <c>handler.run_app</c> event routing: SNS unwrap versus raw
    /// pass-through.
    /// </summary>
    public static (JsonNode? Event, string? SubscriptionId) UnwrapEvent(JsonNode? rawEvent)
    {
        var records = JsonUtil.Get(rawEvent, "Records") as JsonArray;
        var first = records is { Count: > 0 } ? records[0] : null;
        var source = JsonUtil.GetString(first, "EventSource");

        switch (source)
        {
            case "aws:sns":
            {
                var message = JsonUtil.GetString(JsonUtil.Get(first, "Sns"), "Message")
                    ?? throw new InvalidPayloadException("SNS record missing Sns.Message");
                return (JsonUtil.Parse(message), JsonUtil.GetString(first, "EventSubscriptionArn"));
            }

            case null:
                // No Records[0].EventSource: a raw pass-through (schedules, direct).
                return (rawEvent, null);

            default:
                throw new DooverException(
                    "Unknown event. Must originate from SNS or EventBridge Schedules");
        }
    }

    /// <summary>
    /// Mutable per-invocation bookkeeping that feeds the summary (the fields
    /// pydoover keeps on <c>self</c>).
    /// </summary>
    private sealed class InvocationState
    {
        internal string? SubscriptionId { get; set; }

        internal string? ScheduleId { get; set; }

        internal string? IngestionId { get; set; }

        internal string? EventType { get; set; }

        internal ulong? AgentId { get; set; }

        internal string? AppKey { get; set; }

        internal string? AppId { get; set; }

        internal ProcConfig ProcConfig { get; set; } = new();
    }

    /// <summary>How a dispatch ended when it didn't succeed.</summary>
    private sealed record DispatchEnd(SkipReason? Skipped, string? ErrorType, string? Message);

    /// <summary>
    /// Run one invocation end to end and return the invocation-summary body
    /// (which is also what gets published to the targets). This is pydoover
    /// <c>_handle_event</c>: dispatch, then always publish the summary and close,
    /// whatever happened.
    /// </summary>
    private static async Task<JsonNode> RunInvocationAsync(
        DooverProcessor processor,
        JsonNode? rawEvent,
        string? subscriptionId,
        DataClient api,
        LambdaMeta lambda,
        CancellationToken cancellationToken)
    {
        var logger = DooverLog.For(processor.GetType().Name);
        var startedAtMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var started = Stopwatch.GetTimestamp();

        var state = new InvocationState
        {
            SubscriptionId = subscriptionId,
            EventType = JsonUtil.GetString(rawEvent, "op"),
        };

        logger.LogInformation("initialising processor task (op={Op})", state.EventType);
        var outcome = await DispatchInvocationAsync(
            processor, rawEvent, api, state, logger, cancellationToken);

        string status;
        SkipReason? skipReason = null;
        JsonNode? error = null;

        if (outcome is null)
        {
            status = "success";
        }
        else if (outcome.Skipped is { } reason)
        {
            status = "skipped";
            skipReason = reason;
        }
        else
        {
            status = "error";
            logger.LogError("unhandled error in invocation: {Message}", outcome.Message);
            error = new JsonObject
            {
                ["type"] = outcome.ErrorType,
                ["message"] = outcome.Message,
            };
        }

        var durationMs = (ulong)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        logger.LogInformation(
            "finished invocation: status={Status} duration={Duration}ms", status, durationMs);

        // Field names and order match pydoover: note the one camelCase key
        // (`requestId`), and agent_id stringified because Doover IDs are 64-bit
        // and JS truncates above 2^53.
        var body = new JsonObject
        {
            ["app_key"] = state.AppKey,
            ["app_id"] = state.AppId,
            ["agent_id"] = state.AgentId?.ToString(),
            ["event_type"] = state.EventType,
            ["subscription_id"] = state.SubscriptionId,
            ["schedule_id"] = state.ScheduleId,
            ["ingestion_id"] = state.IngestionId,
            ["started_at"] = startedAtMs,
            ["duration_ms"] = durationMs,
            ["status"] = status,
            ["skip_reason"] = skipReason?.Wire(),
            ["error"] = error,
            ["requestId"] = lambda.RequestId,
            ["function_name"] = lambda.FunctionName,
            ["function_version"] = lambda.FunctionVersion,
        };

        await PublishInvocationSummaryAsync(api, state, body, logger, cancellationToken);
        return body;
    }

    /// <summary>
    /// pydoover <c>_publish_invocation_summary</c>. Errors are logged per target;
    /// a missing app id (setup never ran, or the deployment config lacks
    /// <c>APP_ID</c>) skips publishing — pydoover's
    /// <c>str.replace(…, None)</c> raises there and the exception is swallowed by
    /// the caller.
    /// </summary>
    private static async Task PublishInvocationSummaryAsync(
        DataClient api,
        InvocationState state,
        JsonNode body,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (state.ProcConfig.InvocationTargets.Count == 0)
        {
            return;
        }

        if (state.AppId is not { } appId)
        {
            logger.LogError("failed to publish invocation summary: app_id is not set");
            return;
        }

        foreach (var target in state.ProcConfig.InvocationTargets)
        {
            var channel = target.Channel.Replace("$app_id", appId);
            try
            {
                await api.CreateMessageHttpAsync(
                    channel, body, null, target.AgentId, cancellationToken);
            }
            catch (Exception e) when (e is DooverException)
            {
                logger.LogError(
                    "failed to post invocation summary to {AgentId}/{Channel}: {Error}",
                    target.AgentId,
                    channel,
                    e.Message);
            }
        }
    }

    /// <summary>
    /// pydoover <c>_dispatch_invocation</c> — the pipeline body. <c>null</c> means
    /// success; a skip or error comes back as a <see cref="DispatchEnd"/>.
    /// </summary>
    private static async Task<DispatchEnd?> DispatchInvocationAsync(
        DooverProcessor processor,
        JsonNode? rawEvent,
        DataClient api,
        InvocationState state,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            var d = JsonUtil.Get(rawEvent, "d") ?? new JsonObject();
            state.ScheduleId = ProcessorEventDecoder.IdString(JsonUtil.Get(d, "schedule_id"));
            state.IngestionId = ProcessorEventDecoder.IdString(JsonUtil.Get(d, "ingestion_id"));

            // The org ID should be set in both schedules and subscriptions; the
            // upgrade payload may correct it later.
            var eventOrganisationId = JsonUtil.AsId(JsonUtil.Get(d, "organisation_id"));

            // The initial token: temporary (subscription) or long-lived
            // (schedule); either way it can only access the info endpoint.
            var initialToken = JsonUtil.GetString(rawEvent, "token");
            if (initialToken is null)
            {
                return new DispatchEnd(null, "RuntimeError", "Initial token has not been set.");
            }

            // Can be set during testing; normally it is signed into the JWT.
            state.AgentId = JsonUtil.AsId(JsonUtil.Get(rawEvent, "agent_id"));

            var op = state.EventType ?? string.Empty;
            var payload = ProcessorEventDecoder.Decode(processor, op, d);
            if (payload is null)
            {
                logger.LogInformation("unknown event type '{Op}'; skipping (no handler)", op);
                return new DispatchEnd(SkipReason.NoHandler, null, null);
            }

            // A deployment runs the full pipeline even without an override
            // (matching pydoover); everything else is skipped before any API call.
            var isDeployment = payload is DeploymentEvent;
            if (!isDeployment && !processor.HasHandlerFor(payload))
            {
                logger.LogInformation("skipping {Op} event as no overridden handler found", op);
                return new DispatchEnd(SkipReason.NoHandler, null, null);
            }

            // Anti-recursion: remember the channel that triggered us.
            api.InvokingChannel = payload.InvokingChannel;

            if (!await processor.PreHookFilterAsync(payload, cancellationToken))
            {
                logger.LogInformation("pre-hook filter rejected event");
                return new DispatchEnd(SkipReason.PreHookFilter, null, null);
            }

            // Token upgrade plus context construction (pydoover `_setup`).
            var setupStarted = Stopwatch.GetTimestamp();
            var context = await SetupContextAsync(
                d, api, state, initialToken, eventOrganisationId, cancellationToken);
            logger.LogInformation("setup took {Elapsed}", Stopwatch.GetElapsedTime(setupStarted));

            // Reject events this app itself published to tag_values (the classic
            // processor infinite loop).
            if (IsTagValuesSelfLoop(payload, context.AppKey))
            {
                logger.LogInformation(
                    "rejecting event publishing to tag_values within this app key");
                return new DispatchEnd(SkipReason.TagValuesSelfLoop, null, null);
            }

            try
            {
                await processor.SetupAsync(context, cancellationToken);
            }
            catch (Exception e)
            {
                logger.LogError("error attempting to setup processor: {Error}", e.Message);
            }

            if (!await processor.PostSetupFilterAsync(context, payload, cancellationToken))
            {
                logger.LogInformation("post-setup filter rejected event");
                return new DispatchEnd(SkipReason.PostSetupFilter, null, null);
            }

            // pydoover publishes the UI schema to ui_state here on deployment (for
            // non-static UIs) and pumps its ui_manager/rpc event hooks. This
            // library has no declarative processor UI yet — publish manually from
            // the deployment handler via ProcessorContext.PublishUiSchemaAsync.

            // The handler. User errors are logged and the invocation still counts
            // as a success (pydoover wraps the call and keeps going).
            var handlerStarted = Stopwatch.GetTimestamp();
            try
            {
                await processor.DispatchAsync(context, payload, cancellationToken);
            }
            catch (Exception e)
            {
                logger.LogError("error attempting to process event: {Error}", e.Message);
            }

            logger.LogInformation(
                "processing event took {Elapsed}", Stopwatch.GetElapsedTime(handlerStarted));

            // The single tag flush per invocation; a failure here is an invocation
            // error (pydoover awaits it outside any try block).
            await context.Tags.CommitTagsAsync(cancellationToken: cancellationToken);

            try
            {
                await processor.CloseAsync(context, cancellationToken);
            }
            catch (Exception e)
            {
                logger.LogError("error attempting to close processor: {Error}", e.Message);
            }

            return null;
        }
        catch (Exception e)
        {
            return new DispatchEnd(null, DooverException.TypeNameOf(e), e.Message);
        }
    }

    /// <summary>
    /// pydoover <c>Application._setup</c>: install the initial JWT, resolve the
    /// subscription info (an inline <c>d.upgrade</c> beats the info endpoints),
    /// upgrade the token, and build the context with the seeded channels.
    /// </summary>
    private static async Task<ProcessorContext> SetupContextAsync(
        JsonNode? d,
        DataClient api,
        InvocationState state,
        string initialToken,
        ulong? eventOrganisationId,
        CancellationToken cancellationToken)
    {
        api.Token = initialToken;

        // Always prioritise the inline upgrade payload; otherwise ask the info
        // endpoint that matches the invocation source.
        var upgrade = JsonUtil.Get(d, "upgrade");
        SubscriptionInfo info;
        if (upgrade is not null)
        {
            info = SubscriptionInfo.FromJson(upgrade);
        }
        else if (state.SubscriptionId is { } subscriptionId)
        {
            info = await api.FetchSubscriptionInfoAsync(subscriptionId, cancellationToken);
        }
        else if (state.ScheduleId is { } scheduleId)
        {
            info = await api.FetchScheduleInfoAsync(scheduleId, cancellationToken);
        }
        else
        {
            // Ingestion events are invoked directly with the upgrade payload
            // pre-loaded; reaching here without one is an error.
            throw new DooverException("No subscription or schedule ID provided.");
        }

        state.AgentId = info.AgentId;
        state.AppKey = info.AppKey;

        api.AgentId = info.AgentId;
        api.Token = info.Token;
        api.AppKey = info.AppKey;

        // The upgrade payload's org should match the event's, but if they
        // disagree the upgrade is the source of truth.
        var organisationId = info.OrganisationId ?? eventOrganisationId;
        if (organisationId is { } organisation)
        {
            api.OrganisationId = organisation.ToString();
        }

        var tags = new ProcessorTags(info.AppKey, api, info.AgentId, info.TagValues, true);

        // Connection config/status aren't valid for org processors, and fresh
        // devices won't have them either.
        var connectionConfig = JsonUtil.Get(info.ConnectionData, "config") ?? new JsonObject();
        var connectionStatus = JsonUtil.Get(info.ConnectionData, "status") ?? new JsonObject();

        var deploymentConfig = info.DeploymentConfig;
        var displayName = JsonUtil.GetString(deploymentConfig, "APP_DISPLAY_NAME");
        var appId = JsonUtil.GetString(deploymentConfig, "APP_ID");
        var procConfig = ProcConfig.FromJson(JsonUtil.Get(deploymentConfig, "dv_proc_config"));

        state.AppId = appId;
        state.ProcConfig = procConfig;

        return new ProcessorContext(
            api,
            tags,
            info.AgentId,
            info.AppKey,
            appId,
            organisationId,
            displayName,
            deploymentConfig,
            procConfig,
            JsonUtil.Clone(connectionConfig),
            JsonUtil.Clone(connectionStatus));
    }

    /// <summary>
    /// The <c>tag_values</c> self-loop guard: an event caused by <em>this app's</em>
    /// own tag write must not re-trigger it.
    /// </summary>
    private static bool IsTagValuesSelfLoop(ProcessorEvent payload, string appKey) => payload switch
    {
        AggregateUpdateEvent e =>
            e.Channel.Name == TagsRuntime.TagChannelName
            && e.RequestData is JsonObject request && request.ContainsKey(appKey),
        MessageCreateEvent e =>
            e.Channel.Name == TagsRuntime.TagChannelName
            && e.Message.Data is JsonObject data && data.ContainsKey(appKey),
        _ => false,
    };
}
