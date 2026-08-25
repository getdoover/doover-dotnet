using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Doover.Utils;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pb = Doover.Protocol.Dda;

namespace Doover.Tests;

/// <summary>An event subscription the fake received, so a test can assert what the client asked for.</summary>
internal sealed record RecordedSubscribe(string Channel, bool? ReplayMissedMessages, ulong? AgentId);

/// <param name="Qos">
/// <c>null</c> on the default path — the client must omit the field, not send 1,
/// so a request stays byte-identical to a pre-<c>qos</c> client's.
/// </param>
internal sealed record RecordedAgentAggregateWrite(
    string Channel,
    JsonNode? Data,
    float MaxAgeSecs,
    bool SaveLog,
    bool ReplaceData,
    IReadOnlyList<string> ReplaceKeys,
    bool? ReturnAggregate,
    ulong? AgentId,
    uint? Qos);

internal sealed record RecordedAgentMessage(
    string Channel,
    JsonNode? Data,
    ulong Timestamp,
    ulong? AgentId,
    uint? Qos);

internal sealed record RecordedAgentMessageUpdate(
    string Channel,
    ulong MessageId,
    JsonNode? Data,
    bool ReplaceData,
    ulong? AgentId,
    uint? Qos);

/// <summary>A message the fake holds, so a create can be read back and a query can filter.</summary>
internal sealed record StoredMessage(ulong MessageId, ulong AuthorId, string Channel, JsonNode? Data);

/// <summary>The bounds a <c>get_messages</c> call carried — absent fields stay null.</summary>
internal sealed record RecordedMessageQuery(
    string Channel,
    ulong? Before,
    ulong? After,
    uint? Limit,
    IReadOnlyList<string> FieldNames,
    ulong? AgentId);

/// <summary>
/// An in-process device agent implementing the <c>device_agent.deviceAgent</c>
/// service over real gRPC — the analogue of pydoover's
/// <c>MockDeviceAgentInterface</c>, except that it exercises the actual
/// transport, codec and header handling rather than standing in for them.
/// <para>Behaviour:</para>
/// <list type="bullet">
/// <item>aggregates live in an in-memory map (merge-patch on update, a 404
/// response header on a missing channel);</item>
/// <item>every write is recorded for assertions, keeping the
/// <c>agent_id</c>/<c>qos</c> the client actually sent — so a test can assert
/// that a default write omits both;</item>
/// <item>event-subscription streams are driven explicitly by the test rather
/// than echoing the fake's own writes back, which keeps tests
/// deterministic;</item>
/// <item>cross-agent requests are keyed exactly as the real agent keys them: no
/// <c>agent_id</c> uses the bare channel name, another agent uses
/// <c>{agent_id}:{name}</c>.</item>
/// </list>
/// </summary>
internal sealed class FakeDeviceAgent : IAsyncDisposable
{
    private readonly IHost _host;

    private FakeDeviceAgent(IHost host, AgentState state, int port)
    {
        _host = host;
        State = state;
        Uri = $"http://127.0.0.1:{port}";
    }

    internal AgentState State { get; }

    internal string Uri { get; }

    internal static async Task<FakeDeviceAgent> StartAsync()
    {
        var state = new AgentState();
        var port = FreePort();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.ListenLocalhost(port, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(state);

        var app = builder.Build();
        app.MapGrpcService<AgentService>();
        await app.StartAsync();

        return new FakeDeviceAgent(app, state, port);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync(TimeSpan.FromSeconds(2));
        _host.Dispose();
    }

    private static int FreePort()
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    /// <summary>The fake's mutable state, shared with the test.</summary>
    internal sealed class AgentState
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, JsonNode?> _aggregates = [];
        private readonly List<RecordedSubscribe> _subscribes = [];
        private readonly List<RecordedAgentAggregateWrite> _aggregateWrites = [];
        private readonly List<RecordedAgentMessage> _messages = [];
        private readonly List<RecordedAgentMessageUpdate> _messageUpdates = [];
        private readonly List<RecordedMessageQuery> _messageQueries = [];
        private readonly Dictionary<string, List<StoredMessage>> _messageLog = [];

        private readonly ConcurrentDictionary<string, List<Channel<Pb.ChannelEventSubscriptionResponse>>>
            _streams = new();

        private ulong _nextMessageId = 1000;
        private ulong? _lastMessageId;

        /// <summary>Whether the agent reports itself synced with the cloud.</summary>
        internal bool CloudSynced { get; set; } = true;

        internal void SeedAggregate(string channel, JsonNode? data)
        {
            lock (_gate)
            {
                _aggregates[channel] = JsonUtil.Clone(data);
            }
        }

        internal JsonNode? Aggregate(string key)
        {
            lock (_gate)
            {
                return _aggregates.TryGetValue(key, out var data) ? JsonUtil.Clone(data) : null;
            }
        }

        internal IReadOnlyList<RecordedSubscribe> Subscribes
        {
            get
            {
                lock (_gate)
                {
                    return [.. _subscribes];
                }
            }
        }

        internal IReadOnlyList<RecordedAgentAggregateWrite> AggregateWrites
        {
            get
            {
                lock (_gate)
                {
                    return [.. _aggregateWrites];
                }
            }
        }

        internal IReadOnlyList<RecordedAgentMessage> Messages
        {
            get
            {
                lock (_gate)
                {
                    return [.. _messages];
                }
            }
        }

        internal IReadOnlyList<RecordedAgentMessageUpdate> MessageUpdates
        {
            get
            {
                lock (_gate)
                {
                    return [.. _messageUpdates];
                }
            }
        }

        /// <summary>
        /// The channels this agent knows of, scoped the way the real agent scopes
        /// them: own channels are unprefixed keys, another agent's are
        /// <c>{agent_id}:{name}</c>.
        /// </summary>
        internal IReadOnlyList<KeyValuePair<string, JsonNode?>> ChannelsOf(ulong? agentId)
        {
            lock (_gate)
            {
                var prefix = agentId is { } id ? $"{id}:" : string.Empty;
                return _aggregates
                    .Where(pair => agentId is null
                        ? !pair.Key.Contains(':')
                        : pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                    .Select(pair => KeyValuePair.Create(
                        pair.Key[prefix.Length..], JsonUtil.Clone(pair.Value)))
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToList();
            }
        }

        internal IReadOnlyList<RecordedMessageQuery> MessageQueries
        {
            get
            {
                lock (_gate)
                {
                    return [.. _messageQueries];
                }
            }
        }

        /// <summary>Put a readable message on a channel, as history would already hold.</summary>
        internal void SeedMessage(
            string channel,
            ulong messageId,
            JsonNode? data,
            ulong authorId = 77,
            ulong? agentId = null)
        {
            lock (_gate)
            {
                var key = KeyFor(channel, agentId);
                if (!_messageLog.TryGetValue(key, out var log))
                {
                    _messageLog[key] = log = [];
                }

                log.Add(new StoredMessage(messageId, authorId, channel, JsonUtil.Clone(data)));
                log.Sort((left, right) => left.MessageId.CompareTo(right.MessageId));
            }
        }

        internal StoredMessage? Message(string key, ulong messageId)
        {
            lock (_gate)
            {
                return _messageLog.TryGetValue(key, out var log)
                    ? log.FirstOrDefault(message => message.MessageId == messageId)
                    : null;
            }
        }

        /// <summary>
        /// Ids ascending, <c>before</c>/<c>after</c> exclusive, then <c>limit</c>
        /// from the start — enough shape for a test to tell a dropped bound from
        /// an honoured one.
        /// </summary>
        internal IReadOnlyList<StoredMessage> QueryMessages(
            string key,
            ulong? before,
            ulong? after,
            uint? limit,
            IReadOnlyList<string> fieldNames)
        {
            lock (_gate)
            {
                if (!_messageLog.TryGetValue(key, out var log))
                {
                    return [];
                }

                var selected = log
                    .Where(message => before is null || message.MessageId < before)
                    .Where(message => after is null || message.MessageId > after)
                    .AsEnumerable();

                if (limit is { } max)
                {
                    selected = selected.Take((int)max);
                }

                return selected.Select(message => fieldNames.Count == 0 || message.Data is not JsonObject data
                    ? message
                    : message with
                    {
                        Data = new JsonObject(data
                            .Where(pair => fieldNames.Contains(pair.Key))
                            .Select(pair => KeyValuePair.Create(pair.Key, JsonUtil.Clone(pair.Value)))),
                    }).ToList();
            }
        }

        internal void Record(RecordedMessageQuery query)
        {
            lock (_gate)
            {
                _messageQueries.Add(query);
            }
        }

        internal string KeyFor(string channel, ulong? agentId) =>
            agentId is { } id ? $"{id}:{channel}" : channel;

        internal void RecordSubscribe(RecordedSubscribe subscribe)
        {
            lock (_gate)
            {
                _subscribes.Add(subscribe);
            }
        }

        internal void Record(RecordedAgentAggregateWrite write)
        {
            lock (_gate)
            {
                _aggregateWrites.Add(write);
            }
        }

        /// <summary>The id assigned to the most recent create, for a test that has to reply to it.</summary>
        internal ulong? LastMessageId
        {
            get
            {
                lock (_gate)
                {
                    return _lastMessageId;
                }
            }
        }

        internal ulong Record(RecordedAgentMessage message)
        {
            lock (_gate)
            {
                _messages.Add(message);
                _lastMessageId = _nextMessageId++;
                return _lastMessageId.Value;
            }
        }

        internal void Record(RecordedAgentMessageUpdate update)
        {
            lock (_gate)
            {
                _messageUpdates.Add(update);
            }
        }

        internal void ApplyAggregate(string key, JsonNode? data, bool replaceData)
        {
            lock (_gate)
            {
                if (replaceData || !_aggregates.TryGetValue(key, out var existing))
                {
                    _aggregates[key] = JsonUtil.Clone(data);
                }
                else
                {
                    _aggregates[key] = Merge(existing, data);
                }
            }
        }

        /// <summary>Register a stream for a channel; the test drives it explicitly.</summary>
        internal Channel<Pb.ChannelEventSubscriptionResponse> OpenStream(string key)
        {
            var stream = Channel.CreateUnbounded<Pb.ChannelEventSubscriptionResponse>();
            _streams.AddOrUpdate(
                key,
                _ => [stream],
                (_, existing) =>
                {
                    lock (existing)
                    {
                        existing.Add(stream);
                    }

                    return existing;
                });
            return stream;
        }

        /// <summary>
        /// Push an event to every subscriber of a channel, as the real agent's
        /// fan-out would.
        /// </summary>
        internal void PublishEvent(string channel, string eventName, JsonNode? payload, ulong? agentId = null)
        {
            var key = KeyFor(channel, agentId);
            if (!_streams.TryGetValue(key, out var streams))
            {
                return;
            }

            var response = new Pb.ChannelEventSubscriptionResponse
            {
                ResponseHeader = Header(true),
                EventName = eventName,
                DataJson = JsonUtil.Serialize(payload),
            };

            lock (streams)
            {
                foreach (var stream in streams)
                {
                    stream.Writer.TryWrite(response);
                }
            }
        }

        /// <summary>How many subscribers a channel currently has.</summary>
        internal int SubscriberCount(string channel, ulong? agentId = null) =>
            _streams.TryGetValue(KeyFor(channel, agentId), out var streams) ? streams.Count : 0;

        internal Pb.ResponseHeader Header(bool success, int? code = null, string? message = null)
        {
            var header = new Pb.ResponseHeader
            {
                Success = success,
                CloudSynced = CloudSynced,
            };

            if (code is { } responseCode)
            {
                header.ResponseCode = responseCode;
            }

            if (message is not null)
            {
                header.ResponseMessage = message;
            }

            return header;
        }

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

    /// <summary>The gRPC service implementation, backed by <see cref="AgentState"/>.</summary>
    private sealed class AgentService : Pb.deviceAgent.deviceAgentBase
    {
        private readonly AgentState _state;

        public AgentService(AgentState state)
        {
            _state = state;
        }

        public override Task<Pb.TestCommsResponse> TestComms(
            Pb.TestCommsRequest request,
            ServerCallContext context) =>
            Task.FromResult(new Pb.TestCommsResponse
            {
                ResponseHeader = _state.Header(true),
                Response = request.Message,
            });

        public override Task<Pb.GetAggregateResponse> GetAggregate(
            Pb.GetAggregateRequest request,
            ServerCallContext context)
        {
            var key = _state.KeyFor(request.ChannelName, request.HasAgentId ? request.AgentId : null);
            var data = _state.Aggregate(key);
            if (data is null)
            {
                return Task.FromResult(new Pb.GetAggregateResponse
                {
                    ResponseHeader = _state.Header(false, 404, $"channel {request.ChannelName} not found"),
                });
            }

            return Task.FromResult(new Pb.GetAggregateResponse
            {
                ResponseHeader = _state.Header(true),
                Aggregate = new Pb.Aggregate { DataJson = JsonUtil.Serialize(data) },
            });
        }

        public override Task<Pb.UpdateAggregateResponse> UpdateAggregate(
            Pb.UpdateAggregateRequest request,
            ServerCallContext context)
        {
            var agentId = request.HasAgentId ? request.AgentId : (ulong?)null;
            var key = _state.KeyFor(request.ChannelName, agentId);
            var data = JsonUtil.TryParse(request.DataJson);

            _state.Record(new RecordedAgentAggregateWrite(
                request.ChannelName,
                data,
                request.MaxAgeSecs,
                request.SaveLog,
                request.HasReplaceData && request.ReplaceData,
                request.ReplaceKeys.ToList(),
                request.HasReturnAggregate ? request.ReturnAggregate : null,
                agentId,
                request.HasQos ? request.Qos : null));

            _state.ApplyAggregate(key, data, request.HasReplaceData && request.ReplaceData);

            var response = new Pb.UpdateAggregateResponse { ResponseHeader = _state.Header(true) };
            if (request.HasReturnAggregate && request.ReturnAggregate)
            {
                response.Aggregate = new Pb.Aggregate
                {
                    DataJson = JsonUtil.Serialize(_state.Aggregate(key)),
                };
            }

            return Task.FromResult(response);
        }

        public override Task<Pb.CreateMessageResponse> CreateMessage(
            Pb.CreateMessageRequest request,
            ServerCallContext context)
        {
            var messageId = _state.Record(new RecordedAgentMessage(
                request.ChannelName,
                JsonUtil.TryParse(request.DataJson),
                request.Timestamp,
                request.HasAgentId ? request.AgentId : null,
                request.HasQos ? request.Qos : null));

            // Readable back through get_message/get_messages, as it would be on
            // the real agent.
            _state.SeedMessage(
                request.ChannelName,
                messageId,
                JsonUtil.TryParse(request.DataJson),
                authorId: 1,
                agentId: request.HasAgentId ? request.AgentId : null);

            return Task.FromResult(new Pb.CreateMessageResponse
            {
                ResponseHeader = _state.Header(true),
                MessageId = messageId,
            });
        }

        public override Task<Pb.GetMessageResponse> GetMessage(
            Pb.GetMessageRequest request,
            ServerCallContext context)
        {
            var key = _state.KeyFor(request.ChannelName, request.HasAgentId ? request.AgentId : null);
            var message = _state.Message(key, request.MessageId);
            if (message is null)
            {
                return Task.FromResult(new Pb.GetMessageResponse
                {
                    ResponseHeader = _state.Header(false, 404, $"message {request.MessageId} not found"),
                });
            }

            return Task.FromResult(new Pb.GetMessageResponse
            {
                ResponseHeader = _state.Header(true),
                Message = Encode(message),
            });
        }

        public override Task<Pb.GetMessagesResponse> GetMessages(
            Pb.GetMessagesRequest request,
            ServerCallContext context)
        {
            var agentId = request.HasAgentId ? request.AgentId : (ulong?)null;
            _state.Record(new RecordedMessageQuery(
                request.ChannelName,
                request.HasBefore ? request.Before : null,
                request.HasAfter ? request.After : null,
                request.HasLimit ? request.Limit : null,
                request.FieldNames.ToList(),
                agentId));

            var response = new Pb.GetMessagesResponse { ResponseHeader = _state.Header(true) };
            response.Messages.AddRange(_state.QueryMessages(
                _state.KeyFor(request.ChannelName, agentId),
                request.HasBefore ? request.Before : null,
                request.HasAfter ? request.After : null,
                request.HasLimit ? request.Limit : null,
                request.FieldNames).Select(Encode));
            return Task.FromResult(response);
        }

        public override Task<Pb.TurnCredentialResponse> GetTurnCredential(
            Pb.TurnCredentialRequest request,
            ServerCallContext context)
        {
            if (request.CameraName != "front_gate")
            {
                return Task.FromResult(new Pb.TurnCredentialResponse
                {
                    ResponseHeader = _state.Header(false, 404, "no such camera"),
                });
            }

            var credential = new Pb.TurnCredential
            {
                Username = "turn-user",
                Credential = "turn-secret",
                Ttl = 3600,
                ExpiresAt = 1700000000,
            };
            credential.Uris.Add("turn:turn.doover.com:3478");
            credential.Uris.Add("turns:turn.doover.com:5349");

            return Task.FromResult(new Pb.TurnCredentialResponse
            {
                ResponseHeader = _state.Header(true),
                TurnCredential = credential,
            });
        }

        /// <summary>
        /// Only <c>data_json</c> is populated: the lossy <c>Struct</c> field is
        /// what an old agent would send, and the client deliberately ignores it.
        /// </summary>
        private static Pb.Message Encode(StoredMessage message) => new()
        {
            MessageId = message.MessageId,
            AuthorId = message.AuthorId,
            Channel = new Pb.ChannelID { Name = message.Channel },
            DataJson = JsonUtil.Serialize(message.Data),
        };

        public override Task<Pb.UpdateMessageResponse> UpdateMessage(
            Pb.UpdateMessageRequest request,
            ServerCallContext context)
        {
            var messageId = ulong.Parse(request.MessageId);
            var data = JsonUtil.TryParse(request.DataJson);

            _state.Record(new RecordedAgentMessageUpdate(
                request.ChannelName,
                messageId,
                data,
                request.HasReplaceData && request.ReplaceData,
                request.HasAgentId ? request.AgentId : null,
                request.HasQos ? request.Qos : null));

            return Task.FromResult(new Pb.UpdateMessageResponse
            {
                ResponseHeader = _state.Header(true),
                Message = new Pb.Message
                {
                    MessageId = messageId,
                    Channel = new Pb.ChannelID { Name = request.ChannelName },
                    DataJson = JsonUtil.Serialize(data),
                },
            });
        }

        public override Task<Pb.SendOneShotMessageResponse> SendOneShotMessage(
            Pb.SendOneShotMessageRequest request,
            ServerCallContext context)
        {
            _state.Record(new RecordedAgentMessage(
                request.ChannelName,
                JsonUtil.TryParse(request.DataJson),
                request.HasTimestamp ? request.Timestamp : 0,
                request.HasAgentId ? request.AgentId : null,
                request.HasQos ? request.Qos : null));

            return Task.FromResult(new Pb.SendOneShotMessageResponse
            {
                ResponseHeader = _state.Header(true),
            });
        }

        public override Task<Pb.ListChannelsResponse> ListChannels(
            Pb.ListChannelsRequest request,
            ServerCallContext context)
        {
            var agentId = request.HasAgentId ? request.AgentId : (ulong?)null;
            var response = new Pb.ListChannelsResponse
            {
                ResponseHeader = _state.Header(true),
                FromCloud = _state.CloudSynced,
            };

            foreach (var (name, data) in _state.ChannelsOf(agentId))
            {
                var details = new Pb.ChannelDetails { ChannelName = name };
                if (request.IncludeAggregate)
                {
                    details.Aggregate = JsonUtil.Serialize(data);
                }

                if (agentId is { } id)
                {
                    details.AgentId = id;
                }

                response.Channels.Add(details);
            }

            return Task.FromResult(response);
        }

        public override async Task ChannelEventSubscription(
            Pb.ChannelEventSubscriptionRequest request,
            IServerStreamWriter<Pb.ChannelEventSubscriptionResponse> responseStream,
            ServerCallContext context)
        {
            var agentId = request.HasAgentId ? request.AgentId : (ulong?)null;
            _state.RecordSubscribe(new RecordedSubscribe(
                request.ChannelName,
                request.HasReplayMissedMessages ? request.ReplayMissedMessages : null,
                agentId));

            var stream = _state.OpenStream(_state.KeyFor(request.ChannelName, agentId));
            try
            {
                await foreach (var response in stream.Reader.ReadAllAsync(context.CancellationToken))
                {
                    await responseStream.WriteAsync(response);
                }
            }
            catch (OperationCanceledException)
            {
                // The client hung up; nothing to clean up beyond letting the
                // stream go out of scope.
            }
        }
    }
}
