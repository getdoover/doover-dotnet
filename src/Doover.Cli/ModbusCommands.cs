using System.Text.Json.Nodes;
using Doover.Docker;
using Doover.Utils;

namespace Doover.Cli;

/// <summary>
/// <c>doover modbus &lt;command&gt;</c> — the modbus-interface half of
/// pydoover's CLI.
/// </summary>
internal static class ModbusCommands
{
    internal static IReadOnlyList<string> Names =>
    [
        "test_comms", "open_bus", "close_bus", "fetch_bus_status", "list_buses",
        "read_registers", "write_registers",
    ];

    internal static async Task<JsonNode?> RunAsync(
        string uri,
        string command,
        CommandLine args,
        CancellationToken cancellationToken)
    {
        using var client = new ModbusClient(uri);

        switch (command)
        {
            case "test_comms":
            {
                var message = args.Positionals.Count > 0
                    ? args.Positional(0, "message")
                    : "Hello from the doover CLI";
                args.RejectUnknownOptions();
                return JsonValue.Create(await client.TestCommsAsync(message, cancellationToken));
            }

            case "open_bus":
            {
                var busId = args.Positional(0, "bus id");
                var settings = ResolveBusSettings(args)
                    ?? throw new CommandLineException(
                        "open_bus needs bus settings: --port/--baud for serial, or --tcp with --ip/--tcp-port");
                args.RejectUnknownOptions();
#pragma warning disable CS0618 // The legacy flow is exactly what this command exposes.
                return JsonValue.Create(await client.OpenBusAsync(busId, settings, cancellationToken));
#pragma warning restore CS0618
            }

            case "close_bus":
            {
                var busId = args.Positional(0, "bus id");
                args.RejectUnknownOptions();
#pragma warning disable CS0618
                return JsonValue.Create(await client.CloseBusAsync(busId, cancellationToken));
#pragma warning restore CS0618
            }

            case "fetch_bus_status":
            {
                var busId = args.Positional(0, "bus id");
                args.RejectUnknownOptions();
                return JsonValue.Create(await client.FetchBusStatusAsync(busId, cancellationToken));
            }

            case "list_buses":
            {
                args.RejectUnknownOptions();
                var buses = await client.ListBusesAsync(cancellationToken);
                return new JsonArray(buses
                    .Select(bus => (JsonNode?)JsonUtil.Parse(bus.ToString()))
                    .ToArray());
            }

            case "read_registers":
            {
                var range = ResolveRange(args);
                args.RejectUnknownOptions();
                var values = await client.ReadRegistersAsync(range, cancellationToken);
                return new JsonArray(values.Select(v => (JsonNode?)v).ToArray());
            }

            case "write_registers":
            {
                var range = ResolveRange(args);
                var values = (args.GetInt32List("values")
                              ?? args.Positional(0, "value(s)")
                                  .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                  .Select(int.Parse)
                                  .ToList())
                    .ToList();
                args.RejectUnknownOptions();

                await client.WriteRegistersAsync(range, values, cancellationToken);
                return JsonValue.Create(true);
            }

            default:
                throw new CommandLineException(
                    $"unknown modbus command '{command}'. Available: {string.Join(", ", Names)}");
        }
    }

    private static RegisterRange ResolveRange(CommandLine args) => new()
    {
        ModbusId = (int)(args.GetInt64("modbus_id") ?? 1),
        RegisterType = (int)(args.GetInt64("register_type") ?? 4),
        StartAddress = (int)(args.GetInt64("start_address") ?? args.GetInt64("address") ?? 0),
        NumRegisters = (int)(args.GetInt64("num_registers") ?? args.GetInt64("count") ?? 1),
        Bus = ResolveBusSettings(args),
        Retries = (int?)args.GetInt64("retries"),
    };

    /// <summary>
    /// Build the per-request bus settings from the connection options, or
    /// <c>null</c> to let the sidecar use its default bus.
    /// </summary>
    private static BusSettings? ResolveBusSettings(CommandLine args)
    {
        if (args.HasFlag("tcp") || args.GetString("ip") is not null)
        {
            var tcp = new TcpBusSettings();
            if (args.GetString("ip") is { } ip)
            {
                tcp.Ip = ip;
            }

            if (args.GetInt64("tcp_port") is { } port)
            {
                tcp.Port = (int)port;
            }

            if (args.GetSingle("tcp_timeout") is { } timeout)
            {
                tcp.Timeout = timeout;
            }

            return BusSettings.FromTcp(tcp);
        }

        if (args.GetString("port") is null
            && args.GetInt64("baud") is null
            && args.GetString("method") is null)
        {
            return null;
        }

        var serial = new SerialBusSettings();
        if (args.GetString("port") is { } serialPort)
        {
            serial.Port = serialPort;
        }

        if (args.GetInt64("baud") is { } baud)
        {
            serial.Baud = (int)baud;
        }

        if (args.GetString("method") is { } method)
        {
            serial.Method = method;
        }

        if (args.GetInt64("data_bits") is { } dataBits)
        {
            serial.DataBits = (int)dataBits;
        }

        if (args.GetString("parity") is { } parity)
        {
            serial.Parity = parity;
        }

        if (args.GetInt64("stop_bits") is { } stopBits)
        {
            serial.StopBits = (int)stopBits;
        }

        if (args.GetSingle("serial_timeout") is { } serialTimeout)
        {
            serial.Timeout = serialTimeout;
        }

        return BusSettings.FromSerial(serial);
    }
}
