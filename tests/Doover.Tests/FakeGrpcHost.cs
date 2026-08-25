using System.Net;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Doover.Tests;

/// <summary>
/// An in-process Kestrel host for one fake gRPC service, over the real
/// transport.
/// <para>
/// Everything the clients do — the codec, the deadlines, header mapping,
/// streaming, the retry-on-<c>Unavailable</c> path — depends on a real connection,
/// so the fakes are servers rather than stubs. This is the shared plumbing for
/// standing one up.
/// </para>
/// </summary>
internal sealed class FakeGrpcHost : IAsyncDisposable
{
    private readonly IHost _host;

    private FakeGrpcHost(IHost host, int port)
    {
        _host = host;
        Port = port;
        Uri = $"http://127.0.0.1:{port}";
    }

    internal int Port { get; }

    internal string Uri { get; }

    /// <summary>
    /// Start a host serving <typeparamref name="TService"/>, with
    /// <typeparamref name="TState"/> injected into it.
    /// </summary>
    /// <param name="health">
    /// When given, <c>grpc.health.v1</c> is served alongside the fake service,
    /// answering from this state — which is what the health-probe and
    /// wait-until-healthy paths need.
    /// </param>
    internal static async Task<FakeGrpcHost> StartAsync<TService, TState>(
        TState state,
        FakeHealthState? health = null)
        where TService : class
        where TState : class
    {
        var port = FreePort();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.ListenLocalhost(port, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(state);
        if (health is not null)
        {
            builder.Services.AddSingleton(health);
        }

        var app = builder.Build();
        app.MapGrpcService<TService>();
        if (health is not null)
        {
            app.MapGrpcService<FakeHealthService>();
        }

        await app.StartAsync();

        return new FakeGrpcHost(app, port);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync(TimeSpan.FromSeconds(2));
        _host.Dispose();
    }

    /// <summary>
    /// A port the OS just told us is free. There is an inherent race between
    /// releasing it and the fake binding it, but on loopback in a test run it is
    /// not one that shows up — and the alternative, a fixed port, collides between
    /// concurrently running tests.
    /// </summary>
    internal static int FreePort()
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    /// <summary>
    /// The failure a sidecar reports in-band, as a response header rather than a
    /// gRPC status — which is the case the clients have to map to a typed
    /// exception.
    /// </summary>
    internal sealed record FailWith(int Code, string Message);
}
