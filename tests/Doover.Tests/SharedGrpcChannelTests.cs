using Doover.Docker;
using Grpc.Core;
using Pb = Doover.Protocol.Platform;

namespace Doover.Tests;

/// <summary>
/// The shared channel: reuse, the retry-on-<c>Unavailable</c> path, the deadline
/// path, and the health probe. All against a real sidecar, because every one of
/// these behaviours is about what a live connection does.
/// </summary>
public class SharedGrpcChannelTests
{
    private static Task<FakeGrpcHost> StartAsync(FakePlatformState state, FakeHealthState? health = null) =>
        FakeGrpcHost.StartAsync<FakePlatformService, FakePlatformState>(state, health);

    private static Task<Pb.TestCommsResponse> TestCommsAsync(
        SharedGrpcChannel shared,
        CancellationToken cancellationToken = default) =>
        shared.CallAsync(
            (channel, options) => new Pb.platformIface.platformIfaceClient(channel).TestCommsAsync(
                new Pb.TestCommsRequest { Message = "ping" }, options),
            cancellationToken);

    [Fact]
    public void ABadUriIsRejectedAtConstruction()
    {
        // Better here than at the first call, where it would look like the
        // sidecar being down.
        Assert.Throws<DooverException>(() => new SharedGrpcChannel("not a uri", "svc"));
    }

    [Theory]
    // The doover env vars carry a bare host:port; a gRPC channel needs a scheme.
    [InlineData("localhost:50053", "http://localhost:50053")]
    [InlineData("127.0.0.1:50053", "http://127.0.0.1:50053")]
    [InlineData("  127.0.0.1:50053  ", "http://127.0.0.1:50053")]
    [InlineData("http://localhost:50053", "http://localhost:50053")]
    [InlineData("HTTPS://sidecar:443", "HTTPS://sidecar:443")]
    public void ABareHostAndPortIsAcceptedAsPlaintextHttp(string given, string expected) =>
        Assert.Equal(expected, GrpcUri.Normalise(given));

    [Fact]
    public void TheChannelIsBuiltOnceAndReusedUntilDiscarded()
    {
        using var shared = new SharedGrpcChannel("localhost:50053", "svc");

        var first = shared.Channel;
        Assert.Same(first, shared.Channel);

        shared.Discard();
        Assert.NotSame(first, shared.Channel);
    }

    [Fact]
    public void UsingADisposedChannelThrowsRatherThanRebuildingIt()
    {
        var shared = new SharedGrpcChannel("localhost:50053", "svc");
        shared.Dispose();

        Assert.Throws<ObjectDisposedException>(() => shared.Channel);
    }

    [Fact]
    public async Task AUnavailableCallIsRetriedOnceOnAFreshChannel()
    {
        var state = new FakePlatformState { FailCallsWithStatus = 1 };
        await using var host = await StartAsync(state);
        using var shared = new SharedGrpcChannel(host.Uri, "svc");

        // The sidecar restarting under us is a channel problem, not an
        // application error: the call should succeed on the retry.
        var response = await TestCommsAsync(shared);

        Assert.Equal("ping", response.Response);
        Assert.Equal(2, state.Calls);
    }

    [Fact]
    public async Task ASecondUnavailableIsReportedRatherThanRetriedForever()
    {
        var state = new FakePlatformState { FailCallsWithStatus = 2 };
        await using var host = await StartAsync(state);
        using var shared = new SharedGrpcChannel(host.Uri, "svc");

        var error = await Assert.ThrowsAsync<StatusException>(() => TestCommsAsync(shared));

        Assert.Equal(StatusCode.Unavailable, error.StatusCode);
        // Exactly one retry — a sidecar that is genuinely down must not spin.
        Assert.Equal(2, state.Calls);
    }

    [Fact]
    public async Task AnApplicationErrorIsNotRetried()
    {
        var state = new FakePlatformState
        {
            FailCallsWithStatus = 1,
            StatusToFailWith = StatusCode.InvalidArgument,
        };
        await using var host = await StartAsync(state);
        using var shared = new SharedGrpcChannel(host.Uri, "svc");

        var error = await Assert.ThrowsAsync<StatusException>(() => TestCommsAsync(shared));

        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        // Retrying a rejected request would just get it rejected again.
        Assert.Equal(1, state.Calls);
    }

    [Fact]
    public async Task ADeadlineIsReportedWithoutASecondAttempt()
    {
        var state = new FakePlatformState { ResponseDelay = TimeSpan.FromSeconds(5) };
        await using var host = await StartAsync(state);
        using var shared = new SharedGrpcChannel(host.Uri, "svc", TimeSpan.FromMilliseconds(250));

        var error = await Assert.ThrowsAsync<StatusException>(() => TestCommsAsync(shared));

        Assert.Equal(StatusCode.DeadlineExceeded, error.StatusCode);
        // Retrying a slow server doubles the worst case for no gain.
        Assert.Equal(1, state.Calls);
    }

    [Fact]
    public async Task ADeadlineDiscardsTheChannelSoTheNextCallStartsClean()
    {
        var state = new FakePlatformState { ResponseDelay = TimeSpan.FromSeconds(5) };
        await using var host = await StartAsync(state);
        using var shared = new SharedGrpcChannel(host.Uri, "svc", TimeSpan.FromMilliseconds(250));

        var before = shared.Channel;
        await Assert.ThrowsAsync<StatusException>(() => TestCommsAsync(shared));

        // A half-dead connection must not be reused: the point of the discard is
        // that one timeout is the whole cost, not the start of a wedged client.
        Assert.NotSame(before, shared.Channel);
    }

    [Fact]
    public async Task ACancelledCallIsCancellationNotAFailure()
    {
        var state = new FakePlatformState { ResponseDelay = TimeSpan.FromSeconds(5) };
        await using var host = await StartAsync(state);
        using var shared = new SharedGrpcChannel(host.Uri, "svc");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var error = await Assert.ThrowsAsync<StatusException>(
            () => TestCommsAsync(shared, cancellation.Token));

        Assert.Equal(StatusCode.Cancelled, error.StatusCode);
    }

    [Fact]
    public async Task TheHealthProbeAsksForTheConfiguredServiceName()
    {
        var health = new FakeHealthState { IsServing = true };
        await using var host = await StartAsync(new FakePlatformState(), health);
        using var shared = new SharedGrpcChannel(host.Uri, PlatformClient.ServiceName);

        Assert.True(await shared.HealthCheckAsync());
        // The wrong name reads as unhealthy on a real sidecar, so it matters that
        // the client sends the one the service registered.
        Assert.Equal([PlatformClient.ServiceName], health.Checked);
    }

    [Fact]
    public async Task NotServingIsUnhealthyRatherThanAnError()
    {
        var health = new FakeHealthState { IsServing = false };
        await using var host = await StartAsync(new FakePlatformState(), health);
        using var shared = new SharedGrpcChannel(host.Uri, PlatformClient.ServiceName);

        Assert.False(await shared.HealthCheckAsync());
    }

    [Fact]
    public async Task ASidecarWithoutAHealthServiceReadsAsUnhealthy()
    {
        // No health service mapped at all — the pre-health sidecar.
        await using var host = await StartAsync(new FakePlatformState());
        using var shared = new SharedGrpcChannel(host.Uri, PlatformClient.ServiceName);

        Assert.False(await shared.HealthCheckAsync());
    }

    [Fact]
    public async Task AnUnreachableSidecarReadsAsUnhealthyRatherThanThrowing()
    {
        // Nothing is listening: wait_until_healthy has to be able to poll a
        // sidecar that hasn't started yet.
        using var shared = new SharedGrpcChannel(
            $"http://127.0.0.1:{FakeGrpcHost.FreePort()}",
            PlatformClient.ServiceName,
            TimeSpan.FromMilliseconds(500));

        Assert.False(await shared.HealthCheckAsync());
    }

    [Fact]
    public async Task WaitingReturnsAsSoonAsTheSidecarStartsServing()
    {
        var health = new FakeHealthState { IsServing = false };
        await using var host = await StartAsync(new FakePlatformState(), health);
        using var shared = new SharedGrpcChannel(host.Uri, PlatformClient.ServiceName);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var waiting = shared.WaitUntilHealthyAsync(TimeSpan.FromMilliseconds(50), timeout.Token);

        // Not before it flips.
        await Task.Delay(150, timeout.Token);
        Assert.False(waiting.IsCompleted);

        health.IsServing = true;
        await waiting;

        Assert.True(health.Checked.Count > 1);
    }

    [Fact]
    public async Task WaitingIsCancellableRatherThanForever()
    {
        var health = new FakeHealthState { IsServing = false };
        await using var host = await StartAsync(new FakePlatformState(), health);
        using var shared = new SharedGrpcChannel(host.Uri, PlatformClient.ServiceName);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => shared.WaitUntilHealthyAsync(TimeSpan.FromMilliseconds(50), cancellation.Token));
    }

    [Theory]
    [InlineData(404, typeof(NotFoundException))]
    [InlineData(500, typeof(HttpException))]
    [InlineData(403, typeof(HttpException))]
    public void AnInBandFailureMapsToATypedException(int code, Type expected)
    {
        var error = Assert.Throws(
            expected, () => SharedGrpcChannel.CheckResponseHeader(false, code, "nope"));

        Assert.Contains("nope", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingCodeIsTreatedAsAServerError()
    {
        // pydoover defaults it to 500 rather than reporting "unknown".
        var error = Assert.Throws<HttpException>(
            () => SharedGrpcChannel.CheckResponseHeader(false, null, null));

        Assert.Equal(500, error.Code);
        Assert.Equal("Unknown error", error.ResponseMessage);
    }

    [Fact]
    public void ASuccessHeaderPassesThrough() =>
        SharedGrpcChannel.CheckResponseHeader(true, null, null);
}
