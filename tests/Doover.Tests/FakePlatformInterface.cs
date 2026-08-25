using Grpc.Core;
using Pb = Doover.Protocol.Platform;

namespace Doover.Tests;

/// <summary>
/// An in-process platform interface. It records the requests it received so a test
/// can assert on what actually went on the wire — which is where the value-
/// broadcast rules and optional-field presence live.
/// </summary>
internal sealed class FakePlatformState
{
    private readonly object _gate = new();

    internal List<Pb.setDORequest> DoWrites { get; } = [];

    internal List<Pb.setAORequest> AoWrites { get; } = [];

    internal List<Pb.scheduleDORequest> DoSchedules { get; } = [];

    internal List<Pb.setDIConfigRequest> DiConfigWrites { get; } = [];

    internal List<Pb.getDIRequest> DiReads { get; } = [];

    /// <summary>Set to make the next response report an in-band failure.</summary>
    internal FakeGrpcHost.FailWith? FailNext { get; set; }

    /// <summary>
    /// Fail this many upcoming calls at the transport level rather than in-band —
    /// the sidecar-restarted case the shared channel retries.
    /// </summary>
    internal int FailCallsWithStatus { get; set; }

    internal StatusCode StatusToFailWith { get; set; } = StatusCode.Unavailable;

    /// <summary>Delay every response by this much, to drive the deadline path.</summary>
    internal TimeSpan ResponseDelay { get; set; }

    private int _calls;

    /// <summary>How many calls have reached the service, retries included.</summary>
    internal int Calls => Volatile.Read(ref _calls);

    /// <summary>
    /// Called at the top of every RPC: counts the call, then applies any pending
    /// transport fault or delay.
    /// </summary>
    internal async Task EnterAsync()
    {
        Interlocked.Increment(ref _calls);

        bool fail;
        StatusCode status;
        lock (_gate)
        {
            fail = FailCallsWithStatus > 0;
            if (fail)
            {
                FailCallsWithStatus--;
            }

            status = StatusToFailWith;
        }

        if (fail)
        {
            throw new RpcException(new Status(status, "fake transport failure"));
        }

        if (ResponseDelay > TimeSpan.Zero)
        {
            await Task.Delay(ResponseDelay);
        }
    }

    /// <summary>
    /// Set to answer <c>getIoDetails</c> with <c>Unimplemented</c>, as a platform
    /// interface predating it does.
    /// </summary>
    internal bool IoDetailsUnimplemented { get; set; }

    /// <summary>The location to report; <c>null</c> means the device has no fix.</summary>
    internal (float Latitude, float Longitude)? Location { get; set; }

    /// <summary>Optional readings; unset means the platform doesn't support them.</summary>
    internal float? Voltage { get; set; }

    internal float? Temperature { get; set; }

    internal string? IoTableJson { get; set; }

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

    /// <summary>
    /// A header, honouring a pending <see cref="FailNext"/>. The failure is
    /// one-shot, so a test can assert the retry path took a second, successful
    /// attempt.
    /// </summary>
    internal Pb.ResponseHeader Header()
    {
        FakeGrpcHost.FailWith? failure;
        lock (_gate)
        {
            failure = FailNext;
            FailNext = null;
        }

        if (failure is null)
        {
            return new Pb.ResponseHeader { Success = true };
        }

        return new Pb.ResponseHeader
        {
            Success = false,
            ResponseCode = failure.Code,
            Message = failure.Message,
        };
    }
}

internal sealed class FakePlatformService : Pb.platformIface.platformIfaceBase
{
    private readonly FakePlatformState _state;

    public FakePlatformService(FakePlatformState state)
    {
        _state = state;
    }

    public override async Task<Pb.TestCommsResponse> TestComms(
        Pb.TestCommsRequest request,
        ServerCallContext context)
    {
        await _state.EnterAsync();
        return new Pb.TestCommsResponse
        {
            ResponseHeader = _state.Header(),
            Response = request.Message,
        };
    }

    public override Task<Pb.getDIResponse> getDI(Pb.getDIRequest request, ServerCallContext context)
    {
        _state.Record(_state.DiReads, request);
        var response = new Pb.getDIResponse { ResponseHeader = _state.Header() };
        // A plausible pattern rather than a constant, so a test can tell the pins
        // apart: odd pins read high.
        response.Di.AddRange(request.Di.Select(pin => pin % 2 == 1));
        return Task.FromResult(response);
    }

    public override Task<Pb.getAIResponse> getAI(Pb.getAIRequest request, ServerCallContext context)
    {
        var response = new Pb.getAIResponse { ResponseHeader = _state.Header() };
        response.Ai.AddRange(request.Ai.Select(pin => 4.0f + pin));
        return Task.FromResult(response);
    }

    public override Task<Pb.getDOResponse> getDO(Pb.getDORequest request, ServerCallContext context)
    {
        var response = new Pb.getDOResponse { ResponseHeader = _state.Header() };
        response.Do.AddRange(request.Do.Select(pin => pin % 2 == 0));
        return Task.FromResult(response);
    }

    public override Task<Pb.getAOResponse> getAO(Pb.getAORequest request, ServerCallContext context)
    {
        var response = new Pb.getAOResponse { ResponseHeader = _state.Header() };
        response.Ao.AddRange(request.Ao.Select(pin => 1.5f * pin));
        return Task.FromResult(response);
    }

    public override Task<Pb.getDOCurrentResponse> getDOCurrent(
        Pb.getDOCurrentRequest request,
        ServerCallContext context)
    {
        var response = new Pb.getDOCurrentResponse { ResponseHeader = _state.Header() };
        response.Current.AddRange(request.Do.Select(pin => 0.25f * pin));
        return Task.FromResult(response);
    }

    public override Task<Pb.setDOResponse> setDO(Pb.setDORequest request, ServerCallContext context)
    {
        _state.Record(_state.DoWrites, request);
        var response = new Pb.setDOResponse { ResponseHeader = _state.Header() };
        response.Do.AddRange(request.Value);
        return Task.FromResult(response);
    }

    public override Task<Pb.scheduleDOResponse> scheduleDO(
        Pb.scheduleDORequest request,
        ServerCallContext context)
    {
        _state.Record(_state.DoSchedules, request);
        var response = new Pb.scheduleDOResponse { ResponseHeader = _state.Header() };
        response.Do.AddRange(request.Value);
        return Task.FromResult(response);
    }

    public override Task<Pb.setAOResponse> setAO(Pb.setAORequest request, ServerCallContext context)
    {
        _state.Record(_state.AoWrites, request);
        var response = new Pb.setAOResponse { ResponseHeader = _state.Header() };
        response.Ao.AddRange(request.Value);
        return Task.FromResult(response);
    }

    public override Task<Pb.scheduleAOResponse> scheduleAO(
        Pb.scheduleAORequest request,
        ServerCallContext context)
    {
        var response = new Pb.scheduleAOResponse { ResponseHeader = _state.Header() };
        response.Ao.AddRange(request.Value);
        return Task.FromResult(response);
    }

    public override Task<Pb.getInputVoltageResponse> getInputVoltage(
        Pb.getInputVoltageRequest request,
        ServerCallContext context)
    {
        var response = new Pb.getInputVoltageResponse { ResponseHeader = _state.Header() };
        if (_state.Voltage is { } voltage)
        {
            response.Voltage = voltage;
        }

        return Task.FromResult(response);
    }

    public override Task<Pb.getTemperatureResponse> getTemperature(
        Pb.getTemperatureRequest request,
        ServerCallContext context)
    {
        var response = new Pb.getTemperatureResponse { ResponseHeader = _state.Header() };
        if (_state.Temperature is { } temperature)
        {
            response.Temperature = temperature;
        }

        return Task.FromResult(response);
    }

    public override Task<Pb.getLocationResponse> getLocation(
        Pb.getLocationRequest request,
        ServerCallContext context)
    {
        var response = new Pb.getLocationResponse { ResponseHeader = _state.Header() };
        if (_state.Location is { } fix)
        {
            response.Latitude = fix.Latitude;
            response.Longitude = fix.Longitude;
            response.SatCount = 9;
        }

        return Task.FromResult(response);
    }

    public override Task<Pb.getIoTableResponse> getIoTable(
        Pb.getIoTableRequest request,
        ServerCallContext context)
    {
        var response = new Pb.getIoTableResponse { ResponseHeader = _state.Header() };
        if (_state.IoTableJson is { } table)
        {
            response.IoTable = table;
        }

        return Task.FromResult(response);
    }

    public override Task<Pb.getIoDetailsResponse> getIoDetails(
        Pb.getIoDetailsRequest request,
        ServerCallContext context)
    {
        if (_state.IoDetailsUnimplemented)
        {
            throw new RpcException(new Status(StatusCode.Unimplemented, "getIoDetails"));
        }

        var response = new Pb.getIoDetailsResponse { ResponseHeader = _state.Header() };
        var master = new Pb.IoDeviceDetail
        {
            Name = "master",
            Type = "doovit",
            Index = 0,
            IsMaster = true,
            Online = true,
        };
        master.Channels.Add(new Pb.IoChannelDetail
        {
            Channel = 0,
            DeviceChannel = 0,
            IoType = "AI",
            Kind = "current",
            Units = "mA",
            SupportsEvents = false,
            SupportsPulseCounter = false,
            SupportsDiConfig = false,
        });
        master.Channels.Add(new Pb.IoChannelDetail
        {
            Channel = 1,
            DeviceChannel = 1,
            IoType = "DI",
            SupportsEvents = true,
            SupportsPulseCounter = true,
            SupportsDiConfig = true,
        });
        response.Devices.Add(master);
        return Task.FromResult(response);
    }

    public override Task<Pb.getDIConfigResponse> getDIConfig(
        Pb.getDIConfigRequest request,
        ServerCallContext context) =>
        Task.FromResult(new Pb.getDIConfigResponse
        {
            ResponseHeader = _state.Header(),
            Config = new Pb.DIConfig { PnpMode = true, IrqEdge = "rising", DebounceMs = 50 },
        });

    public override Task<Pb.setDIConfigResponse> setDIConfig(
        Pb.setDIConfigRequest request,
        ServerCallContext context)
    {
        _state.Record(_state.DiConfigWrites, request);
        return Task.FromResult(new Pb.setDIConfigResponse
        {
            ResponseHeader = _state.Header(),
            Config = new Pb.DIConfig
            {
                PnpMode = request.HasPnpMode && request.PnpMode,
                IrqEdge = request.HasIrqEdge ? request.IrqEdge : "rising",
                DebounceMs = request.HasDebounceMs ? request.DebounceMs : 0,
            },
        });
    }

    public override Task<Pb.getDIEventsResponse> getDIEvents(
        Pb.getDIEventsRequest request,
        ServerCallContext context)
    {
        var response = new Pb.getDIEventsResponse
        {
            ResponseHeader = _state.Header(),
            EventsSynced = true,
        };
        response.Events.Add(new Pb.EventDetail
        {
            EventId = 1,
            Event = "DI_R",
            Pin = request.Pin,
            Value = "1",
            Time = 1_700_000_000_000,
        });
        return Task.FromResult(response);
    }

    public override Task<Pb.syncRtcTimeResponse> syncRtcTime(
        Pb.syncRtcTimeRequest request,
        ServerCallContext context) =>
        Task.FromResult(new Pb.syncRtcTimeResponse { ResponseHeader = _state.Header() });

    public override Task<Pb.setShutdownImmunityResponse> setShutdownImmunity(
        Pb.setShutdownImmunityRequest request,
        ServerCallContext context) =>
        Task.FromResult(new Pb.setShutdownImmunityResponse
        {
            ResponseHeader = _state.Header(),
            ImmunitySecs = request.ImmunitySecs,
        });

    public override Task<Pb.setWakeOnVoltageResponse> setWakeOnVoltage(
        Pb.setWakeOnVoltageRequest request,
        ServerCallContext context)
    {
        var response = new Pb.setWakeOnVoltageResponse { ResponseHeader = _state.Header() };
        if (request.HasVoltage)
        {
            response.Voltage = request.Voltage;
        }

        return Task.FromResult(response);
    }

    public override async Task startPulseCounter(
        Pb.pulseCounterRequest request,
        IServerStreamWriter<Pb.pulseCounterResponse> responseStream,
        ServerCallContext context)
    {
        // Three pulses then end the stream. The first carries dt=0, which the
        // client must not count.
        foreach (var delta in new[] { 0f, 1.5f, 2.0f })
        {
            await responseStream.WriteAsync(new Pb.pulseCounterResponse
            {
                ResponseHeader = new Pb.ResponseHeader { Success = true },
                Di = request.Di,
                Value = true,
                DtSecs = delta,
            });
        }
    }
}
