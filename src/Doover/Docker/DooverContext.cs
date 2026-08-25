using System.Text.Json.Nodes;
using Doover.Config;
using Doover.Models;
using Doover.Rpc;
using Doover.Tags;
using Doover.Ui;
using Doover.Utils;
using Microsoft.Extensions.Logging;

namespace Doover.Docker;

/// <summary>
/// Identity handed to the app by the deployment config (pydoover sets
/// <c>device_agent.agent_id</c> and <c>app_display_name</c> on every config
/// update).
/// </summary>
internal sealed class AppMeta
{
    internal JsonNode? AgentId { get; set; }

    internal string AppDisplayName { get; set; } = string.Empty;
}

/// <summary>The runtime handles handed to every application callback.</summary>
public sealed class DooverContext
{
    private readonly object _gate = new();
    private readonly AppMeta _meta = new();
    private readonly ILogger _logger;
    private readonly Action<ChannelEvent> _publishAppEvent;
    private DeploymentConfig _config = new();

    internal DooverContext(
        DeviceAgentClient client,
        SubscriptionHub hub,
        string appKey,
        TagsRuntime tags,
        RpcManager rpc,
        UiRuntime ui,
        Action<ChannelEvent> publishAppEvent,
        ILogger logger)
    {
        Client = client;
        Hub = hub;
        AppKey = appKey;
        Tags = tags;
        Rpc = rpc;
        Ui = ui;
        _publishAppEvent = publishAppEvent;
        _logger = logger;
    }

    /// <summary>The device-agent client, for anything the context doesn't wrap.</summary>
    public DeviceAgentClient Client { get; }

    /// <summary>The subscription hub, for direct channel-stream access.</summary>
    public SubscriptionHub Hub { get; }

    public string AppKey { get; }

    /// <summary>
    /// The tags runtime: buffered reads/writes, log points, subscriptions, and
    /// observation state.
    /// </summary>
    public TagsRuntime Tags { get; }

    /// <summary>
    /// The RPC manager (pydoover <c>self.rpc</c>): calls, fire-and-forget, and
    /// runtime handler registration over <c>dv-rpc</c> or any other channel.
    /// </summary>
    public RpcManager Rpc { get; }

    /// <summary>
    /// The UI runtime: cached <c>ui_cmds</c> values and interaction write-back.
    /// </summary>
    public UiRuntime Ui { get; }

    /// <summary>
    /// A snapshot of the current raw config. The config can be re-injected live
    /// when the <c>deployment_config</c> channel changes, so this returns the
    /// current instance rather than a long-lived reference.
    /// </summary>
    public DeploymentConfig Config
    {
        get
        {
            lock (_gate)
            {
                return _config;
            }
        }
    }

    /// <summary>The agent id from the deployment config (<c>AGENT_ID</c>), if known.</summary>
    public JsonNode? AgentId
    {
        get
        {
            lock (_gate)
            {
                return JsonUtil.Clone(_meta.AgentId);
            }
        }
    }

    /// <summary>
    /// The app's display name from the deployment config
    /// (<c>APP_DISPLAY_NAME</c>), if known.
    /// </summary>
    public string AppDisplayName
    {
        get
        {
            lock (_gate)
            {
                return _meta.AppDisplayName;
            }
        }
    }

    /// <summary>Whether the last request to the device agent succeeded.</summary>
    public bool IsDdaAvailable => Client.Status.IsAvailable;

    /// <summary>Whether the device agent currently reports cloud sync.</summary>
    public bool IsDdaOnline => Client.Status.IsOnline;

    /// <summary>Whether the device agent has been online at least once.</summary>
    public bool HasDdaBeenOnline => Client.Status.HasBeenOnline;

    /// <summary>
    /// Subscribe the app to events on a channel; they are delivered to the
    /// application's event callbacks between loop iterations (pydoover
    /// <c>add_event_callback</c>).
    /// <para>
    /// Pass a <see cref="ChannelRef.OnAgent"/> to subscribe to a channel owned by
    /// another agent — this device's token needs a grant on it.
    /// </para>
    /// </summary>
    public void Subscribe(ChannelRef channel, EventSubscriptions events = EventSubscriptions.All) =>
        Hub.Subscribe(channel, events, channelEvent => _publishAppEvent(channelEvent));

    /// <summary>
    /// Fetch a channel's aggregate data — served from the subscription cache when
    /// the channel is subscribed, else a gRPC round-trip.
    /// </summary>
    public Task<JsonNode?> FetchChannelDataAsync(
        ChannelRef channel,
        CancellationToken cancellationToken = default) =>
        Hub.FetchChannelDataAsync(channel, cancellationToken);

    /// <summary>Wait for subscribed channels to complete their initial sync.</summary>
    public Task<bool> WaitForChannelsSyncAsync(
        IReadOnlyList<ChannelRef> channels,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        Hub.WaitForChannelsSyncAsync(channels, timeout, cancellationToken);

    /// <summary>
    /// Issue a UI command as if a user had — pydoover's
    /// <c>UICommandsManager.call</c>, which is just an RPC call with the channel
    /// defaulted to <c>ui_cmds</c>. The method is the interaction's name.
    /// </summary>
    public Task<JsonNode?> CallUiCommandAsync(
        string method,
        JsonNode? parameters = null,
        CallOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= CallOptions.On(UiRuntime.UiCmdsChannel);
        if (options.Channel == RpcProtocol.RpcChannel)
        {
            options.Channel = UiRuntime.UiCmdsChannel;
        }

        return Rpc.CallAsync(method, parameters, options, cancellationToken);
    }

    /// <summary>
    /// Send a notification via the <c>notifications</c> channel (pydoover
    /// <c>send_notification</c>); the cloud fans it out to matching
    /// subscriptions. Returns the created message id.
    /// </summary>
    public Task<ulong> SendNotificationAsync(
        Notification notification,
        CancellationToken cancellationToken = default)
    {
        // Validate before the write: the server silently replaces a payload it
        // cannot deserialise, so the mistake would otherwise surface as an
        // unreadable phone notification long after the fact.
        notification.Validate();
        return Client.CreateMessageAsync(
            Notification.Channel, notification.ToJson(), options: null, cancellationToken);
    }

    /// <summary>
    /// Whether some user currently has a tag open in live mode (pydoover
    /// <c>is_live_tag_open</c>). Tags are qualified <c>&lt;app_key&gt;.&lt;tag&gt;</c>.
    /// </summary>
    public bool IsLiveTagOpen(string tagName) => Tags.IsLiveTagOpen(tagName);

    /// <summary>
    /// Whether any user has an active claim on this agent (any <c>dv-ui-sub</c>
    /// bucket has a fresh entry) — pydoover <c>is_being_observed</c>.
    /// </summary>
    public bool IsBeingObserved => Tags.IsBeingObserved;

    /// <summary>Whether some user has this app expanded on the customer site.</summary>
    public bool IsAppOpen => Tags.IsAppOpen;

    /// <summary>Merge-write to a channel aggregate.</summary>
    public Task UpdateChannelAggregateAsync(
        ChannelRef channel,
        JsonNode? data,
        AggregateOptions? options = null,
        CancellationToken cancellationToken = default) =>
        Client.UpdateChannelAggregateAsync(channel, data, options, cancellationToken);

    public Task<ulong> CreateMessageAsync(
        ChannelRef channel,
        JsonNode? data,
        CancellationToken cancellationToken = default) =>
        Client.CreateMessageAsync(channel, data, options: null, cancellationToken);

    /// <summary>
    /// Set one tag namespaced under this app key (pydoover's <c>set_tag</c>).
    /// Buffered — the runner flushes once per loop with the max-age rule (3 s
    /// while the app is open, 15 min otherwise). Use <see cref="Tags"/> for
    /// flush / log / only-if-changed control.
    /// </summary>
    public Task SetTagAsync(string name, JsonNode? value, CancellationToken cancellationToken = default) =>
        Tags.SetTagAsync(AppKey, name, value, options: null, cancellationToken);

    /// <summary>Set many tags at once (buffered, like <see cref="SetTagAsync"/>).</summary>
    public Task SetTagsAsync(
        IEnumerable<KeyValuePair<string, JsonNode?>> tags,
        CancellationToken cancellationToken = default)
    {
        var inner = new JsonObject();
        foreach (var (key, value) in tags)
        {
            inner[key] = JsonUtil.Clone(value);
        }

        JsonNode nested = AppKey.Length == 0 ? inner : new JsonObject { [AppKey] = inner };
        return Tags.SetNestedTagsAsync(nested, options: null, cancellationToken);
    }

    /// <summary>
    /// Read a tag (cached channel state overlaid with pending writes),
    /// namespaced under this app key.
    /// </summary>
    public JsonNode? GetTag(string name) => Tags.GetTag(AppKey, name);

    /// <summary>
    /// Read a single tag published by <strong>another</strong> app by its app key
    /// — the imperative cross-app read (pydoover
    /// <c>get_tag(tag_key, app_key=…)</c>). Served from the local
    /// <c>tag_values</c> cache; the runtime subscribes to the whole channel, so
    /// remote values stay fresh.
    /// </summary>
    public JsonNode? GetRemoteTag(string appKey, string name) => Tags.GetTag(appKey, name);

    /// <summary>
    /// Resolve a <see cref="TagRef"/> config binding into a typed, read-only
    /// remote tag — the declarative cross-app tag. <c>null</c> when the operator
    /// hasn't configured the reference.
    /// </summary>
    public RemoteTag<T>? RemoteTag<T>(TagRef tagRef, JsonNode? declaredDefault = null) =>
        Doover.Tags.RemoteTag<T>.Resolve(Tags, tagRef, declaredDefault, _logger);

    /// <summary>
    /// Bind another app's entire declared tag schema to its app key, read-only —
    /// for reading a known sibling app (e.g. another instance of the same app)
    /// whose key you already have.
    /// </summary>
    public TCollection RemoteTags<TCollection>(string appKey)
        where TCollection : TagsCollection, new()
    {
        var collection = new TCollection();
        collection.AttachRemote(Tags, appKey);
        return collection;
    }

    /// <summary>
    /// Extract <c>applications.&lt;app_key&gt;</c> from a
    /// <c>deployment_config</c> aggregate and re-inject it (pydoover
    /// <c>_on_deployment_config_update</c>).
    /// </summary>
    internal void ApplyDeploymentConfig(JsonNode? fullAggregate)
    {
        var appConfig = JsonUtil.GetPath(fullAggregate, "applications", AppKey);
        if (appConfig is null)
        {
            _logger.LogWarning("application key {AppKey} not found in deployment config", AppKey);
            appConfig = new JsonObject();
        }

        lock (_gate)
        {
            _meta.AgentId = JsonUtil.Clone(JsonUtil.Get(appConfig, "AGENT_ID"));
            _meta.AppDisplayName = JsonUtil.GetString(appConfig, "APP_DISPLAY_NAME") ?? string.Empty;
            _config = new DeploymentConfig(JsonUtil.Clone(appConfig));
        }

        _logger.LogInformation("agent id set: {AgentId}", PythonJson.Dump(AgentId));
        _logger.LogInformation("deployment config updated");
    }

    internal void SetConfig(DeploymentConfig config)
    {
        lock (_gate)
        {
            _config = config;
        }
    }
}
