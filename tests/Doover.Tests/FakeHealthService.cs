using Doover.Protocol.Health;
using Grpc.Core;

namespace Doover.Tests;

/// <summary>What a fake sidecar reports on <c>grpc.health.v1</c>.</summary>
internal sealed class FakeHealthState
{
    private readonly object _gate = new();
    private readonly List<string> _checked = [];

    /// <summary>Whether the service reports SERVING. Flip it mid-test.</summary>
    internal bool IsServing { get; set; }

    /// <summary>Answer every probe with <c>Unimplemented</c> instead.</summary>
    internal bool Unimplemented { get; set; }

    /// <summary>The service names probed, in order — one entry per probe.</summary>
    internal IReadOnlyList<string> Checked
    {
        get
        {
            lock (_gate)
            {
                return [.. _checked];
            }
        }
    }

    internal void RecordCheck(string service)
    {
        lock (_gate)
        {
            _checked.Add(service);
        }
    }
}

internal sealed class FakeHealthService : Health.HealthBase
{
    private readonly FakeHealthState _state;

    public FakeHealthService(FakeHealthState state)
    {
        _state = state;
    }

    public override Task<HealthCheckResponse> Check(
        HealthCheckRequest request,
        ServerCallContext context)
    {
        _state.RecordCheck(request.Service);

        if (_state.Unimplemented)
        {
            throw new RpcException(new Status(StatusCode.Unimplemented, "no health service"));
        }

        return Task.FromResult(new HealthCheckResponse
        {
            Status = _state.IsServing
                ? HealthCheckResponse.Types.ServingStatus.Serving
                : HealthCheckResponse.Types.ServingStatus.NotServing,
        });
    }
}
