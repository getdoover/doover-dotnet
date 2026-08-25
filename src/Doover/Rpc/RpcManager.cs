using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Doover.Utils;
using Microsoft.Extensions.Logging;

namespace Doover.Rpc;

/// <summary>An error returned by (or to) an RPC handler (pydoover <c>RPCError</c>).</summary>
public sealed class RpcFaultException : DooverException
{
    public RpcFaultException(string code, string message) : base($"{code}: {message}")
    {
        Code = code;
        RpcMessage = message;
    }

    public string Code { get; }

    public string RpcMessage { get; }

    public override string TypeName => "RPCError";
}

/// <summary>
/// Context handed to an RPC handler (pydoover <c>RPCContext</c>): identifies the
/// request message and lets the handler send intermediate statuses.
/// </summary>
public sealed class RpcContext
{
    private readonly IChannelBackend _backend;

    internal RpcContext(
        string method,
        string channel,
        ulong? messageId,
        ulong? requestMessageId,
        JsonNode? data,
        IChannelBackend backend)
    {
        Method = method;
        Channel = channel;
        MessageId = messageId;
        RequestMessageId = requestMessageId;
        Data = data;
        _backend = backend;
    }

    public string Method { get; }

    public string Channel { get; }

    /// <summary><c>null</c> for one-shot requests, which cannot be responded to.</summary>
    public ulong? MessageId { get; }

    /// <summary>
    /// The request message's id, set for one-shots too (unlike
    /// <see cref="MessageId"/>, which gates responding).
    /// </summary>
    public ulong? RequestMessageId { get; }

    /// <summary>
    /// The whole request message payload, backing the audit accessors below
    /// (pydoover reads these off <c>RPCContext.message.data</c>).
    /// </summary>
    public JsonNode? Data { get; }

    /// <summary>
    /// Audit info (<c>{"id", "name", "email"}</c>) of who issued the command, if
    /// any — pydoover <c>RPCContext.actor</c>.
    /// </summary>
    public JsonNode? Actor => JsonUtil.Get(Data, "actor");

    /// <summary>The audit reason supplied with this command, if any.</summary>
    public string? Reason => JsonUtil.GetString(Data, "reason");

    /// <summary>The value observed before this command was issued, if provided.</summary>
    public JsonNode? OldValue => JsonUtil.Get(Data, "old_value");

    /// <summary>
    /// Message id of the shorter-lived command this retry replaces, if any.
    /// pydoover types this as a string, so it is returned verbatim.
    /// </summary>
    public string? RetryOf => JsonUtil.GetString(Data, "retry_of");

    /// <summary>Command lifetime from its creation timestamp, if set.</summary>
    public TimeSpan? ExpiresAfter => JsonUtil.AsDouble(JsonUtil.Get(Data, "expires_after")) is { } ms
        ? TimeSpan.FromMilliseconds(Math.Max(ms, 0))
        : null;

    /// <summary>
    /// The absolute time (unix ms) this command expires, or <c>null</c> if it
    /// never does / the request has no id to date it from.
    /// </summary>
    public long? ExpiresAt =>
        RequestMessageId is { } id ? RpcProtocol.CommandExpiresAt(id, Data) : null;

    /// <summary>
    /// Whether this command's expiry has passed. Always <c>false</c> for a
    /// command with no <c>expires_after</c>.
    /// </summary>
    public bool IsExpired =>
        RequestMessageId is { } id && RpcProtocol.CommandIsExpired(id, Data);

    /// <summary>
    /// Mark the request as received but not yet complete — pydoover
    /// <c>RPCContext.acknowledge</c>, ms timestamp included.
    /// </summary>
    public Task AcknowledgeAsync(CancellationToken cancellationToken = default)
    {
        var id = MessageId
            ?? throw new DooverException("cannot acknowledge a one-shot rpc request");
        var payload = new JsonObject
        {
            ["status"] = new JsonObject
            {
                ["code"] = "acknowledged",
                ["message"] = new JsonObject { ["timestamp"] = RpcProtocol.NowUnixMs() },
            },
        };
        return _backend.UpdateMessageAsync(
            Channel, id, payload, new UpdateMessageOptions(), cancellationToken);
    }

    /// <summary>
    /// Tell the caller to expect the result in about <paramref name="seconds"/> —
    /// pydoover <c>RPCContext.defer</c> (<c>until</c>/<c>at</c> ms timestamps).
    /// </summary>
    public Task DeferAsync(double seconds, CancellationToken cancellationToken = default)
    {
        var id = MessageId ?? throw new DooverException("cannot defer a one-shot rpc request");
        var now = RpcProtocol.NowUnixMs();
        var payload = new JsonObject
        {
            ["status"] = new JsonObject
            {
                ["code"] = "deferred",
                ["message"] = new JsonObject
                {
                    ["until"] = now + (long)(seconds * 1000.0),
                    ["at"] = now,
                },
            },
        };
        return _backend.UpdateMessageAsync(
            Channel, id, payload, new UpdateMessageOptions(), cancellationToken);
    }
}

/// <summary>
/// Options for an outgoing RPC request — the keyword arguments of pydoover's
/// <c>RPCManager.call</c>.
/// <para>
/// The defaults target <see cref="RpcProtocol.RpcChannel"/> with no app key, no
/// audit metadata and the default timeout, i.e. the bare
/// <c>call(method, params)</c>.
/// </para>
/// </summary>
public sealed class CallOptions
{
    /// <summary>Channel to send the request on.</summary>
    public string Channel { get; set; } = RpcProtocol.RpcChannel;

    /// <summary>Target a specific app on the receiving agent.</summary>
    public string? AppKey { get; set; }

    /// <summary>
    /// Response deadline; <c>null</c> uses
    /// <see cref="RpcProtocol.DefaultCallTimeout"/>. Irrelevant to
    /// <see cref="RpcManager.SendAsync"/>, which never waits.
    /// </summary>
    public TimeSpan? Timeout { get; set; }

    /// <summary>Audit info (<c>{"id", "name", "email"}</c>) of who issued the command.</summary>
    public JsonNode? Actor { get; set; }

    /// <summary>An audit reason recorded alongside the command.</summary>
    public string? Reason { get; set; }

    /// <summary>
    /// The value observed before this command was issued.
    /// <para>
    /// Setting <see cref="HasOldValue"/> with a <c>null</c>
    /// <see cref="OldValue"/> sends an explicit <c>null</c>; leaving it unset
    /// omits the key — pydoover distinguishes the two with its
    /// <c>NOT_GIVEN</c> sentinel.
    /// </para>
    /// </summary>
    public JsonNode? OldValue
    {
        get => _oldValue;
        set
        {
            _oldValue = value;
            HasOldValue = true;
        }
    }

    private JsonNode? _oldValue;

    /// <summary>Whether <see cref="OldValue"/> was set at all.</summary>
    public bool HasOldValue { get; private set; }

    /// <summary>
    /// Command lifetime from its creation timestamp. A receiver refuses to act on
    /// the command once <c>create time + expires_after</c> has passed.
    /// </summary>
    public TimeSpan? ExpiresAfter { get; set; }

    /// <summary>Message id of the shorter-lived command this retry replaces.</summary>
    public string? RetryOf { get; set; }

    /// <summary>Options targeting a channel (e.g. <c>ui_cmds</c>), everything else default.</summary>
    public static CallOptions On(string channel) => new() { Channel = channel };

    /// <summary>
    /// The exact pydoover request payload, key order included: <c>type, method,
    /// request, status, response[, app_key][, actor][, reason][, old_value]
    /// [, expires_after][, retry_of]</c>.
    /// </summary>
    internal JsonObject RequestPayload(string method, JsonNode? parameters)
    {
        var data = new JsonObject
        {
            ["type"] = "rpc",
            ["method"] = method,
            ["request"] = JsonUtil.Clone(parameters) ?? new JsonObject(),
            ["status"] = new JsonObject { ["code"] = "sent" },
            ["response"] = new JsonObject(),
        };

        if (AppKey is { } appKey)
        {
            data["app_key"] = appKey;
        }

        if (Actor is { } actor)
        {
            data["actor"] = JsonUtil.Clone(actor);
        }

        if (Reason is { } reason)
        {
            data["reason"] = reason;
        }

        if (HasOldValue)
        {
            data["old_value"] = JsonUtil.Clone(OldValue);
        }

        if (ExpiresAfter is { } expiresAfter)
        {
            // pydoover puts this on the wire in milliseconds.
            data["expires_after"] = (long)expiresAfter.TotalMilliseconds;
        }

        if (RetryOf is { } retryOf)
        {
            data["retry_of"] = retryOf;
        }

        return data;
    }
}

/// <summary>The wire-level constants and helpers of the <c>dv-rpc</c> protocol.</summary>
public static class RpcProtocol
{
    /// <summary>The default RPC channel (pydoover <c>DEFAULT_CHANNEL</c> / <c>RPC_KEY</c>).</summary>
    public const string RpcChannel = "dv-rpc";

    /// <summary>Default call timeout (pydoover: 30 s).</summary>
    public static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromSeconds(30);

    internal static long NowUnixMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>
    /// The absolute expiry (unix ms) of an RPC command, or <c>null</c> if it
    /// never expires — pydoover <c>command_expires_at</c>.
    /// <para>
    /// Derived from the request message's creation time plus its
    /// <c>expires_after</c> (milliseconds). The creation time comes out of the
    /// snowflake id, exactly as pydoover's <c>Message.timestamp</c> does.
    /// </para>
    /// </summary>
    public static long? CommandExpiresAt(ulong messageId, JsonNode? data) =>
        JsonUtil.AsDouble(JsonUtil.Get(data, "expires_after")) is { } expiresAfter
            ? (long)Snowflake.UnixMillisFrom(messageId) + (long)expiresAfter
            : null;

    /// <summary>
    /// Whether an RPC command's expiry has passed — pydoover
    /// <c>command_is_expired</c>. A command with no <c>expires_after</c> never
    /// expires.
    /// </summary>
    public static bool CommandIsExpired(ulong messageId, JsonNode? data) =>
        CommandExpiresAt(messageId, data) is { } expiresAt && NowUnixMs() >= expiresAt;
}

/// <summary>
/// A registered handler: takes the context and the <c>request</c> payload, and
/// returns the <c>response</c> payload. Throwing an
/// <see cref="RpcFaultException"/> sends a typed error back to the caller.
/// </summary>
public delegate Task<JsonNode?> RpcHandler(RpcContext context, JsonNode? request);

/// <summary>
/// RPC over Doover channels — the port of <c>pydoover/rpc.py</c>.
/// <para>
/// Request/response communication between applications using channel messages as
/// the transport. A request is a message on a channel (default <c>dv-rpc</c>)
/// with the payload
/// <c>{"type": "rpc", "method": …, "request": …, "status": {"code": "sent"},
/// "response": {}}</c>; the responder updates the <em>same message</em> with a
/// final status (<c>success</c> / <c>error</c>), optionally passing through
/// intermediate <c>acknowledged</c> / <c>deferred</c> statuses. The caller
/// resolves its pending task from the <c>MessageUpdate</c> event.
/// </para>
/// <para>
/// This class is transport-agnostic: it writes through an
/// <see cref="IChannelBackend"/> and receives events via
/// <see cref="HandleEventAsync"/>, which the docker runtime wires to the
/// <see cref="Docker.SubscriptionHub"/>.
/// </para>
/// </summary>
public sealed class RpcManager
{
    private readonly IChannelBackend _backend;
    private readonly ILogger _logger;
    private readonly object _gate = new();

    /// <summary>
    /// <c>(channel, method)</c> → handler; a <c>null</c> channel matches any
    /// channel (pydoover's global handlers).
    /// </summary>
    private readonly Dictionary<(string? Channel, string Method), RpcHandler> _handlers = [];

    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly HashSet<string> _subscribed = [];

    /// <summary>
    /// Installed by the runtime; called once per newly-needed channel so the
    /// transport can route that channel's events into
    /// <see cref="HandleEventAsync"/>.
    /// </summary>
    private Action<string>? _subscriber;

    public RpcManager(IChannelBackend backend, string? appKey = null, ILogger? logger = null)
    {
        _backend = backend;
        AppKey = appKey;
        _logger = logger ?? DooverLog.For<RpcManager>();
    }

    /// <summary>Used to reject incoming requests stamped with a different app's key.</summary>
    public string? AppKey { get; }

    /// <summary>
    /// Install the channel-subscription hook (the docker runtime passes a
    /// callback that subscribes the <see cref="Docker.SubscriptionHub"/> and
    /// forwards events here). Channels already requested are re-announced to the
    /// new subscriber.
    /// </summary>
    public void SetSubscriber(Action<string> subscriber)
    {
        List<string> already;
        lock (_gate)
        {
            _subscriber = subscriber;
            already = _subscribed.ToList();
        }

        foreach (var channel in already)
        {
            subscriber(channel);
        }
    }

    /// <summary>
    /// Subscribe to RPC events on a channel (idempotent). Without a persistent
    /// connection this is a no-op, like pydoover's processor path.
    /// </summary>
    public void Subscribe(string channel)
    {
        if (!_backend.HasPersistentConnection)
        {
            return;
        }

        Action<string>? subscriber;
        lock (_gate)
        {
            if (!_subscribed.Add(channel))
            {
                return;
            }

            subscriber = _subscriber;
        }

        subscriber?.Invoke(channel);
        _logger.LogInformation("RPC subscribed to channel: {Channel}", channel);
    }

    /// <summary>
    /// Register a handler for <paramref name="method"/>, optionally restricted to
    /// a channel (<c>null</c> matches requests on any subscribed channel). A
    /// named channel is auto-subscribed, mirroring pydoover
    /// <c>register_handlers</c>.
    /// </summary>
    public void Register(string? channel, string method, RpcHandler handler)
    {
        _logger.LogInformation(
            "registering RPC handler: {Method} (channel={Channel})", method, channel ?? "*");
        lock (_gate)
        {
            _handlers[(channel, method)] = handler;
        }

        if (channel is not null)
        {
            Subscribe(channel);
        }
    }

    // -- caller side --------------------------------------------------------

    /// <summary>Make an RPC call and wait for the response (pydoover <c>RPCManager.call</c>).</summary>
    public Task<JsonNode?> CallAsync(
        string method,
        JsonNode? parameters = null,
        string channel = RpcProtocol.RpcChannel,
        string? appKey = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        CallAsync(
            method,
            parameters,
            new CallOptions { Channel = channel, AppKey = appKey, Timeout = timeout },
            cancellationToken);

    /// <summary>
    /// Make an RPC call with the full pydoover option set (audit actor/reason,
    /// <c>old_value</c>, command expiry, <c>retry_of</c>) and wait for the
    /// response.
    /// </summary>
    public async Task<JsonNode?> CallAsync(
        string method,
        JsonNode? parameters,
        CallOptions options,
        CancellationToken cancellationToken = default)
    {
        Subscribe(options.Channel);

        var data = options.RequestPayload(method, parameters);
        var messageId = await _backend.CreateMessageAsync(options.Channel, data, cancellationToken);

        var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[messageId] = completion;

        var timeout = options.Timeout ?? RpcProtocol.DefaultCallTimeout;
        try
        {
            return await completion.Task.WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            throw new DooverException(
                $"TIMEOUT: RPC call '{method}' timed out after {timeout.TotalSeconds}s");
        }
        finally
        {
            _pending.TryRemove(messageId, out _);
        }
    }

    /// <summary>
    /// Send an RPC request and return its message id <em>without</em> waiting for
    /// the response — pydoover's <c>call(..., wait_for_response=False)</c>.
    /// <para>
    /// The request is a normal one the handler still processes and replies to;
    /// this side simply never registers or awaits the reply. Use it when the
    /// caller doesn't care about the outcome and must not block on it. Unlike
    /// <see cref="FireAndForgetAsync"/> this keeps the call payload's field order
    /// and carries the audit metadata.
    /// </para>
    /// </summary>
    public Task<ulong> SendAsync(
        string method,
        JsonNode? parameters,
        CallOptions options,
        CancellationToken cancellationToken = default) =>
        // No response subscription needed — nothing is going to await one.
        _backend.CreateMessageAsync(
            options.Channel, options.RequestPayload(method, parameters), cancellationToken);

    /// <summary>
    /// Send an RPC request without waiting for a response (pydoover
    /// <c>RPCManager.fire_and_forget</c>). Note pydoover's field order differs
    /// from <c>call</c> here (<c>request</c> before <c>method</c>) — replicated
    /// verbatim.
    /// </summary>
    public static Task<ulong> FireAndForgetAsync(
        IChannelBackend backend,
        string channel,
        string method,
        JsonNode? parameters = null,
        CancellationToken cancellationToken = default)
    {
        var data = new JsonObject
        {
            ["type"] = "rpc",
            ["request"] = JsonUtil.Clone(parameters) ?? new JsonObject(),
            ["method"] = method,
            ["status"] = new JsonObject { ["code"] = "sent" },
            ["response"] = new JsonObject(),
        };
        return backend.CreateMessageAsync(channel, data, cancellationToken);
    }

    // -- event handling -----------------------------------------------------

    /// <summary>
    /// Route an incoming channel event: requests (<c>MessageCreate</c> /
    /// <c>OneShotMessage</c>) to handler dispatch, responses
    /// (<c>MessageUpdate</c>) to pending-task resolution.
    /// </summary>
    public async Task HandleEventAsync(ChannelEvent channelEvent)
    {
        if (channelEvent.IsMessageCreate || channelEvent.IsOneShot)
        {
            await HandleRequestAsync(channelEvent);
        }
        else if (channelEvent.IsMessageUpdate)
        {
            HandleResponse(channelEvent);
        }
    }

    private RpcHandler? GetHandler(string channel, string method)
    {
        lock (_gate)
        {
            return _handlers.TryGetValue((channel, method), out var scoped)
                ? scoped
                : _handlers.GetValueOrDefault((null, method));
        }
    }

    private async Task HandleRequestAsync(ChannelEvent channelEvent)
    {
        var data = channelEvent.MessageData;
        if (data is null || JsonUtil.GetString(data, "type") != "rpc")
        {
            _logger.LogDebug("skipping non-rpc event on '{Channel}'", channelEvent.Channel);
            return;
        }

        if (JsonUtil.GetString(data, "method") is not { } method)
        {
            return;
        }

        // Requests stamped for a different app are not ours.
        if (JsonUtil.GetString(data, "app_key") is { } target && AppKey != target)
        {
            _logger.LogDebug(
                "skipping RPC request for app_key='{Target}' (ours='{Ours}')", target, AppKey);
            return;
        }

        if (data is not JsonObject dataObject || !dataObject.TryGetPropertyValue("request", out var payload))
        {
            _logger.LogInformation("received malformed RPC request: {Data}", PythonJson.Dump(data));
            return;
        }

        // Drop expired commands: if the message was created longer ago than its
        // `expires_after` lifetime, it's stale and must not be acted upon
        // (pydoover drops these before dispatch, and does not reply).
        var requestMessageId = channelEvent.MessageId;
        if (requestMessageId is { } id && RpcProtocol.CommandIsExpired(id, data))
        {
            _logger.LogInformation(
                "skipping expired RPC command '{Method}' (message {Id}, expired at {ExpiresAt})",
                method,
                id,
                RpcProtocol.CommandExpiresAt(id, data));
            return;
        }

        if (GetHandler(channelEvent.Channel, method) is not { } handler)
        {
            return;
        }

        // One-shots are fire-and-forget: there is no persisted message to update
        // with a response (pydoover `can_respond`).
        var messageId = channelEvent.IsOneShot ? null : requestMessageId;
        var context = new RpcContext(
            method, channelEvent.Channel, messageId, requestMessageId, data, _backend);

        try
        {
            var response = await handler(context, payload);
            if (messageId is { } replyTo)
            {
                await SendResultAsync(channelEvent.Channel, replyTo, response);
            }
        }
        catch (Exception e)
        {
            var (code, message) = e is RpcFaultException rpc
                ? (rpc.Code, rpc.RpcMessage)
                : ("INTERNAL_ERROR", e.Message);
            _logger.LogError("error in RPC handler '{Method}': {Code}: {Message}", method, code, message);
            if (messageId is { } replyTo)
            {
                try
                {
                    await SendErrorAsync(channelEvent.Channel, replyTo, code, message);
                }
                catch (Exception sendError)
                {
                    _logger.LogError("failed to send RPC error: {Error}", sendError.Message);
                }
            }
        }
    }

    private void HandleResponse(ChannelEvent channelEvent)
    {
        var data = channelEvent.MessageData;
        if (JsonUtil.Get(data, "status") is not { } status)
        {
            _logger.LogDebug("failed to get status from RPC message; ignoring");
            return;
        }

        if (channelEvent.MessageId is not { } messageId)
        {
            return;
        }

        var code = JsonUtil.GetString(status, "code") ?? string.Empty;
        // Intermediate statuses keep the task pending (pydoover).
        if (code is "sent" or "acknowledged" or "deferred" or "pending")
        {
            return;
        }

        if (!_pending.TryRemove(messageId, out var completion))
        {
            return;
        }

        switch (code)
        {
            case "success":
                completion.TrySetResult(JsonUtil.Clone(JsonUtil.Get(data, "response")) ?? new JsonObject());
                break;

            case "error":
            {
                var error = JsonUtil.Get(status, "message");
                var (errorCode, message) = error switch
                {
                    JsonObject obj => (
                        JsonUtil.GetString(obj, "code") ?? "UNKNOWN",
                        ValueToMessage(JsonUtil.Get(obj, "message"))),
                    null => ("UNKNOWN", string.Empty),
                    _ => ("UNKNOWN", ValueToMessage(error)),
                };
                completion.TrySetException(new RpcFaultException(errorCode, message));
                break;
            }

            default:
                // An unrecognised terminal status: put the waiter back and let it
                // time out rather than resolving it with a value we invented.
                _pending.TryAdd(messageId, completion);
                break;
        }
    }

    // -- response helpers ---------------------------------------------------

    private Task SendResultAsync(string channel, ulong messageId, JsonNode? response)
    {
        var data = new JsonObject
        {
            ["status"] = new JsonObject { ["code"] = "success", ["message"] = null },
            ["response"] = JsonUtil.Clone(response) ?? new JsonObject(),
        };
        return _backend.UpdateMessageAsync(channel, messageId, data, new UpdateMessageOptions());
    }

    private Task SendErrorAsync(string channel, ulong messageId, string code, string message)
    {
        var data = new JsonObject
        {
            ["status"] = new JsonObject
            {
                ["code"] = "error",
                ["message"] = new JsonObject { ["code"] = code, ["message"] = message },
            },
            ["response"] = new JsonObject(),
        };
        return _backend.UpdateMessageAsync(channel, messageId, data, new UpdateMessageOptions());
    }

    private static string ValueToMessage(JsonNode? value) =>
        JsonUtil.AsString(value) ?? PythonJson.Dump(value);
}
