using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Testing;

/// <summary>One recorded aggregate write.</summary>
public sealed record RecordedAggregateWrite(string Channel, JsonNode? Data, AggregateOptions Options);

/// <summary>One recorded message.</summary>
public sealed record RecordedMessage(string Channel, JsonNode? Data);

/// <summary>One recorded message update.</summary>
public sealed record RecordedMessageUpdate(
    string Channel,
    ulong MessageId,
    JsonNode? Data,
    UpdateMessageOptions Options);

/// <summary>
/// An in-memory <see cref="IChannelBackend"/> that records every call — the test
/// double for anything written against the interface (processor tags, the RPC and
/// UI managers) without a network or a fake server.
/// <para>
/// The aggregate store merge-patches writes the way the real agent and cloud both
/// do, so a test can assert on the resulting state as well as on the calls.
/// </para>
/// </summary>
public sealed class MockChannelBackend : IChannelBackend
{
    private readonly object _gate = new();
    private readonly Dictionary<string, JsonNode?> _aggregates = [];
    private readonly List<RecordedAggregateWrite> _aggregateWrites = [];
    private readonly List<RecordedMessage> _messages = [];
    private readonly List<RecordedMessageUpdate> _messageUpdates = [];
    private ulong _nextMessageId;

    /// <summary>
    /// Whether managers should treat this backend as having a live event
    /// connection. Defaults to <c>false</c>, matching the processor transport.
    /// </summary>
    public bool HasPersistentConnection { get; set; }

    /// <summary>Pre-seed a channel aggregate.</summary>
    public void SeedAggregate(string channel, JsonNode? data)
    {
        lock (_gate)
        {
            _aggregates[channel] = JsonUtil.Clone(data);
        }
    }

    /// <summary>The current aggregate for a channel, after all recorded writes.</summary>
    public JsonNode? Aggregate(string channel)
    {
        lock (_gate)
        {
            return _aggregates.TryGetValue(channel, out var data) ? JsonUtil.Clone(data) : null;
        }
    }

    /// <summary>A snapshot of the recorded aggregate writes, in order.</summary>
    public IReadOnlyList<RecordedAggregateWrite> AggregateWrites
    {
        get
        {
            lock (_gate)
            {
                return [.. _aggregateWrites];
            }
        }
    }

    /// <summary>A snapshot of the recorded messages, in order.</summary>
    public IReadOnlyList<RecordedMessage> Messages
    {
        get
        {
            lock (_gate)
            {
                return [.. _messages];
            }
        }
    }

    /// <summary>A snapshot of the recorded message updates, in order.</summary>
    public IReadOnlyList<RecordedMessageUpdate> MessageUpdates
    {
        get
        {
            lock (_gate)
            {
                return [.. _messageUpdates];
            }
        }
    }

    /// <summary>Forget everything recorded so far, keeping the seeded aggregates.</summary>
    public void ClearRecordings()
    {
        lock (_gate)
        {
            _aggregateWrites.Clear();
            _messages.Clear();
            _messageUpdates.Clear();
        }
    }

    public Task<JsonNode?> FetchChannelDataAsync(
        string channel,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Aggregate(channel));

    public Task UpdateChannelAggregateAsync(
        string channel,
        JsonNode? data,
        AggregateOptions options,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (options.ReplaceData || !_aggregates.TryGetValue(channel, out var existing))
            {
                _aggregates[channel] = JsonUtil.Clone(data);
            }
            else
            {
                _aggregates[channel] = Merge(existing, data);
            }

            _aggregateWrites.Add(new RecordedAggregateWrite(channel, JsonUtil.Clone(data), options));
        }

        return Task.CompletedTask;
    }

    public Task<ulong> CreateMessageAsync(
        string channel,
        JsonNode? data,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _messages.Add(new RecordedMessage(channel, JsonUtil.Clone(data)));
            return Task.FromResult(++_nextMessageId);
        }
    }

    public Task UpdateMessageAsync(
        string channel,
        ulong messageId,
        JsonNode? data,
        UpdateMessageOptions options,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _messageUpdates.Add(
                new RecordedMessageUpdate(channel, messageId, JsonUtil.Clone(data), options));
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Merge-patch <paramref name="diff"/> into <paramref name="baseValue"/>:
    /// objects merge recursively, anything else replaces — how the real agent and
    /// cloud both merge aggregate writes.
    /// </summary>
    private static JsonNode? Merge(JsonNode? baseValue, JsonNode? diff)
    {
        if (baseValue is not JsonObject baseObject || diff is not JsonObject diffObject)
        {
            return JsonUtil.Clone(diff);
        }

        var merged = (JsonObject)JsonUtil.Clone(baseObject)!;
        foreach (var (key, value) in diffObject)
        {
            merged[key] = merged.TryGetPropertyValue(key, out var existing)
                          && existing is JsonObject
                          && value is JsonObject
                ? Merge(existing, value)
                : JsonUtil.Clone(value);
        }

        return merged;
    }
}
