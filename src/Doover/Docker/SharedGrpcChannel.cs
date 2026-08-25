using Doover.Protocol.Health;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;

namespace Doover.Docker;

/// <summary>
/// Shared gRPC plumbing for the hardware sidecar clients — the port of
/// pydoover's <c>GRPCInterface</c> (<c>docker/grpc_interface.py</c>).
/// <para>
/// Unary requests share one persistent channel rather than paying a TCP plus
/// HTTP/2 handshake per call. If the channel has gone stale — most commonly the
/// sidecar restarting under us — the call fails fast with <c>Unavailable</c> and
/// is retried once on a freshly built channel. Every call carries a deadline, so
/// a half-dead connection costs at most one timeout before the channel is
/// rebuilt; a wedged channel can never permanently wedge the client.
/// </para>
/// <para>
/// Used by <see cref="PlatformClient"/> and <see cref="ModbusClient"/>;
/// <see cref="DeviceAgentClient"/> keeps its own, simpler channel handling.
/// </para>
/// </summary>
public sealed class SharedGrpcChannel : IDisposable
{
    /// <summary>Per-call deadline, matching pydoover <c>GRPCInterface(timeout=7)</c>.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(7);

    /// <summary>
    /// Keepalive cadence for long-lived subscription streams, the port of
    /// pydoover's <c>GRPCInterface._STREAM_CHANNEL_OPTIONS</c>.
    /// <para>
    /// A subscription stream is one call that stays in flight for its whole life,
    /// and its read never surfaces anything when the peer silently disappears —
    /// without keepalive pings the reconnect loops around these streams can never
    /// fire, and the subscription goes permanently deaf while the process looks
    /// healthy. (Seen in the field: apps stopped receiving <c>ui_cmds</c> RPCs
    /// until their container was recreated.)
    /// </para>
    /// <para>
    /// The 60 s cadence is coupled to the server side. A strict C-core/Go server
    /// GOAWAYs no-data pings more frequent than one per 5 minutes by default;
    /// doover-platform-interface (C-core) sets
    /// <c>min_ping_interval_without_data_ms=30s</c> to tolerate exactly this
    /// cadence. <strong>The server's 30 s floor has to stay below the cadence
    /// here</strong> — do not lower this without raising the server floor to
    /// match, and check any other C-core/Go server these options get pointed at.
    /// </para>
    /// </summary>
    private static readonly TimeSpan StreamKeepAliveInterval = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan StreamKeepAliveTimeout = TimeSpan.FromSeconds(5);

    private readonly string _uri;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private GrpcChannel? _channel;
    private bool _disposed;

    /// <param name="uri">The sidecar endpoint; a bare <c>host:port</c> is accepted.</param>
    /// <param name="serviceName">
    /// The health-check service name, e.g. <c>doover.PlatformInterface</c>.
    /// </param>
    /// <param name="timeout">Per-call deadline; defaults to pydoover's 7 s.</param>
    /// <param name="logger">Where to report connection trouble.</param>
    public SharedGrpcChannel(
        string uri,
        string serviceName,
        TimeSpan? timeout = null,
        ILogger? logger = null)
    {
        _uri = GrpcUri.Normalise(uri);
        if (!Uri.TryCreate(_uri, UriKind.Absolute, out _))
        {
            throw new DooverException($"bad grpc uri \"{uri}\"");
        }

        ServiceName = serviceName;
        Timeout = timeout ?? DefaultTimeout;
        _logger = logger ?? DooverLog.For<SharedGrpcChannel>();
    }

    public string ServiceName { get; }

    public TimeSpan Timeout { get; }

    /// <summary>
    /// The shared channel, built lazily on first use (pydoover
    /// <c>_get_stub</c>). A gRPC channel connects on demand, so this never
    /// blocks.
    /// </summary>
    public GrpcChannel Channel
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _channel ??= Build(
                    // pydoover `_CHANNEL_OPTIONS`: keepalive time 10 s / timeout
                    // 5 s, pings only while calls are in flight.
                    keepAliveInterval: TimeSpan.FromSeconds(10),
                    keepAliveTimeout: TimeSpan.FromSeconds(5));
            }
        }
    }

    /// <summary>
    /// A channel of its own for a long-lived server-streaming subscription,
    /// carrying the keepalive settings that make a silently-dead peer detectable
    /// — the port of pydoover's <c>_STREAM_CHANNEL_OPTIONS</c>. See
    /// <see cref="StreamKeepAliveInterval"/> for the cadence and its coupling to
    /// the server's ping floor.
    /// <para>The caller owns the returned channel and must dispose it.</para>
    /// </summary>
    public GrpcChannel CreateStreamChannel() =>
        Build(StreamKeepAliveInterval, StreamKeepAliveTimeout);

    /// <summary>
    /// A fresh channel carrying the <em>unary</em> keepalive settings — pydoover's
    /// per-call <c>grpc.aio.insecure_channel</c>. The caller owns it.
    /// </summary>
    public GrpcChannel CreateFreshChannel() =>
        Build(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5));

    private GrpcChannel Build(TimeSpan keepAliveInterval, TimeSpan keepAliveTimeout) =>
        GrpcChannel.ForAddress(_uri, new GrpcChannelOptions
        {
            HttpHandler = GrpcUri.CreateHandler(
                keepAliveInterval, keepAliveTimeout, TimeSpan.FromSeconds(5)),
            DisposeHttpClient = true,
        });

    /// <summary>
    /// Drop the shared channel so the next call builds a fresh one (pydoover
    /// <c>_discard_channel</c>).
    /// </summary>
    public void Discard()
    {
        GrpcChannel? stale;
        lock (_gate)
        {
            stale = _channel;
            _channel = null;
        }

        // Dispose outside the lock: in-flight calls on the old channel are
        // cancelled, and nothing else should wait on that.
        stale?.Dispose();
    }

    /// <summary>
    /// Make a unary request with pydoover <c>make_request</c> semantics: apply
    /// the per-call deadline; on <c>Unavailable</c> rebuild the channel and retry
    /// the call once; on a deadline rebuild the channel but propagate the error
    /// (retrying would double the worst-case latency of a genuinely slow server).
    /// <para>
    /// <paramref name="call"/> may run twice, so it must build a fresh request
    /// each time it is invoked.
    /// </para>
    /// </summary>
    public async Task<TResponse> CallAsync<TResponse>(
        Func<GrpcChannel, CallOptions, AsyncUnaryCall<TResponse>> call,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await CallOnceAsync(call, cancellationToken);
        }
        catch (StatusException e) when (e.StatusCode == StatusCode.Unavailable)
        {
            // The channel itself is suspect (the sidecar restarted under us) —
            // not an application error. Rebuild and retry once.
            Discard();
            return await CallOnceAsync(call, cancellationToken);
        }
    }

    private async Task<TResponse> CallOnceAsync<TResponse>(
        Func<GrpcChannel, CallOptions, AsyncUnaryCall<TResponse>> call,
        CancellationToken cancellationToken)
    {
        var options = new CallOptions(
            deadline: DateTime.UtcNow.Add(Timeout),
            cancellationToken: cancellationToken);

        try
        {
            using var pending = call(Channel, options);
            return await pending.ResponseAsync;
        }
        catch (RpcException e)
        {
            if (e.StatusCode == StatusCode.DeadlineExceeded)
            {
                // Half-dead connection: rebuild so the next call starts clean,
                // but don't retry (see CallAsync).
                Discard();
            }

            throw new StatusException(e);
        }
    }

    /// <summary>
    /// One-shot <c>grpc.health.v1</c> probe (pydoover <c>health_check</c>):
    /// <c>true</c> iff the service reports <c>SERVING</c>. Any transport error is
    /// <c>false</c>.
    /// </summary>
    public async Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default)
    {
        // A fresh channel, as in pydoover — a broken shared channel must not make
        // a healthy server look unhealthy.
        using var channel = CreateFreshChannel();
        var client = new Health.HealthClient(channel);
        try
        {
            using var call = client.CheckAsync(
                new HealthCheckRequest { Service = ServiceName },
                deadline: DateTime.UtcNow.Add(Timeout),
                cancellationToken: cancellationToken);
            var response = await call.ResponseAsync;
            return response.Status == HealthCheckResponse.Types.ServingStatus.Serving;
        }
        catch (RpcException e)
        {
            _logger.LogDebug("health check for {Service} failed: {Error}", ServiceName, e.Status);
            return false;
        }
    }

    /// <summary>
    /// Poll <see cref="HealthCheckAsync"/> until it succeeds (pydoover
    /// <c>wait_until_healthy</c>). As in pydoover this never gives up — pass a
    /// cancellation token if you need a deadline.
    /// </summary>
    public async Task WaitUntilHealthyAsync(
        TimeSpan? interval = null,
        CancellationToken cancellationToken = default)
    {
        var delay = interval ?? TimeSpan.FromSeconds(1);
        while (!await HealthCheckAsync(cancellationToken))
        {
            await Task.Delay(delay, cancellationToken);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        Discard();
    }

    /// <summary>
    /// Map a decomposed response header to a typed exception (pydoover
    /// <c>GRPCInterface.process_response</c>): <c>success == false</c> becomes
    /// <see cref="NotFoundException"/> for code 404 and
    /// <see cref="HttpException"/> otherwise. Each sidecar has its own header
    /// message type, so callers pass the fields.
    /// </summary>
    public static void CheckResponseHeader(bool success, int? code, string? message)
    {
        if (success)
        {
            return;
        }

        // pydoover defaults a missing code to 500.
        var status = code ?? 500;
        var text = message ?? "Unknown error";
        throw status == 404 ? new NotFoundException(text) : new HttpException(status, text);
    }
}
