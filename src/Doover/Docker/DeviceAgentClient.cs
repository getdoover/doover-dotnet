using System.Text.Json.Nodes;
using Doover.Utils;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;
using Pb = Doover.Protocol.Dda;

namespace Doover.Docker;

/// <summary>
/// Connection-state flags derived from every <c>ResponseHeader</c> the agent
/// returns (pydoover <c>update_dda_status</c>).
/// </summary>
public sealed class DdaStatus
{
    private int _available;
    private int _online;
    private int _beenOnline;

    /// <summary>Whether the last request to the agent succeeded.</summary>
    public bool IsAvailable => Volatile.Read(ref _available) != 0;

    /// <summary>Whether the agent currently reports being synced with the cloud.</summary>
    public bool IsOnline => Volatile.Read(ref _online) != 0;

    /// <summary>
    /// Whether the agent has reported cloud sync at least once since this client
    /// was created.
    /// </summary>
    public bool HasBeenOnline => Volatile.Read(ref _beenOnline) != 0;

    internal void Update(Pb.ResponseHeader header, ILogger logger)
    {
        Volatile.Write(ref _available, header.Success ? 1 : 0);
        if (header.CloudSynced)
        {
            if (Interlocked.Exchange(ref _beenOnline, 1) == 0)
            {
                logger.LogInformation("device agent is online");
            }

            Volatile.Write(ref _online, 1);
        }
        else
        {
            Volatile.Write(ref _online, 0);
        }
    }
}

/// <summary>Options for <see cref="DeviceAgentClient.SubscribeEventsAsync"/>.</summary>
public sealed class SubscribeOptions
{
    /// <summary>
    /// Whether to receive messages the agent replays after a reconnect — ones
    /// created while it was offline. Defaults to <c>true</c>, matching the
    /// agent's behaviour for a subscriber that doesn't ask. Set <c>false</c> for
    /// live-only delivery, e.g. a control loop that should act on current state
    /// rather than re-run a backlog of stale commands.
    /// </summary>
    public bool ReplayMissedMessages { get; set; } = true;
}

/// <summary>Options for <see cref="DeviceAgentClient.ListChannelsAsync"/>.</summary>
public sealed class ListChannelsOptions
{
    /// <summary>
    /// Populate each channel's aggregate. Off by default: the agent can list
    /// channel names without reading any aggregate body.
    /// </summary>
    public bool IncludeAggregate { get; set; }

    /// <summary>List another agent's channels instead of this device's own.</summary>
    public ulong? AgentId { get; set; }
}

/// <summary>Options for a message write.</summary>
public sealed class MessageWriteOptions
{
    /// <summary>
    /// Unix-millisecond stamp for the message. <c>null</c> lets the agent stamp
    /// it (pydoover stamps <c>datetime.now()</c> client-side for
    /// <c>create_message</c>, and omits the field for one-shots).
    /// </summary>
    public ulong? TimestampMs { get; set; }

    /// <summary>How hard the agent should try to get this write to the cloud.</summary>
    public Qos Qos { get; set; } = Qos.Standard;
}

/// <summary>Query bounds for <see cref="DeviceAgentClient.ListMessagesAsync"/>.</summary>
public sealed class ListMessagesOptions
{
    /// <summary>Only messages with an id below this snowflake.</summary>
    public ulong? Before { get; set; }

    /// <summary>Only messages with an id above this snowflake.</summary>
    public ulong? After { get; set; }

    public uint? Limit { get; set; }

    /// <summary>Restrict the returned payloads to these top-level fields.</summary>
    public IList<string> FieldNames { get; } = new List<string>();
}

/// <summary>One channel in a <see cref="DeviceAgentClient.ListChannelsAsync"/> listing.</summary>
public sealed record ChannelInfo(string Name, JsonNode? Aggregate, ulong? AgentId);

/// <summary>The result of <see cref="DeviceAgentClient.ListChannelsAsync"/>.</summary>
/// <param name="Channels">The listed channels.</param>
/// <param name="FromCloud">
/// Whether the agent answered from the cloud. <c>false</c> means it couldn't
/// reach the cloud and listed the channels it tracks locally instead — only
/// those it has touched, so possibly a subset.
/// </param>
public sealed record ChannelList(IReadOnlyList<ChannelInfo> Channels, bool FromCloud);

/// <summary>A persisted channel message (pydoover <c>Message</c>, decoded from <c>data_json</c>).</summary>
public sealed record ChannelMessage(ulong MessageId, ulong AuthorId, string ChannelName, JsonNode? Data);

/// <summary>WebRTC TURN credentials for camera streaming (pydoover <c>TurnCredential</c>).</summary>
public sealed record TurnCredential(
    string Username,
    string Credential,
    ulong Ttl,
    ulong ExpiresAt,
    IReadOnlyList<string> Uris);

/// <summary>
/// The C# equivalent of pydoover's <c>DeviceAgentInterface</c>: a thin async
/// wrapper over the generated gRPC stub that speaks the lossless
/// <c>data_json</c> encoding, maps response headers to typed exceptions, and
/// exposes the operations a device app needs.
/// <para>
/// The underlying <see cref="GrpcChannel"/> multiplexes many concurrent requests
/// over one HTTP/2 connection, so one shared <see cref="DeviceAgentClient"/> is
/// all an app needs — unlike the pre-#108 pydoover client that opened a channel
/// per call.
/// </para>
/// </summary>
public sealed class DeviceAgentClient : IChannelBackend, IDisposable
{
    /// <summary>The default device-agent endpoint.</summary>
    public const string DefaultUri = "http://127.0.0.1:50051";

    private const int DefaultMaxMessageSize = 16 * 1024 * 1024;

    private readonly Pb.deviceAgent.deviceAgentClient _client;
    private readonly GrpcChannel? _ownedChannel;
    private readonly ILogger _logger;

    private DeviceAgentClient(
        Pb.deviceAgent.deviceAgentClient client,
        GrpcChannel? ownedChannel,
        string? appId,
        ILogger? logger)
    {
        _client = client;
        _ownedChannel = ownedChannel;
        AppId = appId;
        _logger = logger ?? DooverLog.For<DeviceAgentClient>();
    }

    /// <summary>The <c>app_id</c> stamped into every request header (the app key).</summary>
    public string? AppId { get; }

    /// <summary>
    /// Connection-state flags, updated on every response from the agent. Shared
    /// with clients derived by <see cref="WithAppId"/>.
    /// </summary>
    public DdaStatus Status { get; private init; } = new();

    /// <summary>
    /// Connect to the local device agent (default
    /// <c>http://127.0.0.1:50051</c>).
    /// <para>
    /// Note the keep-alive settings: this channel also carries the long-lived
    /// <c>ChannelEventSubscription</c> streams, which are receive-only, so pings
    /// must keep flowing with no outgoing data or a silently-dead agent would
    /// never surface to the reader and <see cref="SubscriptionHub"/>'s reconnect
    /// loop could never fire. This is what pydoover's
    /// <c>_STREAM_CHANNEL_OPTIONS</c> buys on its per-stream channels; here one
    /// setting covers both call shapes.
    /// </para>
    /// </summary>
    public static DeviceAgentClient Connect(string? uri = null, ILogger? logger = null)
    {
        var channel = GrpcChannel.ForAddress(GrpcUri.Normalise(uri ?? DefaultUri), new GrpcChannelOptions
        {
            MaxReceiveMessageSize = DefaultMaxMessageSize,
            MaxSendMessageSize = DefaultMaxMessageSize,
            HttpHandler = GrpcUri.CreateHandler(
                keepAliveInterval: TimeSpan.FromSeconds(10),
                keepAliveTimeout: TimeSpan.FromSeconds(5)),
        });
        return new DeviceAgentClient(new Pb.deviceAgent.deviceAgentClient(channel), channel, null, logger);
    }

    /// <summary>Wrap an existing gRPC channel (the caller keeps ownership).</summary>
    public static DeviceAgentClient FromChannel(ChannelBase channel, ILogger? logger = null) =>
        new(new Pb.deviceAgent.deviceAgentClient(channel), ownedChannel: null, appId: null, logger);

    /// <summary>A view of this client that stamps <paramref name="appId"/> into every request.</summary>
    public DeviceAgentClient WithAppId(string appId) =>
        new(_client, ownedChannel: null, appId, _logger) { Status = Status };

    public bool HasPersistentConnection => true;

    public void Dispose() => _ownedChannel?.Dispose();

    private Pb.RequestHeader? Header() => AppId is null ? null : new Pb.RequestHeader { AppId = AppId };

    /// <summary>
    /// Liveness echo (<c>TestComms</c>).
    /// <para>
    /// Like every other call, this updates the connection flags from the response
    /// header — pydoover routes all responses through <c>process_response</c>, and
    /// the flags are the whole point of the probe: the startup readiness loop and
    /// the CLI's <c>get_is_dda_*</c> commands make this call precisely to populate
    /// them.
    /// </para>
    /// </summary>
    public async Task<string> TestCommsAsync(string message, CancellationToken cancellationToken = default)
    {
        var response = await Call(() => _client.TestCommsAsync(
            new Pb.TestCommsRequest { Header = Header(), Message = message },
            cancellationToken: cancellationToken));
        CheckHeader(response.ResponseHeader);
        return response.Response;
    }

    /// <summary>
    /// The core state write. Merges <paramref name="data"/> into the channel
    /// aggregate (unless <see cref="AggregateOptions.ReplaceData"/>) and routes
    /// it to the cloud per the max-age / save-log rules.
    /// </summary>
    public async Task UpdateChannelAggregateAsync(
        ChannelRef channel,
        JsonNode? data,
        AggregateOptions? options = null,
        CancellationToken cancellationToken = default) =>
        // Most callers discard the echo — skip the encode.
        await UpdateAggregateCoreAsync(
            channel, data, options ?? new AggregateOptions(), returnAggregate: false, cancellationToken);

    /// <summary>
    /// As <see cref="UpdateChannelAggregateAsync"/>, but asks the agent to echo
    /// the resulting aggregate back (pydoover's <c>return_aggregate=True</c>
    /// default). <c>null</c> when the agent sends no echo.
    /// </summary>
    public Task<ChannelAggregate?> UpdateChannelAggregateReturningAsync(
        ChannelRef channel,
        JsonNode? data,
        AggregateOptions? options = null,
        CancellationToken cancellationToken = default) =>
        UpdateAggregateCoreAsync(
            channel, data, options ?? new AggregateOptions(), returnAggregate: true, cancellationToken);

    private async Task<ChannelAggregate?> UpdateAggregateCoreAsync(
        ChannelRef channel,
        JsonNode? data,
        AggregateOptions options,
        bool returnAggregate,
        CancellationToken cancellationToken)
    {
        ValidatePayload(data);
        var request = new Pb.UpdateAggregateRequest
        {
            Header = Header(),
            ChannelName = channel.Name,
            DataJson = JsonUtil.Serialize(data),
            ClearAttachments = options.ClearAttachments,
            ReplaceData = options.ReplaceData,
            MaxAgeSecs = options.MaxAgeSecs,
            SaveLog = options.SaveLog,
            // `suppress_response` is the HTTP spelling of
            // `return_aggregate=false` (pydoover maps one onto the other), so
            // honour it here too — a caller that set it does not want the echo on
            // either transport.
            ReturnAggregate = returnAggregate && !options.SuppressResponse,
        };

        if (channel.AgentId is { } agentId)
        {
            request.AgentId = agentId;
        }

        if (options.Qos.Wire() is { } qos)
        {
            request.Qos = qos;
        }

        // The device agent honours replace_keys: each named subtree is replaced
        // wholesale locally and forwarded to the cloud as `?replace=`.
        request.ReplaceKeys.AddRange(options.ReplaceKeys);

        var response = await Call(
            () => _client.UpdateAggregateAsync(request, cancellationToken: cancellationToken));
        CheckHeader(response.ResponseHeader);
        return response.Aggregate is { } aggregate ? DecodeAggregate(aggregate) : null;
    }

    /// <summary>
    /// List the agent's channels. The agent answers from the cloud when it can
    /// reach it, and from the channels it tracks locally when it can't — the
    /// returned <see cref="ChannelList.FromCloud"/> says which, since a local
    /// answer may be a subset.
    /// </summary>
    public async Task<ChannelList> ListChannelsAsync(
        ListChannelsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new ListChannelsOptions();
        var request = new Pb.ListChannelsRequest
        {
            Header = Header(),
            IncludeAggregate = options.IncludeAggregate,
        };

        if (options.AgentId is { } agentId)
        {
            request.AgentId = agentId;
        }

        var response = await Call(
            () => _client.ListChannelsAsync(request, cancellationToken: cancellationToken));
        CheckHeader(response.ResponseHeader);

        var channels = response.Channels.Select(c => new ChannelInfo(
            c.ChannelName,
            // The agent sends the aggregate as a JSON string, as it does for
            // every other payload (see DecodeAggregate).
            c.HasAggregate ? JsonUtil.TryParse(c.Aggregate) : null,
            c.HasAgentId ? c.AgentId : null)).ToList();

        return new ChannelList(channels, response.FromCloud);
    }

    /// <summary>
    /// Fetch a channel's aggregate — data, attachments and update stamp — or
    /// <c>null</c> if the channel does not exist.
    /// <para>
    /// Pass a <see cref="ChannelRef.OnAgent"/> to read another agent's channel.
    /// Note that, unlike an own channel, a missing channel on another agent is
    /// <em>not</em> created — see <see cref="SubscriptionHub"/>.
    /// </para>
    /// </summary>
    public async Task<ChannelAggregate?> FetchChannelAggregateAsync(
        ChannelRef channel,
        CancellationToken cancellationToken = default)
    {
        var request = new Pb.GetAggregateRequest { Header = Header(), ChannelName = channel.Name };
        if (channel.AgentId is { } agentId)
        {
            request.AgentId = agentId;
        }

        var response = await Call(
            () => _client.GetAggregateAsync(request, cancellationToken: cancellationToken));
        try
        {
            CheckHeader(response.ResponseHeader);
        }
        catch (NotFoundException)
        {
            return null;
        }

        return response.Aggregate is { } aggregate ? DecodeAggregate(aggregate) : null;
    }

    /// <summary>
    /// Just the payload of a channel's aggregate — the common case for callers
    /// that don't care about attachments or the update stamp.
    /// </summary>
    public async Task<JsonNode?> FetchChannelDataAsync(
        ChannelRef channel,
        CancellationToken cancellationToken = default) =>
        (await FetchChannelAggregateAsync(channel, cancellationToken))?.Data;

    /// <summary>
    /// Append a message to a channel log stamped now; returns the minted message
    /// id (pydoover stamps <c>datetime.now()</c> when no timestamp is given).
    /// </summary>
    public Task<ulong> CreateMessageAsync(
        ChannelRef channel,
        JsonNode? data,
        MessageWriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ValidatePayload(data);
        options ??= new MessageWriteOptions();
        var request = new Pb.CreateMessageRequest
        {
            Header = Header(),
            ChannelName = channel.Name,
            DataJson = JsonUtil.Serialize(data),
            // `CreateMessageRequest.timestamp` has no presence, so the client
            // always sends one — pydoover likewise defaults it to
            // `datetime.now()`.
            Timestamp = options.TimestampMs ?? (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        if (channel.AgentId is { } agentId)
        {
            request.AgentId = agentId;
        }

        if (options.Qos.Wire() is { } qos)
        {
            request.Qos = qos;
        }

        return SendCreateMessageAsync(request, cancellationToken);
    }

    private async Task<ulong> SendCreateMessageAsync(
        Pb.CreateMessageRequest request,
        CancellationToken cancellationToken)
    {
        var response = await Call(
            () => _client.CreateMessageAsync(request, cancellationToken: cancellationToken));
        CheckHeader(response.ResponseHeader);
        return response.MessageId;
    }

    /// <summary>
    /// Append a message stamped with an explicit unix-millisecond timestamp
    /// (used for backdated log points).
    /// </summary>
    public Task<ulong> CreateMessageAtAsync(
        ChannelRef channel,
        JsonNode? data,
        ulong timestampMs,
        CancellationToken cancellationToken = default) =>
        CreateMessageAsync(
            channel, data, new MessageWriteOptions { TimestampMs = timestampMs }, cancellationToken);

    /// <summary>
    /// Send an ephemeral one-shot message (WSS-only; requires cloud).
    /// <para>
    /// One-shots are fire-and-forget by nature, so <see cref="Qos.AtMostOnce"/>
    /// mostly only makes explicit what the transport already is.
    /// </para>
    /// </summary>
    public async Task SendOneShotMessageAsync(
        ChannelRef channel,
        JsonNode? data,
        MessageWriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ValidatePayload(data);
        options ??= new MessageWriteOptions();
        var request = new Pb.SendOneShotMessageRequest
        {
            Header = Header(),
            ChannelName = channel.Name,
            DataJson = JsonUtil.Serialize(data),
        };

        if (channel.AgentId is { } agentId)
        {
            request.AgentId = agentId;
        }

        if (options.Qos.Wire() is { } qos)
        {
            request.Qos = qos;
        }

        if (options.TimestampMs is { } timestamp)
        {
            request.Timestamp = timestamp;
        }

        var response = await Call(
            () => _client.SendOneShotMessageAsync(request, cancellationToken: cancellationToken));
        CheckHeader(response.ResponseHeader);
    }

    /// <summary>Fetch a single message by id (pydoover <c>fetch_message</c>).</summary>
    public async Task<ChannelMessage> FetchMessageAsync(
        ChannelRef channel,
        ulong messageId,
        CancellationToken cancellationToken = default)
    {
        var request = new Pb.GetMessageRequest
        {
            Header = Header(),
            ChannelName = channel.Name,
            MessageId = messageId,
        };

        if (channel.AgentId is { } agentId)
        {
            request.AgentId = agentId;
        }

        var response = await Call(
            () => _client.GetMessageAsync(request, cancellationToken: cancellationToken));
        CheckHeader(response.ResponseHeader);
        return response.Message is { } message
            ? DecodeMessage(message)
            : throw new NotFoundException($"message {messageId} on '{channel.Name}'");
    }

    /// <summary>List messages on a channel, bounded by snowflake ids.</summary>
    public async Task<IReadOnlyList<ChannelMessage>> ListMessagesAsync(
        ChannelRef channel,
        ListMessagesOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new ListMessagesOptions();
        var request = new Pb.GetMessagesRequest { Header = Header(), ChannelName = channel.Name };
        if (channel.AgentId is { } agentId)
        {
            request.AgentId = agentId;
        }

        if (options.Before is { } before)
        {
            request.Before = before;
        }

        if (options.After is { } after)
        {
            request.After = after;
        }

        if (options.Limit is { } limit)
        {
            request.Limit = limit;
        }

        request.FieldNames.AddRange(options.FieldNames);

        var response = await Call(
            () => _client.GetMessagesAsync(request, cancellationToken: cancellationToken));
        CheckHeader(response.ResponseHeader);
        return response.Messages.Select(DecodeMessage).ToList();
    }

    /// <summary>Update an existing message's payload (pydoover <c>update_message</c>).</summary>
    public async Task<ChannelMessage> UpdateMessageAsync(
        ChannelRef channel,
        ulong messageId,
        JsonNode? data,
        UpdateMessageOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ValidatePayload(data);
        options ??= new UpdateMessageOptions();
        var request = new Pb.UpdateMessageRequest
        {
            Header = Header(),
            ChannelName = channel.Name,
            MessageId = messageId.ToString(),
            DataJson = JsonUtil.Serialize(data),
            ClearAttachments = options.ClearAttachments,
            ReplaceData = options.ReplaceData,
        };

        if (channel.AgentId is { } agentId)
        {
            request.AgentId = agentId;
        }

        if (options.Qos.Wire() is { } qos)
        {
            request.Qos = qos;
        }

        var response = await Call(
            () => _client.UpdateMessageAsync(request, cancellationToken: cancellationToken));
        CheckHeader(response.ResponseHeader);
        return response.Message is { } message
            ? DecodeMessage(message)
            : throw new DooverException("update_message returned no message");
    }

    /// <summary>
    /// Download a message attachment (pydoover
    /// <c>fetch_message_attachment</c>). Takes and returns raw proto types, as
    /// attachments are an advanced use case.
    /// </summary>
    public async Task<Pb.File> FetchMessageAttachmentAsync(
        Pb.Attachment attachment,
        CancellationToken cancellationToken = default)
    {
        var response = await Call(() => _client.FetchAttachmentAsync(
            new Pb.FetchAttachmentRequest { Header = Header(), Attachment = attachment },
            cancellationToken: cancellationToken));
        CheckHeader(response.ResponseHeader);
        return response.File ?? throw new NotFoundException("attachment file");
    }

    /// <summary>Fetch WebRTC TURN credentials (pydoover <c>fetch_turn_token</c>).</summary>
    public async Task<TurnCredential> FetchTurnTokenAsync(
        string cameraName,
        CancellationToken cancellationToken = default)
    {
        var response = await Call(() => _client.GetTurnCredentialAsync(
            new Pb.TurnCredentialRequest { Header = Header(), CameraName = cameraName },
            cancellationToken: cancellationToken));
        CheckHeader(response.ResponseHeader);
        var credential = response.TurnCredential ?? throw new NotFoundException("turn credential");
        return new TurnCredential(
            credential.Username,
            credential.Credential,
            credential.Ttl,
            credential.ExpiresAt,
            credential.Uris.ToList());
    }

    /// <summary>
    /// Subscribe to a channel's events. The returned sequence yields typed
    /// events until the agent ends the stream (graceful shutdown, or the
    /// per-subscriber queue overflowing) or the connection drops; callers should
    /// reconnect, exactly as pydoover does.
    /// </summary>
    public async IAsyncEnumerable<ChannelEvent> SubscribeEventsAsync(
        ChannelRef channel,
        SubscribeOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation]
        CancellationToken cancellationToken = default)
    {
        options ??= new SubscribeOptions();
        var request = new Pb.ChannelEventSubscriptionRequest
        {
            Header = Header(),
            ChannelName = channel.Name,
            WireFormat = Pb.WireFormat.JsonOnly,
            ReplayMissedMessages = options.ReplayMissedMessages,
        };

        if (channel.AgentId is { } agentId)
        {
            request.AgentId = agentId;
        }

        using var call = _client.ChannelEventSubscription(request, cancellationToken: cancellationToken);
        var stream = call.ResponseStream;

        // Events carry the bare channel name, as pydoover's do — the owning
        // agent is what the subscriber asked for, not something the payload
        // restates.
        while (true)
        {
            bool moved;
            try
            {
                moved = await stream.MoveNext(cancellationToken);
            }
            catch (RpcException e) when (e.StatusCode == StatusCode.Cancelled
                                        && cancellationToken.IsCancellationRequested)
            {
                // The caller cancelled: gRPC reports that as a Cancelled status,
                // but a .NET caller awaiting a cancellable enumerable expects the
                // cancellation exception, not a transport error.
                throw new OperationCanceledException(cancellationToken);
            }
            catch (RpcException e)
            {
                throw new StatusException(e);
            }

            if (!moved)
            {
                yield break;
            }

            var response = stream.Current;
            if (response.ResponseHeader is { } header)
            {
                Status.Update(header, _logger);
                if (!header.Success)
                {
                    // pydoover raises here, tearing the stream down so the caller
                    // reconnects.
                    throw new DooverException(
                        $"subscription to '{channel.Name}' rejected: {header.ResponseMessage}");
                }
            }

            var payload = response.DataJson.Length == 0
                ? new JsonObject()
                : JsonUtil.Parse(response.DataJson);
            yield return new ChannelEvent(response.EventName, channel.Name, payload);
        }
    }

    // -- IChannelBackend ----------------------------------------------------

    Task<JsonNode?> IChannelBackend.FetchChannelDataAsync(string channel, CancellationToken cancellationToken) =>
        FetchChannelDataAsync(channel, cancellationToken);

    Task IChannelBackend.UpdateChannelAggregateAsync(
        string channel,
        JsonNode? data,
        AggregateOptions options,
        CancellationToken cancellationToken) =>
        UpdateChannelAggregateAsync(channel, data, options, cancellationToken);

    Task<ulong> IChannelBackend.CreateMessageAsync(
        string channel,
        JsonNode? data,
        CancellationToken cancellationToken) =>
        CreateMessageAsync(channel, data, options: null, cancellationToken);

    async Task IChannelBackend.UpdateMessageAsync(
        string channel,
        ulong messageId,
        JsonNode? data,
        UpdateMessageOptions options,
        CancellationToken cancellationToken) =>
        await UpdateMessageAsync(channel, messageId, data, options, cancellationToken);

    // -- plumbing -----------------------------------------------------------

    private static async Task<T> Call<T>(Func<AsyncUnaryCall<T>> call)
    {
        try
        {
            using var pending = call();
            return await pending.ResponseAsync;
        }
        catch (RpcException e)
        {
            throw new StatusException(e);
        }
    }

    /// <summary>
    /// Update the DDA status flags then map the header to a typed exception
    /// (pydoover <c>process_response</c> + <c>update_dda_status</c>).
    /// </summary>
    private void CheckHeader(Pb.ResponseHeader? header)
    {
        if (header is null)
        {
            return;
        }

        Status.Update(header, _logger);
        if (header.Success)
        {
            return;
        }

        var code = header.HasResponseCode ? header.ResponseCode : 500;
        var message = header.ResponseMessage ?? string.Empty;
        throw code == 404 ? new NotFoundException(message) : new HttpException(code, message);
    }

    private static ChannelMessage DecodeMessage(Pb.Message message) => new(
        message.MessageId,
        message.AuthorId,
        message.Channel?.Name ?? string.Empty,
        message.DataJson.Length == 0 ? null : JsonUtil.TryParse(message.DataJson));

    private static ChannelAggregate DecodeAggregate(Pb.Aggregate aggregate)
    {
        // No lossless field: the caller is on an old agent. The lossy Struct is
        // deliberately not decoded here — integers above 2^53 are already
        // corrupted in it — so the data reads as absent instead of as wrong.
        var data = aggregate.DataJson.Length > 0 ? JsonUtil.TryParse(aggregate.DataJson) : null;

        var attachments = aggregate.Attachments.Select(a => new Attachment(
            a.Filename,
            // The proto has no presence on this field, so an empty string is how
            // "unknown" arrives.
            a.ContentType.Length > 0 ? a.ContentType : null,
            (ulong)Math.Max(a.SizeBytes, 0),
            a.Url)).ToList();

        return new ChannelAggregate(
            data,
            attachments,
            aggregate.HasLastUpdated ? aggregate.LastUpdated : null);
    }

    /// <summary>
    /// pydoover <c>validate_payload</c>: the root must be an object, keys must
    /// match <c>^[a-zA-Z0-9_-]+$</c>, and values may only be
    /// object/array/string/number/bool/null.
    /// </summary>
    public static void ValidatePayload(JsonNode? data)
    {
        if (data is not JsonObject root)
        {
            throw new InvalidPayloadException("payload root must be an object");
        }

        foreach (var (key, value) in root)
        {
            RequireValidKey(key, nested: false);
            ValidateValue(value);
        }
    }

    private static void ValidateValue(JsonNode? value)
    {
        switch (value)
        {
            case null:
                return;

            case JsonArray array:
                foreach (var item in array)
                {
                    ValidateValue(item);
                }

                return;

            case JsonObject obj:
                foreach (var (key, child) in obj)
                {
                    RequireValidKey(key, nested: true);
                    ValidateValue(child);
                }

                return;

            default:
                // Scalars are all acceptable.
                return;
        }
    }

    private static void RequireValidKey(string key, bool nested)
    {
        var valid = key.Length > 0
            && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
        if (!valid)
        {
            throw new InvalidPayloadException(
                nested ? $"invalid nested key: \"{key}\"" : $"invalid key: \"{key}\"");
        }
    }
}
