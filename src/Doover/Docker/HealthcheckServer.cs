using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Doover.Docker;

/// <summary>Shared healthy/unhealthy flag between the run loop and the server.</summary>
public sealed class HealthState
{
    private int _healthy;

    public bool IsHealthy => Volatile.Read(ref _healthy) != 0;

    public void SetHealthy(bool healthy) => Volatile.Write(ref _healthy, healthy ? 1 : 0);
}

/// <summary>
/// Container healthcheck endpoint — pydoover's aiohttp server on
/// <c>127.0.0.1:HEALTHCHECK_PORT</c> (default 49200), reduced to a hand-rolled
/// HTTP/1.1 responder over a raw TCP listener so a trimmed container image
/// carries no web-framework dependency.
/// <para>
/// Semantics match pydoover <c>_handle_healthcheck</c>: any request gets
/// <c>200 OK</c> / body <c>OK</c> while the app is healthy, <c>503</c> / body
/// <c>ERROR</c> otherwise. The flag starts false and is set true after each
/// successful main-loop iteration.
/// </para>
/// </summary>
public sealed class HealthcheckServer : IAsyncDisposable
{
    /// <summary>pydoover's default healthcheck port.</summary>
    public const int DefaultPort = 49200;

    private static readonly byte[] ResponseOk = Encoding.ASCII.GetBytes(
        "HTTP/1.1 200 OK\r\ncontent-type: text/plain\r\ncontent-length: 2\r\nconnection: close\r\n\r\nOK");

    private static readonly byte[] ResponseError = Encoding.ASCII.GetBytes(
        "HTTP/1.1 503 Service Unavailable\r\ncontent-type: text/plain\r\ncontent-length: 5\r\n"
        + "connection: close\r\n\r\nERROR");

    private readonly HealthState _state;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _shutdown = new();
    private TcpListener? _listener;
    private Task? _acceptLoop;

    public HealthcheckServer(HealthState state, ILogger? logger = null)
    {
        _state = state;
        _logger = logger ?? DooverLog.For<HealthcheckServer>();
    }

    /// <summary>
    /// Start listening in the background. A bind failure is logged but not
    /// fatal, matching pydoover.
    /// </summary>
    public void Start(int port)
    {
        try
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            _logger.LogInformation("healthcheck server listening on http://127.0.0.1:{Port}", port);
        }
        catch (SocketException e)
        {
            _logger.LogError("error starting healthcheck server on port {Port}: {Error}", port, e.Message);
            _listener = null;
            return;
        }

        _acceptLoop = Task.Run(AcceptLoopAsync, CancellationToken.None);
    }

    private async Task AcceptLoopAsync()
    {
        var listener = _listener!;
        while (!_shutdown.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_shutdown.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            _ = Task.Run(() => RespondAsync(client), CancellationToken.None);
        }
    }

    private async Task RespondAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                // Read (and discard) the request line/headers; any bytes make
                // this a request worth answering.
                var buffer = new byte[1024];
                await stream.ReadAsync(buffer, _shutdown.Token);
                await stream.WriteAsync(_state.IsHealthy ? ResponseOk : ResponseError, _shutdown.Token);
                await stream.FlushAsync(_shutdown.Token);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or SocketException)
            {
                // A probe that hangs up early is not worth reporting.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        _listener?.Stop();
        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(1));
            }
            catch (Exception e) when (e is OperationCanceledException or TimeoutException)
            {
                // Shutting down anyway.
            }
        }

        _shutdown.Dispose();
    }
}
