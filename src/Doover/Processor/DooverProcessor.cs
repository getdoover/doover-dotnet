using System.Reflection;
using System.Text.Json.Nodes;
using Doover.Api;
using Doover.Models;
using Doover.Utils;

namespace Doover.Processor;

/// <summary>
/// Why an invocation was recorded as a deliberate no-op (pydoover
/// <c>SkipReason</c>, serialized into the invocation summary's
/// <c>skip_reason</c>).
/// </summary>
public enum SkipReason
{
    NoHandler,
    PreHookFilter,
    TagValuesSelfLoop,
    PostSetupFilter,
}

public static class SkipReasonExtensions
{
    public static string Wire(this SkipReason reason) => reason switch
    {
        SkipReason.NoHandler => "no_handler",
        SkipReason.PreHookFilter => "pre_hook_filter",
        SkipReason.TagValuesSelfLoop => "tag_values_self_loop",
        SkipReason.PostSetupFilter => "post_setup_filter",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
    };
}

/// <summary>Options for <see cref="ProcessorContext.PingConnectionAsync"/>.</summary>
public sealed class PingOptions
{
    /// <summary>
    /// When the device was last known online (milliseconds since epoch);
    /// defaults to now.
    /// </summary>
    public ulong? OnlineAtMs { get; set; }

    public ConnectionStatus ConnectionStatus { get; set; } = ConnectionStatus.PeriodicUnknown;

    /// <summary>
    /// Expected next-online deadline; when set, <c>offline_after</c> is derived
    /// from it, and written back to the connection config if it changed.
    /// </summary>
    public ulong? OfflineAtMs { get; set; }
}

/// <summary>
/// The per-invocation runtime handed to every handler: the upgraded identity
/// (<c>agent_id</c> / <c>app_key</c> / token), the HTTP
/// <see cref="Api.DataClient"/>, the <see cref="ProcessorTags"/> buffer, and the
/// pydoover <c>Application</c> helper methods.
/// </summary>
public sealed class ProcessorContext
{
    /// <summary>pydoover <c>DEFAULT_OFFLINE_AFTER</c> — 1 hour.</summary>
    public const ulong DefaultOfflineAfterSeconds = 60 * 60;

    private readonly object _gate = new();
    private JsonNode? _connectionConfig;
    private JsonNode? _connectionStatus;

    internal ProcessorContext(
        DataClient api,
        ProcessorTags tags,
        ulong agentId,
        string appKey,
        string? appId,
        ulong? organisationId,
        string? displayName,
        JsonNode? deploymentConfig,
        ProcConfig procConfig,
        JsonNode? connectionConfig,
        JsonNode? connectionStatus)
    {
        Api = api;
        Tags = tags;
        AgentId = agentId;
        AppKey = appKey;
        AppId = appId;
        OrganisationId = organisationId;
        DisplayName = displayName;
        DeploymentConfig = deploymentConfig;
        ProcConfig = procConfig;
        _connectionConfig = connectionConfig;
        _connectionStatus = connectionStatus;
    }

    /// <summary>The cloud data API client, with the upgraded token installed.</summary>
    public DataClient Api { get; }

    /// <summary>The per-invocation tag buffer (committed once by the runner).</summary>
    public ProcessorTags Tags { get; }

    public ulong AgentId { get; }

    public string AppKey { get; }

    /// <summary><c>deployment_config["APP_ID"]</c>.</summary>
    public string? AppId { get; }

    public ulong? OrganisationId { get; }

    /// <summary><c>deployment_config["APP_DISPLAY_NAME"]</c>.</summary>
    public string? DisplayName { get; }

    /// <summary>The app's full deployment config from the token upgrade.</summary>
    public JsonNode? DeploymentConfig { get; }

    /// <summary>The parsed <c>dv_proc_config</c>.</summary>
    public ProcConfig ProcConfig { get; }

    /// <summary>The current (upgraded) bearer token.</summary>
    public string? Token => Api.Token;

    /// <summary>The raw connection config from the token upgrade.</summary>
    public JsonNode? ConnectionConfig
    {
        get
        {
            lock (_gate)
            {
                return JsonUtil.Clone(_connectionConfig);
            }
        }
    }

    /// <summary>The raw connection status from the token upgrade.</summary>
    public JsonNode? ConnectionStatus
    {
        get
        {
            lock (_gate)
            {
                return JsonUtil.Clone(_connectionStatus);
            }
        }
    }

    /// <summary>pydoover <c>Application.get_tag</c>.</summary>
    public JsonNode? GetTag(string key) => Tags.GetTag(key);

    /// <summary>
    /// pydoover <c>Application.set_tag</c> — buffered; published by the runner's
    /// single end-of-invocation commit.
    /// </summary>
    public void SetTag(string key, JsonNode? value) => Tags.SetTag(key, value);

    /// <summary>Set a tag and request a logged data point at commit.</summary>
    public void SetTagLogged(string key, JsonNode? value) =>
        Tags.SetTag(key, value, new SetProcessorTagOptions { Log = true });

    /// <summary>
    /// pydoover <c>Application.fetch_channel</c> — fetch a channel, with its
    /// aggregate, on this agent by name.
    /// </summary>
    public Task<CloudChannel> FetchChannelAsync(
        string channelName,
        CancellationToken cancellationToken = default) =>
        Api.FetchChannelAsync(channelName, cancellationToken: cancellationToken);

    /// <summary>
    /// pydoover <c>Application.send_notification</c> — publish to the
    /// <c>notifications</c> channel; the cloud fans it out to matching
    /// subscriptions. Returns the created message payload.
    /// </summary>
    public Task<JsonNode> SendNotificationAsync(
        Notification notification,
        CancellationToken cancellationToken = default) =>
        Api.SendNotificationAsync(notification, null, cancellationToken);

    /// <summary>
    /// pydoover <c>Application.publish_ui_schema</c> — write a UI schema under
    /// this app's key in the <c>ui_state</c> aggregate. With
    /// <paramref name="clear"/>, the app's subtree is <em>replaced</em>
    /// (<c>replace_keys=["state.children.&lt;app_key&gt;"]</c>) rather than
    /// merged, dropping stale elements.
    /// </summary>
    public async Task PublishUiSchemaAsync(
        JsonNode? schema,
        bool clear = false,
        CancellationToken cancellationToken = default)
    {
        var data = new JsonObject
        {
            ["state"] = new JsonObject
            {
                ["children"] = new JsonObject { [AppKey] = JsonUtil.Clone(schema) },
            },
        };

        var options = new AggregateOptions();
        if (clear)
        {
            options.ReplaceKeys.Add($"state.children.{AppKey}");
        }

        await Api.UpdateChannelAggregateHttpAsync(
            "ui_state", data, options, null, cancellationToken);
    }

    /// <summary>
    /// pydoover <c>Application.ping_connection</c> — publish a
    /// <c>doover_connection</c> ping.
    /// <para>
    /// <c>offline_after</c> comes from <see cref="PingOptions.OfflineAtMs"/> when
    /// given (writing the changed value back to the connection config), else the
    /// agent's connection config, else one hour; the determination flips to
    /// offline once the online stamp is older than that.
    /// </para>
    /// </summary>
    public async Task PingConnectionAsync(
        PingOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new PingOptions();
        var now = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var onlineAt = options.OnlineAtMs ?? now;

        ulong offlineAfterSeconds;
        if (options.OfflineAtMs is { } offlineAt)
        {
            offlineAfterSeconds = (offlineAt > onlineAt ? offlineAt - onlineAt : 0) / 1000;
        }
        else
        {
            lock (_gate)
            {
                offlineAfterSeconds = JsonUtil.AsId(JsonUtil.Get(_connectionConfig, "offline_after"))
                    ?? DefaultOfflineAfterSeconds;
            }
        }

        var determination = now - Math.Min(onlineAt, now) > offlineAfterSeconds * 1000
            ? ConnectionDetermination.Offline
            : ConnectionDetermination.Online;

        // Persist a caller-supplied offline_after when it differs from the stored
        // connection config (pydoover only does this when a config already exists).
        if (options.OfflineAtMs is not null)
        {
            JsonNode? updated = null;
            lock (_gate)
            {
                var hasConfig = _connectionConfig is JsonObject { Count: > 0 };
                var stored = JsonUtil.AsId(JsonUtil.Get(_connectionConfig, "offline_after"));
                if (hasConfig && stored != offlineAfterSeconds)
                {
                    ((JsonObject)_connectionConfig!)["offline_after"] = offlineAfterSeconds;
                    updated = JsonUtil.Clone(_connectionConfig);
                }
            }

            if (updated is not null)
            {
                await Api.UpdateConnectionConfigAsync(updated, AgentId, cancellationToken);
            }
        }

        await Api.PingConnectionAtAsync(
            new PingConnectionArgs
            {
                OnlineAtMs = onlineAt,
                ConnectionStatus = options.ConnectionStatus,
                Determination = determination,
                UserAgent = $"doover-dotnet-processor,app_key={AppKey}",
                // Divergence: pydoover resolves the public IP via
                // checkip.amazonaws.com; this client sends null.
                AgentId = AgentId,
            },
            cancellationToken);
    }
}

/// <summary>
/// An event-driven Doover cloud processor (pydoover
/// <c>pydoover.processor.Application</c>).
/// <para>
/// Where a docker app runs a persistent loop against the local device agent over
/// gRPC, a processor handles exactly one event per invocation over HTTP against
/// <c>data.doover.com</c>: the invocation arrives with a minimal JWT, the runner
/// upgrades it via the subscription/schedule info endpoint (getting the full
/// token, agent id, app key and seeded channels), the handler runs, buffered tags
/// flush once, and an invocation summary is fanned out to the
/// <c>dv_proc_config.inv_targets</c> channels.
/// </para>
/// <code>
/// public sealed class MyProcessor : DooverProcessor
/// {
///     protected override async Task OnMessageCreateAsync(
///         ProcessorContext ctx, MessageCreateEvent e, CancellationToken ct)
///     {
///         var count = JsonUtil.AsLong(ctx.GetTag("count")) ?? 0;
///         ctx.SetTag("count", count + 1);
///         await ctx.SendNotificationAsync(new Notification("processed a message"), ct);
///     }
/// }
///
/// await ProcessorHost.RunLambdaAsync&lt;MyProcessor&gt;();
/// </code>
/// <para>
/// Override the handlers for the events your <c>dv_proc_config</c> subscribes to;
/// events with no override are recorded as skipped (<c>no_handler</c>) in the
/// invocation summary, before the token upgrade — just as pydoover does, since
/// C# can see which methods a subclass actually overrode.
/// </para>
/// </summary>
public abstract class DooverProcessor
{
    /// <summary>
    /// Runs after the token upgrade, before the event handler. Errors are logged
    /// and the pipeline continues (pydoover behaviour).
    /// </summary>
    protected internal virtual Task SetupAsync(ProcessorContext context, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>
    /// Runs after the event handler, before the invocation ends. Errors are
    /// logged, not fatal.
    /// </summary>
    protected internal virtual Task CloseAsync(ProcessorContext context, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    protected internal virtual Task OnMessageCreateAsync(
        ProcessorContext context,
        MessageCreateEvent messageEvent,
        CancellationToken cancellationToken) => Task.CompletedTask;

    protected internal virtual Task OnAggregateUpdateAsync(
        ProcessorContext context,
        AggregateUpdateEvent aggregateEvent,
        CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Invoked when the app is (re)deployed to an agent. Unlike other events, a
    /// deployment runs the full pipeline even without an override (matching
    /// pydoover).
    /// </summary>
    protected internal virtual Task OnDeploymentAsync(
        ProcessorContext context,
        DeploymentEvent deploymentEvent,
        CancellationToken cancellationToken) => Task.CompletedTask;

    protected internal virtual Task OnScheduleAsync(
        ProcessorContext context,
        ScheduleEvent scheduleEvent,
        CancellationToken cancellationToken) => Task.CompletedTask;

    protected internal virtual Task OnIngestionEndpointAsync(
        ProcessorContext context,
        IngestionEndpointEvent ingestionEvent,
        CancellationToken cancellationToken) => Task.CompletedTask;

    protected internal virtual Task OnManualInvokeAsync(
        ProcessorContext context,
        ManualInvokeEvent manualEvent,
        CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// An early, cheap filter run <em>before</em> the token upgrade — return
    /// <c>false</c> to reject the event
    /// (<c>skip_reason = pre_hook_filter</c>). No context is available yet.
    /// </summary>
    protected internal virtual Task<bool> PreHookFilterAsync(
        ProcessorEvent processorEvent,
        CancellationToken cancellationToken) => Task.FromResult(true);

    /// <summary>
    /// A filter run after the token upgrade and setup — return <c>false</c> to
    /// reject (<c>skip_reason = post_setup_filter</c>). Prefer
    /// <see cref="PreHookFilterAsync"/> when you don't need the API.
    /// </summary>
    protected internal virtual Task<bool> PostSetupFilterAsync(
        ProcessorContext context,
        ProcessorEvent processorEvent,
        CancellationToken cancellationToken) => Task.FromResult(true);

    /// <summary>
    /// Decode an ingestion-endpoint payload. doover-data wraps the raw request
    /// body in base64, so the default decodes base64 then parses JSON; override
    /// for e.g. C-packed structs — but still base64-decode first.
    /// </summary>
    public virtual JsonNode? ParseIngestionPayload(string payload)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(payload);
        }
        catch (FormatException e)
        {
            throw new InvalidPayloadException($"bad base64: {e.Message}");
        }

        return JsonUtil.Parse(System.Text.Encoding.UTF8.GetString(bytes));
    }

    /// <summary>
    /// Whether this processor actually overrode the handler for
    /// <paramref name="processorEvent"/>.
    /// <para>
    /// pydoover compares method identity against the base class to decide whether
    /// an event has a handler at all, and skips it as <c>no_handler</c> before
    /// making any API call. Reflection over <c>DeclaringType</c> gives the same
    /// answer here, so the skip happens at the same point in the pipeline —
    /// before the token upgrade — rather than after it.
    /// </para>
    /// </summary>
    internal bool HasHandlerFor(ProcessorEvent processorEvent)
    {
        var name = processorEvent switch
        {
            MessageCreateEvent => nameof(OnMessageCreateAsync),
            AggregateUpdateEvent => nameof(OnAggregateUpdateAsync),
            DeploymentEvent => nameof(OnDeploymentAsync),
            ScheduleEvent => nameof(OnScheduleAsync),
            IngestionEndpointEvent => nameof(OnIngestionEndpointAsync),
            ManualInvokeEvent => nameof(OnManualInvokeAsync),
            _ => null,
        };

        if (name is null)
        {
            return false;
        }

        var method = GetType().GetMethod(
            name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy);
        return method?.DeclaringType != typeof(DooverProcessor);
    }

    internal Task DispatchAsync(
        ProcessorContext context,
        ProcessorEvent processorEvent,
        CancellationToken cancellationToken) => processorEvent switch
    {
        MessageCreateEvent e => OnMessageCreateAsync(context, e, cancellationToken),
        AggregateUpdateEvent e => OnAggregateUpdateAsync(context, e, cancellationToken),
        DeploymentEvent e => OnDeploymentAsync(context, e, cancellationToken),
        ScheduleEvent e => OnScheduleAsync(context, e, cancellationToken),
        IngestionEndpointEvent e => OnIngestionEndpointAsync(context, e, cancellationToken),
        ManualInvokeEvent e => OnManualInvokeAsync(context, e, cancellationToken),
        _ => Task.CompletedTask,
    };
}
