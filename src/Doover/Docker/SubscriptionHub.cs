using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Doover.Utils;
using Microsoft.Extensions.Logging;

namespace Doover.Docker;

/// <summary>A synchronous channel-event callback.</summary>
public delegate void EventCallback(ChannelEvent channelEvent);

/// <summary>
/// One event-stream task per channel, distributing events to registered
/// callbacks — the port of the subscription half of pydoover's
/// <c>DeviceAgentInterface</c> (<c>add_event_callback</c>,
/// <c>_run_channel_stream</c>, <c>stream_channel_events</c>).
/// <para>Semantics mirrored from pydoover:</para>
/// <list type="bullet">
/// <item>The first subscriber to a channel starts its stream task; later
/// subscribers share it (and, like pydoover, miss the initial
/// <c>ChannelSync</c> if they register after it fired).</item>
/// <item>On task start the aggregate cache is seeded (creating the channel with
/// an empty aggregate on 404), then a synthetic <c>ChannelSync</c> is delivered
/// so subscribers see boot state through the same path as live events. Only
/// <em>own</em> channels are created on read: a channel absent on another agent
/// stays absent, since creating it there would invent a channel on a device we
/// don't own.</item>
/// <item>The stream reconnects forever with exponential backoff (reset on a
/// successful connect, capped at 10 s — pydoover's
/// <c>time_between_connection_attempts</c>).</item>
/// <item><c>AggregateUpdate</c> events refresh the cache before dispatch.</item>
/// </list>
/// <para>
/// Callbacks are synchronous and must be cheap (push to a queue, update shared
/// state); start a task for real work.
/// </para>
/// <para>
/// Every map here is keyed by <see cref="ChannelRef.CacheKey"/>, so a channel on
/// another agent never collides with a same-named own channel (pydoover
/// <c>_channel_key</c>).
/// </para>
/// </summary>
public sealed class SubscriptionHub : IAsyncDisposable
{
    private static readonly TimeSpan MaxReconnectBackoff = TimeSpan.FromSeconds(10);

    private readonly DeviceAgentClient _client;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, ChannelState> _channels = [];
    private readonly ConcurrentDictionary<string, JsonNode?> _aggregates = new();

    public SubscriptionHub(DeviceAgentClient client, ILogger? logger = null)
    {
        _client = client;
        _logger = logger ?? DooverLog.For<SubscriptionHub>();
    }

    private sealed class ChannelState
    {
        internal List<(EventSubscriptions Events, EventCallback Callback)> Callbacks { get; } = [];

        internal Task? Task { get; set; }

        internal bool Synced { get; set; }
    }

    /// <summary>
    /// Register a callback for events on a channel, filtered by
    /// <paramref name="events"/>. Starts the channel's stream task if it isn't
    /// running yet.
    /// <para>
    /// Pass a <see cref="ChannelRef.OnAgent"/> to subscribe to another agent's
    /// channel; a bare string is this device's own, as before.
    /// </para>
    /// </summary>
    public void Subscribe(ChannelRef channel, EventSubscriptions events, EventCallback callback)
    {
        var key = channel.CacheKey;
        lock (_gate)
        {
            if (!_channels.TryGetValue(key, out var state))
            {
                state = new ChannelState();
                _channels[key] = state;
            }

            state.Callbacks.Add((events, callback));
            state.Task ??= Task.Run(() => RunChannelStreamAsync(channel), CancellationToken.None);
        }
    }

    /// <summary>The cached aggregate data for a subscribed channel, if synced.</summary>
    public JsonNode? CachedAggregate(ChannelRef channel) =>
        _aggregates.TryGetValue(channel.CacheKey, out var value) ? value : null;

    /// <summary>
    /// Fetch a channel's aggregate data — from the cache when the channel is
    /// subscribed, falling back to a gRPC call. Data only: the cache is fed by
    /// aggregate update events, which carry no attachments. For the whole
    /// aggregate, go to
    /// <see cref="DeviceAgentClient.FetchChannelAggregateAsync"/>.
    /// </summary>
    public async Task<JsonNode?> FetchChannelDataAsync(
        ChannelRef channel,
        CancellationToken cancellationToken = default)
    {
        if (_aggregates.TryGetValue(channel.CacheKey, out var cached))
        {
            return cached;
        }

        return await _client.FetchChannelDataAsync(channel, cancellationToken);
    }

    /// <summary>
    /// Whether a subscribed channel has completed its initial sync (pydoover
    /// <c>is_channel_synced</c>).
    /// </summary>
    public bool IsChannelSynced(ChannelRef channel)
    {
        lock (_gate)
        {
            return _channels.TryGetValue(channel.CacheKey, out var state)
                   && state.Callbacks.Count > 0
                   && state.Synced;
        }
    }

    /// <summary>
    /// Wait until every named channel is synced, or the timeout elapses
    /// (pydoover <c>wait_for_channels_sync</c>). Returns whether all synced.
    /// </summary>
    public async Task<bool> WaitForChannelsSyncAsync(
        IReadOnlyList<ChannelRef> channels,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            if (channels.All(IsChannelSynced))
            {
                return true;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }
    }

    /// <summary>Cancel all stream tasks (pydoover <c>close</c>).</summary>
    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        List<Task> tasks;
        lock (_gate)
        {
            tasks = _channels.Values.Select(c => c.Task).OfType<Task>().ToList();
        }

        try
        {
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception e) when (e is OperationCanceledException or TimeoutException)
        {
            // Streams are being torn down; a straggler is not worth reporting.
        }

        _shutdown.Dispose();
    }

    private async Task RunChannelStreamAsync(ChannelRef channel)
    {
        var key = channel.CacheKey;
        var token = _shutdown.Token;

        var seeded = await SeedAggregateAsync(channel, token);
        lock (_gate)
        {
            if (_channels.TryGetValue(key, out var state))
            {
                state.Synced = true;
            }
        }

        if (seeded.Seeded)
        {
            _aggregates[key] = seeded.Data;
            Dispatch(key, ChannelEvent.SynthesizeChannelSync(channel.Name, seeded.Data));
        }

        var backoff = TimeSpan.FromSeconds(1);
        while (!token.IsCancellationRequested)
        {
            try
            {
                await foreach (var channelEvent in _client.SubscribeEventsAsync(channel, null, token))
                {
                    backoff = TimeSpan.FromSeconds(1);
                    if (channelEvent.IsAggregateUpdate && channelEvent.AggregateData is { } data)
                    {
                        _aggregates[key] = JsonUtil.Clone(data);
                        lock (_gate)
                        {
                            if (_channels.TryGetValue(key, out var state))
                            {
                                state.Synced = true;
                            }
                        }
                    }

                    Dispatch(key, channelEvent);
                }

                _logger.LogDebug("event stream for '{Channel}' ended; reconnecting", channel.Name);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                _logger.LogWarning("event stream error on '{Channel}': {Error}", channel.Name, e.Message);
            }

            try
            {
                await Task.Delay(backoff, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            backoff = backoff * 2 > MaxReconnectBackoff ? MaxReconnectBackoff : backoff * 2;
        }
    }

    private async Task<(bool Seeded, JsonNode? Data)> SeedAggregateAsync(
        ChannelRef channel,
        CancellationToken cancellationToken)
    {
        try
        {
            var data = await _client.FetchChannelDataAsync(channel, cancellationToken);
            if (data is not null)
            {
                return (true, data);
            }

            // Only our own missing channels are created on read. A channel absent
            // on ANOTHER agent stays absent: creating it there would invent a
            // channel on a device we do not own, so subscribe without a seeded
            // aggregate and let the stream deliver whatever appears.
            if (channel.AgentId is { } agentId)
            {
                _logger.LogInformation(
                    "channel '{Channel}' not found on agent {AgentId}; subscribing without a "
                    + "seeded aggregate",
                    channel.Name,
                    agentId);
                return (false, null);
            }

            _logger.LogInformation(
                "channel '{Channel}' not found, creating with empty aggregate", channel.Name);
            var empty = new JsonObject();
            await _client.UpdateChannelAggregateAsync(channel, empty, null, cancellationToken);
            return (true, empty);
        }
        catch (OperationCanceledException)
        {
            return (false, null);
        }
        catch (Exception e)
        {
            _logger.LogError("failed to seed aggregate cache for '{Key}': {Error}", channel.CacheKey, e.Message);
            return (false, null);
        }
    }

    /// <summary>
    /// <paramref name="key"/> is a <see cref="ChannelRef.CacheKey"/>, not a bare
    /// channel name — the callbacks are registered under it.
    /// </summary>
    private void Dispatch(string key, ChannelEvent channelEvent)
    {
        var flag = channelEvent.SubscriptionFlag;
        if (flag == EventSubscriptions.None)
        {
            // Unknown event names are dropped, as in pydoover.
            return;
        }

        List<EventCallback> callbacks;
        lock (_gate)
        {
            callbacks = _channels.TryGetValue(key, out var state)
                ? state.Callbacks.Where(c => c.Events.HasFlag(flag)).Select(c => c.Callback).ToList()
                : [];
        }

        foreach (var callback in callbacks)
        {
            try
            {
                callback(channelEvent);
            }
            catch (Exception e)
            {
                _logger.LogError(
                    "event callback for '{Key}' threw: {Error}", key, e.Message);
            }
        }
    }
}
