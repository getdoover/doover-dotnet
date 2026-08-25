using System.Net;
using System.Net.Sockets;
using System.Text;
using Doover.Docker;

namespace Doover.Tests;

/// <summary>
/// The container healthcheck endpoint. Docker's <c>HEALTHCHECK</c> is the only
/// consumer, so what matters is the status line and body it sees — asserted over
/// a real socket, since the responder writes raw HTTP/1.1 rather than going
/// through a web framework.
/// </summary>
public class HealthcheckServerTests
{
    private static async Task<(int Status, string Body)> ProbeAsync(int port)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();

        var request = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nhost: localhost\r\n\r\n");
        await stream.WriteAsync(request);
        await stream.FlushAsync();

        using var reader = new StreamReader(stream, Encoding.ASCII);
        var response = await reader.ReadToEndAsync();

        var statusLine = response.Split("\r\n")[0];
        var body = response[(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
        return (int.Parse(statusLine.Split(' ')[1]), body);
    }

    [Fact]
    public async Task AnAppThatHasNotCompletedALoopIsUnhealthy()
    {
        var state = new HealthState();
        await using var server = new HealthcheckServer(state);
        var port = FakeGrpcHost.FreePort();
        server.Start(port);

        // The flag starts false: a container that has started but never got
        // through its main loop is not ready.
        var (status, body) = await ProbeAsync(port);

        Assert.Equal(503, status);
        Assert.Equal("ERROR", body);
    }

    [Fact]
    public async Task AHealthyAppAnswersOk()
    {
        var state = new HealthState();
        state.SetHealthy(true);
        await using var server = new HealthcheckServer(state);
        var port = FakeGrpcHost.FreePort();
        server.Start(port);

        var (status, body) = await ProbeAsync(port);

        Assert.Equal(200, status);
        Assert.Equal("OK", body);
    }

    [Fact]
    public async Task TheAnswerTracksTheFlagWithoutARestart()
    {
        var state = new HealthState();
        await using var server = new HealthcheckServer(state);
        var port = FakeGrpcHost.FreePort();
        server.Start(port);

        Assert.Equal(503, (await ProbeAsync(port)).Status);

        state.SetHealthy(true);
        Assert.Equal(200, (await ProbeAsync(port)).Status);

        // And back: a loop that starts failing has to stop reporting healthy, or
        // the container is never restarted.
        state.SetHealthy(false);
        Assert.Equal(503, (await ProbeAsync(port)).Status);
    }

    [Fact]
    public async Task ItServesMoreThanOneProbe()
    {
        var state = new HealthState();
        state.SetHealthy(true);
        await using var server = new HealthcheckServer(state);
        var port = FakeGrpcHost.FreePort();
        server.Start(port);

        // Docker probes on an interval for the life of the container; a
        // one-shot listener would pass a single probe and then look dead.
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(200, (await ProbeAsync(port)).Status);
        }
    }

    [Fact]
    public async Task APortAlreadyInUseIsLoggedRatherThanFatal()
    {
        var port = FakeGrpcHost.FreePort();
        using var squatter = new TcpListener(IPAddress.Loopback, port);
        squatter.Start();

        var state = new HealthState();
        await using var server = new HealthcheckServer(state);

        // pydoover treats this as non-fatal: losing the healthcheck endpoint is
        // not a reason to take the app down.
        server.Start(port);
    }

    [Fact]
    public async Task DisposingWithoutStartingIsFine()
    {
        var server = new HealthcheckServer(new HealthState());
        await server.DisposeAsync();
    }

    [Fact]
    public async Task DisposingStopsListening()
    {
        var state = new HealthState();
        state.SetHealthy(true);
        var server = new HealthcheckServer(state);
        var port = FakeGrpcHost.FreePort();
        server.Start(port);

        Assert.Equal(200, (await ProbeAsync(port)).Status);
        await server.DisposeAsync();

        using var probe = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(
            () => probe.ConnectAsync(IPAddress.Loopback, port));
    }

    [Fact]
    public void TheDefaultPortMatchesPydoover()
    {
        // Changing it would silently break every existing container HEALTHCHECK.
        Assert.Equal(49200, HealthcheckServer.DefaultPort);
    }
}
