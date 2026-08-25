using Grpc.Core;
using Pb = Doover.Protocol.Modbus;

namespace Doover.Tests;

/// <summary>
/// An in-process modbus interface, recording the requests it received so a test
/// can assert on the bus-settings oneof and the retry field actually put on the
/// wire.
/// </summary>
internal sealed class FakeModbusState
{
    private readonly object _gate = new();

    internal List<Pb.readRegisterRequest> Reads { get; } = [];

    internal List<Pb.writeRegisterRequest> Writes { get; } = [];

    internal List<Pb.readRegisterSubscriptionRequest> Subscriptions { get; } = [];

    /// <summary>Registers the fake answers reads with.</summary>
    internal int[] Values { get; set; } = [0x1234, 0x5678];

    /// <summary>Set to make the next response report an in-band failure.</summary>
    internal FakeGrpcHost.FailWith? FailNext { get; set; }

    /// <summary>Whether a bus reports itself open.</summary>
    internal bool BusOpen { get; set; } = true;

    /// <summary>How many polls a subscription stream emits before ending.</summary>
    internal int SubscriptionPolls { get; set; } = 2;

    /// <summary>Whether a subscription poll reports failure rather than values.</summary>
    internal bool SubscriptionPollsFail { get; set; }

    internal void Record<T>(List<T> into, T request)
    {
        lock (_gate)
        {
            into.Add(request);
        }
    }

    internal IReadOnlyList<T> Snapshot<T>(List<T> from)
    {
        lock (_gate)
        {
            return [.. from];
        }
    }

    internal Pb.responseHeader Header()
    {
        FakeGrpcHost.FailWith? failure;
        lock (_gate)
        {
            failure = FailNext;
            FailNext = null;
        }

        if (failure is null)
        {
            return new Pb.responseHeader { Success = true };
        }

        return new Pb.responseHeader
        {
            Success = false,
            ResponseCode = failure.Code,
            ResponseMessage = failure.Message,
        };
    }
}

internal sealed class FakeModbusService : Pb.modbusIface.modbusIfaceBase
{
    private readonly FakeModbusState _state;

    public FakeModbusService(FakeModbusState state)
    {
        _state = state;
    }

    public override Task<Pb.testCommsResponse> testComms(
        Pb.testCommsRequest request,
        ServerCallContext context) =>
        Task.FromResult(new Pb.testCommsResponse
        {
            ResponseHeader = _state.Header(),
            Response = request.Message,
        });

    public override Task<Pb.readRegisterResponse> readRegisters(
        Pb.readRegisterRequest request,
        ServerCallContext context)
    {
        _state.Record(_state.Reads, request);
        var response = new Pb.readRegisterResponse { ResponseHeader = _state.Header() };
        response.Values.AddRange(_state.Values.Take(Math.Max(request.Count, 1)));
        return Task.FromResult(response);
    }

    public override Task<Pb.writeRegisterResponse> writeRegisters(
        Pb.writeRegisterRequest request,
        ServerCallContext context)
    {
        _state.Record(_state.Writes, request);
        return Task.FromResult(new Pb.writeRegisterResponse { ResponseHeader = _state.Header() });
    }

    public override Task<Pb.openBusResponse> openBus(
        Pb.openBusRequest request,
        ServerCallContext context) =>
        Task.FromResult(new Pb.openBusResponse { ResponseHeader = _state.Header() });

    public override Task<Pb.closeBusResponse> closeBus(
        Pb.closeBusRequest request,
        ServerCallContext context) =>
        Task.FromResult(new Pb.closeBusResponse { ResponseHeader = _state.Header() });

    public override Task<Pb.busStatusResponse> busStatus(
        Pb.busStatusRequest request,
        ServerCallContext context) =>
        Task.FromResult(new Pb.busStatusResponse
        {
            ResponseHeader = _state.Header(),
            BusStatus = new Pb.busStatus { BusId = request.BusId, Open = _state.BusOpen },
        });

    public override Task<Pb.listBusResponse> listBus(
        Pb.listBusRequest request,
        ServerCallContext context)
    {
        var response = new Pb.listBusResponse { ResponseHeader = _state.Header() };
        response.BusStatus.Add(new Pb.busStatus { BusId = "bus-0", Open = true });
        return Task.FromResult(response);
    }

    public override async Task readRegisterSubscription(
        Pb.readRegisterSubscriptionRequest request,
        IServerStreamWriter<Pb.readRegisterSubscriptionResponse> responseStream,
        ServerCallContext context)
    {
        _state.Record(_state.Subscriptions, request);

        for (var poll = 0; poll < _state.SubscriptionPolls; poll++)
        {
            var response = new Pb.readRegisterSubscriptionResponse
            {
                ResponseHeader = _state.SubscriptionPollsFail
                    ? new Pb.responseHeader { Success = false, ResponseCode = 504 }
                    : new Pb.responseHeader { Success = true },
            };

            if (!_state.SubscriptionPollsFail)
            {
                response.Values.AddRange(_state.Values);
            }

            await responseStream.WriteAsync(response);
        }
    }
}
