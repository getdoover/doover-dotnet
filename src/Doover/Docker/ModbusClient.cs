using System.Runtime.CompilerServices;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Pb = Doover.Protocol.Modbus;

namespace Doover.Docker;

/// <summary>
/// Serial (RTU/ASCII) bus connection settings. The defaults mirror pydoover's
/// <c>open_bus</c>/<c>_get_bus_request</c> parameter defaults.
/// </summary>
public sealed class SerialBusSettings
{
    /// <summary>Serial device, e.g. <c>/dev/ttyS0</c>.</summary>
    public string Port { get; set; } = "/dev/ttyS0";

    public int Baud { get; set; } = 9600;

    /// <summary><c>"rtu"</c> or <c>"ascii"</c>.</summary>
    public string Method { get; set; } = "rtu";

    public int DataBits { get; set; } = 8;

    /// <summary><c>"N"</c>, <c>"E"</c> or <c>"O"</c>.</summary>
    public string Parity { get; set; } = "N";

    public int StopBits { get; set; } = 1;

    /// <summary>Serial timeout in seconds.</summary>
    public float Timeout { get; set; } = 0.3f;

    internal Pb.serialBusSettings ToProto() => new()
    {
        Port = Port,
        Baud = Baud,
        ModbusMethod = Method,
        DataBits = DataBits,
        Parity = Parity,
        StopBits = StopBits,
        Timeout = Timeout,
    };
}

/// <summary>
/// Modbus/TCP bus connection settings. The defaults mirror pydoover's
/// <c>tcp_uri="127.0.0.1:5000"</c>, <c>tcp_timeout=2</c>.
/// </summary>
public sealed class TcpBusSettings
{
    public string Ip { get; set; } = "127.0.0.1";

    public int Port { get; set; } = 5000;

    /// <summary>TCP timeout in seconds.</summary>
    public float Timeout { get; set; } = 2.0f;

    internal Pb.ethernetBusSettings ToProto() => new()
    {
        Ip = Ip,
        Port = Port,
        Timeout = Timeout,
    };
}

/// <summary>
/// The connection settings a request carries so its bus can be opened on demand
/// (pydoover <c>_resolve_bus_settings</c> and the proto <c>bus_settings</c>
/// oneof). Exactly one of the two is set.
/// </summary>
public sealed class BusSettings
{
    private BusSettings()
    {
    }

    public SerialBusSettings? Serial { get; private init; }

    public TcpBusSettings? Tcp { get; private init; }

    public static BusSettings FromSerial(SerialBusSettings settings) => new() { Serial = settings };

    public static BusSettings FromTcp(TcpBusSettings settings) => new() { Tcp = settings };
}

/// <summary>
/// Parameters for a register read (pydoover <c>read_registers</c> /
/// <c>add_read_register_subscription</c> keyword arguments). The defaults mirror
/// pydoover: device 1, register type 4 (typically holding registers), address 0,
/// one register.
/// </summary>
public sealed class RegisterRange
{
    /// <summary>The modbus ID of the target device.</summary>
    public int ModbusId { get; set; } = 1;

    /// <summary>Register type (default 4 — typically holding registers).</summary>
    public int RegisterType { get; set; } = 4;

    /// <summary>The starting register address.</summary>
    public int StartAddress { get; set; }

    /// <summary>How many registers to read.</summary>
    public int NumRegisters { get; set; } = 1;

    /// <summary>
    /// Connection settings for the bus; <c>null</c> lets the sidecar use its
    /// default. Pass this to select a bus when several are configured.
    /// </summary>
    public BusSettings? Bus { get; set; }

    /// <summary>
    /// How many times the sidecar retries on failure. <c>0</c> fails fast — useful
    /// when a failure is expected and normal. <c>null</c> applies the sidecar's
    /// default.
    /// </summary>
    public int? Retries { get; set; }
}

/// <summary>
/// A client for the modbus-interface sidecar (<c>modbus_iface.modbusIface</c>,
/// default <c>127.0.0.1:50054</c>) — the equivalent of pydoover's
/// <c>ModbusInterface</c> (<c>docker/modbus/modbus_iface.py</c>).
/// <para>
/// Buses open on demand: each read/write carries its bus's connection settings,
/// so nothing needs pre-opening (the legacy <c>openBus</c> flow is kept only for
/// old sidecars). Where pydoover hands failed responses back to the caller as
/// <c>None</c>, this client raises them as typed exceptions.
/// </para>
/// </summary>
public sealed class ModbusClient : IDisposable
{
    /// <summary>The default modbus-interface endpoint.</summary>
    public const string DefaultUri = "http://127.0.0.1:50054";

    /// <summary>Health-check service name (pydoover <c>ModbusInterface.service_name</c>).</summary>
    public const string ServiceName = "doover.ModbusInterface";

    private readonly SharedGrpcChannel _shared;
    private readonly ILogger _logger;
    private readonly object _gate = new();

    /// <summary>
    /// Running read-register subscriptions (pydoover
    /// <c>subscription_tasks</c>), stopped by <see cref="Close"/>.
    /// </summary>
    private readonly List<SubscriptionHandle> _subscriptions = [];

    public ModbusClient(string? uri = null, ILogger? logger = null)
    {
        _logger = logger ?? DooverLog.For<ModbusClient>();
        _shared = new SharedGrpcChannel(uri ?? DefaultUri, ServiceName, logger: _logger);
    }

    private static Pb.modbusIface.modbusIfaceClient Client(Grpc.Net.Client.GrpcChannel channel) =>
        new(channel);

    /// <summary>One-shot <c>grpc.health.v1</c> probe (pydoover <c>health_check</c>).</summary>
    public Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default) =>
        _shared.HealthCheckAsync(cancellationToken);

    /// <summary>Poll until the sidecar reports healthy (pydoover <c>wait_until_healthy</c>).</summary>
    public Task WaitUntilHealthyAsync(
        TimeSpan? interval = null,
        CancellationToken cancellationToken = default) =>
        _shared.WaitUntilHealthyAsync(interval, cancellationToken);

    /// <summary>Stop all running read-register subscriptions (pydoover <c>close</c>).</summary>
    public void Close()
    {
        List<SubscriptionHandle> running;
        lock (_gate)
        {
            running = [.. _subscriptions];
            _subscriptions.Clear();
        }

        foreach (var subscription in running)
        {
            subscription.StopFromOwner();
        }
    }

    public void Dispose()
    {
        Close();
        _shared.Dispose();
    }

    /// <summary>
    /// Map a modbus <c>responseHeader</c> to a typed exception. (pydoover's
    /// <c>ModbusInterface.process_response</c> instead hands failed responses
    /// back as <c>None</c>; here failure throws.)
    /// </summary>
    private static void Check(Pb.responseHeader? header)
    {
        if (header is not null)
        {
            SharedGrpcChannel.CheckResponseHeader(
                header.Success,
                header.HasResponseCode ? header.ResponseCode : null,
                header.HasResponseMessage ? header.ResponseMessage : null);
        }
    }

    /// <summary>Liveness echo (pydoover <c>test_comms</c>).</summary>
    public async Task<string> TestCommsAsync(string message, CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).testCommsAsync(
                new Pb.testCommsRequest { Message = message }, options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.Response;
    }

    // -----------------------------------------------------------------------
    // Bus management
    // -----------------------------------------------------------------------

    /// <summary>
    /// Open a modbus bus; returns whether the sidecar reports success (pydoover
    /// <c>open_bus</c>).
    /// </summary>
    [Obsolete("Buses open on demand: pass BusSettings to the read/write calls instead.")]
    public async Task<bool> OpenBusAsync(
        string busId,
        BusSettings settings,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) =>
            {
                var request = new Pb.openBusRequest { BusId = busId };
                if (settings.Serial is { } serial)
                {
                    request.SerialSettings = serial.ToProto();
                }
                else if (settings.Tcp is { } tcp)
                {
                    request.EthernetSettings = tcp.ToProto();
                }

                return Client(channel).openBusAsync(request, options);
            },
            cancellationToken);
        return response.ResponseHeader?.Success ?? false;
    }

    /// <summary>
    /// Close a modbus bus; returns whether the sidecar reports success (pydoover
    /// <c>close_bus</c>).
    /// </summary>
    [Obsolete("Buses are pooled by the modbus sidecar and need no explicit closing.")]
    public async Task<bool> CloseBusAsync(string busId, CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).closeBusAsync(
                new Pb.closeBusRequest { BusId = busId }, options),
            cancellationToken);
        return response.ResponseHeader?.Success ?? false;
    }

    /// <summary>Whether a modbus bus is open (pydoover <c>fetch_bus_status</c>).</summary>
    public async Task<bool> FetchBusStatusAsync(
        string busId,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).busStatusAsync(
                new Pb.busStatusRequest { BusId = busId }, options),
            cancellationToken);

        // pydoover: response_header.success AND bus_status.open — a failed header
        // is a `false` status, not an error.
        var ok = response.ResponseHeader?.Success ?? false;
        return ok && (response.BusStatus?.Open ?? false);
    }

    /// <summary>
    /// List the sidecar's buses, as the raw proto statuses. (The <c>listBus</c>
    /// RPC; pydoover has no wrapper for it.)
    /// </summary>
    public async Task<IReadOnlyList<Pb.busStatus>> ListBusesAsync(
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) => Client(channel).listBusAsync(new Pb.listBusRequest(), options),
            cancellationToken);
        Check(response.ResponseHeader);
        return response.BusStatus.ToList();
    }

    // -----------------------------------------------------------------------
    // Register IO
    // -----------------------------------------------------------------------

    /// <summary>
    /// Read a range of registers (pydoover <c>read_registers</c>). Where pydoover
    /// returns <c>None</c> on a failed read, this throws.
    /// </summary>
    public async Task<IReadOnlyList<int>> ReadRegistersAsync(
        RegisterRange range,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) =>
            {
                var request = new Pb.readRegisterRequest
                {
                    BusId = string.Empty,
                    ModbusId = range.ModbusId,
                    RegisterType = range.RegisterType,
                    Address = range.StartAddress,
                    Count = range.NumRegisters,
                };

                ApplyBusSettings(range.Bus, s => request.SerialSettings = s, e => request.EthernetSettings = e);
                if (range.Retries is { } retries)
                {
                    request.Retries = retries;
                }

                return Client(channel).readRegistersAsync(request, options);
            },
            cancellationToken);
        Check(response.ResponseHeader);
        return response.Values.ToList();
    }

    /// <summary>
    /// Read a single register (pydoover <c>read_registers</c> with
    /// <c>num_registers=1</c>, which returns the scalar).
    /// </summary>
    public async Task<int> ReadRegisterAsync(
        RegisterRange range,
        CancellationToken cancellationToken = default)
    {
        var single = new RegisterRange
        {
            ModbusId = range.ModbusId,
            RegisterType = range.RegisterType,
            StartAddress = range.StartAddress,
            NumRegisters = 1,
            Bus = range.Bus,
            Retries = range.Retries,
        };

        var values = await ReadRegistersAsync(single, cancellationToken);
        return values.Count > 0
            ? values[0]
            : throw new DooverException("read_register: the sidecar returned no values");
    }

    /// <summary>
    /// Write values to registers starting at
    /// <see cref="RegisterRange.StartAddress"/> (pydoover
    /// <c>write_registers</c>; <see cref="RegisterRange.NumRegisters"/> is
    /// ignored — the value count determines how many registers are written).
    /// Where pydoover returns <c>False</c> on failure, this throws.
    /// </summary>
    public async Task WriteRegistersAsync(
        RegisterRange range,
        IReadOnlyList<int> values,
        CancellationToken cancellationToken = default)
    {
        var response = await _shared.CallAsync(
            (channel, options) =>
            {
                var request = new Pb.writeRegisterRequest
                {
                    BusId = string.Empty,
                    ModbusId = range.ModbusId,
                    RegisterType = range.RegisterType,
                    Address = range.StartAddress,
                };
                request.Values.AddRange(values);

                ApplyBusSettings(range.Bus, s => request.SerialSettings = s, e => request.EthernetSettings = e);
                if (range.Retries is { } retries)
                {
                    request.Retries = retries;
                }

                return Client(channel).writeRegistersAsync(request, options);
            },
            cancellationToken);
        Check(response.ResponseHeader);
    }

    // -----------------------------------------------------------------------
    // Read subscriptions
    // -----------------------------------------------------------------------

    /// <summary>
    /// Have the sidecar poll a register range every
    /// <paramref name="pollSeconds"/> seconds, yielding each result (pydoover
    /// <c>add_read_register_subscription</c>). A <c>null</c> element is a poll the
    /// sidecar reported as failed.
    /// <para>
    /// This is the raw stream: it ends when the sidecar closes it. Use
    /// <see cref="AddReadRegisterSubscription"/> for the reconnecting form.
    /// </para>
    /// </summary>
    public async IAsyncEnumerable<IReadOnlyList<int>?> SubscribeReadRegistersAsync(
        RegisterRange range,
        int pollSeconds,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var request = new Pb.readRegisterSubscriptionRequest
        {
            BusId = string.Empty,
            ModbusId = range.ModbusId,
            RegisterType = range.RegisterType,
            Address = range.StartAddress,
            Count = range.NumRegisters,
            PollSecs = pollSeconds,
        };
        ApplyBusSettings(range.Bus, s => request.SerialSettings = s, e => request.EthernetSettings = e);

        // A stream-lifetime channel of its own, mirroring pydoover's
        // per-subscription channel — with the stream keepalive settings, without
        // which a half-open connection surfaces nothing to the read loop and the
        // reconnect loop around it can never fire.
        using var channel = _shared.CreateStreamChannel();
        using var call = Client(channel).readRegisterSubscription(
            request, cancellationToken: cancellationToken);

        await foreach (var response in call.ResponseStream.ReadAllAsync(cancellationToken))
        {
            var success = response.ResponseHeader?.Success ?? false;
            _logger.LogDebug(
                "received modbus subscription result for modbus_id {ModbusId}, result={Success}",
                range.ModbusId,
                success);
            yield return success ? response.Values.ToList() : null;
        }
    }

    /// <summary>
    /// Start a background task that has the sidecar poll a register range every
    /// <paramref name="pollSeconds"/> seconds and invokes
    /// <paramref name="callback"/> with each result (pydoover
    /// <c>add_read_register_subscription</c> /
    /// <c>run_read_register_subscription_task</c>): the values on success,
    /// <c>null</c> for a failed read.
    /// <para>
    /// The subscription re-registers with the sidecar whenever the stream ends or
    /// errors (a sidecar restart, a connection drop), so callbacks keep flowing
    /// after a reconnect. Dispose the returned handle to stop just this
    /// subscription; <see cref="Close"/> stops all of them.
    /// </para>
    /// </summary>
    public SubscriptionHandle AddReadRegisterSubscription(
        RegisterRange range,
        int pollSeconds,
        Action<IReadOnlyList<int>?> callback)
    {
        SubscriptionHandle handle = null!;
        handle = new SubscriptionHandle(stopped =>
        {
            lock (_gate)
            {
                _subscriptions.Remove(stopped);
            }
        });

        // Read the token before starting the task: it is unavailable once the
        // handle is stopped, and a caller may stop it immediately.
        var token = handle.Token;
        lock (_gate)
        {
            _subscriptions.Add(handle);
        }

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await foreach (var values in SubscribeReadRegistersAsync(range, pollSeconds, token))
                    {
                        callback(values);
                    }

                    _logger.LogInformation(
                        "read register subscription for modbus_id {ModbusId} ended; re-registering",
                        range.ModbusId);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception e)
                {
                    _logger.LogError("error in read register subscription task: {Error}", e.Message);
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }, CancellationToken.None);

        return handle;
    }

    private static void ApplyBusSettings(
        BusSettings? bus,
        Action<Pb.serialBusSettings> setSerial,
        Action<Pb.ethernetBusSettings> setEthernet)
    {
        if (bus?.Serial is { } serial)
        {
            setSerial(serial.ToProto());
        }
        else if (bus?.Tcp is { } tcp)
        {
            setEthernet(tcp.ToProto());
        }
    }

    /// <summary>
    /// Combine two 16-bit words into one 32-bit value:
    /// <c>word1 + word2 * 65536</c> (pydoover
    /// <c>two_words_to_32bit_float</c> — the name is pydoover's; despite it, the
    /// result is the raw 32-bit integer, commonly reinterpreted by the caller).
    /// <paramref name="swap"/> exchanges the words first.
    /// </summary>
    public static uint TwoWordsTo32Bit(ushort word1, ushort word2, bool swap = false)
    {
        if (swap)
        {
            (word1, word2) = (word2, word1);
        }

        return word1 + (uint)word2 * 65536;
    }
}
