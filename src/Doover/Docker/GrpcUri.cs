using System.Net;

namespace Doover.Docker;

/// <summary>
/// The gRPC connection details the sidecar clients share.
/// <para>
/// Doover's sidecars are plaintext HTTP/2 on localhost, which
/// <c>Grpc.Net.Client</c> reaches only when the handler is told not to negotiate
/// TLS or upgrade — hence the explicit <see cref="HttpVersionPolicy"/> here.
/// </para>
/// </summary>
internal static class GrpcUri
{
    /// <summary>
    /// Accept the bare <c>host:port</c> form the doover env vars use
    /// (<c>DDA_URI=127.0.0.1:50051</c>) as well as a full URL.
    /// </summary>
    internal static string Normalise(string uri)
    {
        var trimmed = uri.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return "http://" + trimmed;
    }

    /// <summary>
    /// A handler configured for a plaintext HTTP/2 sidecar.
    /// <para>
    /// <paramref name="keepAliveInterval"/> keeps pings flowing on an idle
    /// connection. That matters most for the long-lived subscription streams:
    /// they are receive-only, so without pings a silently-dead sidecar never
    /// surfaces to the reader and the reconnect loops around them can never
    /// fire — the subscription goes permanently deaf while the process looks
    /// healthy. (Seen in the field: apps stopped receiving <c>ui_cmds</c> RPCs
    /// until their container was recreated.)
    /// </para>
    /// </summary>
    internal static SocketsHttpHandler CreateHandler(
        TimeSpan keepAliveInterval,
        TimeSpan keepAliveTimeout,
        TimeSpan? connectTimeout = null) => new()
    {
        // Ping even with no data in flight — pydoover spells this
        // `max_pings_without_data=0`.
        KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
        KeepAlivePingDelay = keepAliveInterval,
        KeepAlivePingTimeout = keepAliveTimeout,
        ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(10),
        EnableMultipleHttp2Connections = true,
    };
}
