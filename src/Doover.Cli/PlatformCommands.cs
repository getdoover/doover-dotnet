using System.Text.Json.Nodes;
using Doover.Docker;
using Doover.Utils;

namespace Doover.Cli;

/// <summary>
/// <c>doover platform &lt;command&gt;</c> — the platform-interface half of
/// pydoover's CLI.
/// </summary>
internal static class PlatformCommands
{
    internal static IReadOnlyList<string> Names =>
    [
        "test_comms", "fetch_di", "fetch_ai", "fetch_do", "fetch_ao", "fetch_do_current",
        "set_do", "schedule_do", "set_ao", "schedule_ao", "fetch_system_voltage",
        "fetch_system_power", "fetch_system_temperature", "fetch_location",
        "fetch_immunity_seconds", "set_immunity_seconds", "fetch_wake_on_voltage",
        "set_wake_on_voltage", "fetch_wake_reason", "fetch_sleep_log",
        "fetch_sleep_log_interval", "set_sleep_log_interval", "schedule_shutdown",
        "schedule_startup", "fetch_io_table", "fetch_io_details", "sync_rtc",
        "fetch_di_events", "fetch_di_config", "set_di_config", "reboot", "shutdown",
    ];

    internal static async Task<JsonNode?> RunAsync(
        string uri,
        string command,
        CommandLine args,
        CancellationToken cancellationToken)
    {
        using var client = new PlatformClient(uri);

        IReadOnlyList<int> Pins(string what) =>
            args.GetInt32List("pins")
            ?? (args.Positionals.Count > 0
                ? args.Positionals[0]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(int.Parse)
                    .ToList()
                : throw new CommandLineException($"missing argument: {what}"));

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

            case "fetch_di":
            {
                var pins = Pins("pin(s)");
                args.RejectUnknownOptions();
                return BoolArray(await client.FetchDisAsync(pins, cancellationToken), pins);
            }

            case "fetch_ai":
            {
                var pins = Pins("pin(s)");
                args.RejectUnknownOptions();
                return FloatArray(await client.FetchAisAsync(pins, cancellationToken), pins);
            }

            case "fetch_do":
            {
                var pins = Pins("pin(s)");
                args.RejectUnknownOptions();
                return BoolArray(await client.FetchDosAsync(pins, cancellationToken), pins);
            }

            case "fetch_ao":
            {
                var pins = Pins("pin(s)");
                args.RejectUnknownOptions();
                return FloatArray(await client.FetchAosAsync(pins, cancellationToken), pins);
            }

            case "fetch_do_current":
            {
                var pins = Pins("pin(s)");
                args.RejectUnknownOptions();
                return FloatArray(await client.FetchDoCurrentAsync(pins, cancellationToken), pins);
            }

            case "set_do":
            {
                var pins = Pins("pin(s)");
                var values = BoolValues(args, 1);
                args.RejectUnknownOptions();
                return BoolArray(await client.SetDosAsync(pins, values, cancellationToken), pins);
            }

            case "schedule_do":
            {
                var pins = Pins("pin(s)");
                var values = BoolValues(args, 1);
                var inSeconds = (uint)(args.GetInt64("time_secs")
                    ?? long.Parse(args.Positional(2, "delay in seconds")));
                args.RejectUnknownOptions();
                return BoolArray(
                    await client.ScheduleDosAsync(pins, values, inSeconds, cancellationToken), pins);
            }

            case "set_ao":
            {
                var pins = Pins("pin(s)");
                var values = FloatValues(args, 1);
                args.RejectUnknownOptions();
                return FloatArray(await client.SetAosAsync(pins, values, cancellationToken), pins);
            }

            case "schedule_ao":
            {
                var pins = Pins("pin(s)");
                var values = FloatValues(args, 1);
                var inSeconds = (uint)(args.GetInt64("time_secs")
                    ?? long.Parse(args.Positional(2, "delay in seconds")));
                args.RejectUnknownOptions();
                return FloatArray(
                    await client.ScheduleAosAsync(pins, values, inSeconds, cancellationToken), pins);
            }

            case "fetch_system_voltage":
                args.RejectUnknownOptions();
                return Number(await client.FetchSystemVoltageAsync(cancellationToken));

            case "fetch_system_power":
                args.RejectUnknownOptions();
                return Number(await client.FetchSystemPowerAsync(cancellationToken));

            case "fetch_system_temperature":
                args.RejectUnknownOptions();
                return Number(await client.FetchSystemTemperatureAsync(cancellationToken));

            case "fetch_location":
            {
                args.RejectUnknownOptions();
                var location = await client.FetchLocationAsync(cancellationToken);
                return location is null
                    ? null
                    : new JsonObject
                    {
                        ["latitude"] = location.Latitude,
                        ["longitude"] = location.Longitude,
                        ["altitude_m"] = location.AltitudeMetres,
                        ["accuracy_m"] = location.AccuracyMetres,
                        ["speed_mps"] = location.SpeedMetresPerSecond,
                        ["heading_deg"] = location.HeadingDegrees,
                        ["sat_count"] = location.SatelliteCount,
                        ["timestamp"] = location.Timestamp,
                    };
            }

            case "fetch_immunity_seconds":
                args.RejectUnknownOptions();
                return Number(await client.FetchImmunitySecondsAsync(cancellationToken));

            case "set_immunity_seconds":
            {
                var seconds = (int)long.Parse(args.Positional(0, "immunity seconds"));
                args.RejectUnknownOptions();
                return Number(await client.SetImmunitySecondsAsync(seconds, cancellationToken));
            }

            case "fetch_wake_on_voltage":
                args.RejectUnknownOptions();
                return Number(await client.FetchWakeOnVoltageAsync(cancellationToken));

            case "set_wake_on_voltage":
            {
                var voltage = args.Positionals.Count > 0
                    ? float.Parse(args.Positional(0, "voltage"))
                    : (float?)null;
                args.RejectUnknownOptions();
                return Number(await client.SetWakeOnVoltageAsync(voltage, cancellationToken));
            }

            case "fetch_wake_reason":
                args.RejectUnknownOptions();
                return JsonValue.Create(await client.FetchWakeReasonAsync(cancellationToken));

            case "fetch_sleep_log":
            {
                var since = args.GetInt64("since") ?? 0;
                args.RejectUnknownOptions();
                var entries = await client.FetchSleepLogAsync(since, cancellationToken);
                return new JsonArray(entries
                    .Select(entry => (JsonNode?)JsonUtil.Parse(entry.ToString()))
                    .ToArray());
            }

            case "fetch_sleep_log_interval":
                args.RejectUnknownOptions();
                return Number(await client.FetchSleepLogIntervalAsync(cancellationToken));

            case "set_sleep_log_interval":
            {
                var interval = (int)long.Parse(args.Positional(0, "interval seconds"));
                args.RejectUnknownOptions();
                return Number(await client.SetSleepLogIntervalAsync(interval, cancellationToken));
            }

            case "schedule_shutdown":
            {
                var seconds = (uint)long.Parse(args.Positional(0, "delay in seconds"));
                args.RejectUnknownOptions();
                return Number(await client.ScheduleShutdownAsync(seconds, cancellationToken));
            }

            case "schedule_startup":
            {
                var seconds = (uint)long.Parse(args.Positional(0, "delay in seconds"));
                args.RejectUnknownOptions();
                return Number(await client.ScheduleStartupAsync(seconds, cancellationToken));
            }

            case "fetch_io_table":
                args.RejectUnknownOptions();
                return await client.FetchIoTableAsync(cancellationToken);

            case "fetch_io_details":
            {
                args.RejectUnknownOptions();
                var details = await client.FetchIoDetailsAsync(cancellationToken);
                return details is null ? null : IoDetailsJson(details);
            }

            case "sync_rtc":
                args.RejectUnknownOptions();
                await client.SyncRtcAsync(cancellationToken);
                return JsonValue.Create(true);

            case "reboot":
                args.RejectUnknownOptions();
                await client.RebootAsync(cancellationToken);
                return JsonValue.Create(true);

            case "shutdown":
                args.RejectUnknownOptions();
                await client.ShutdownAsync(cancellationToken);
                return JsonValue.Create(true);

            case "fetch_di_events":
            {
                var pin = (int)long.Parse(args.Positional(0, "pin"));
                var edge = args.GetString("edge") is { } text
                    ? EdgeExtensions.Parse(text)
                    : Edge.Rising;
                var includeSystemEvents = args.HasFlag("include_system_events");
                var eventsFrom = args.GetInt64("events_from") ?? 0;
                args.RejectUnknownOptions();

                var (synced, events) = await client.FetchDiEventsAsync(
                    pin, edge, includeSystemEvents, eventsFrom, cancellationToken);
                return new JsonObject
                {
                    ["events_synced"] = synced,
                    ["events"] = new JsonArray(events.Select(EventJson).ToArray()),
                };
            }

            case "fetch_di_config":
            {
                var pin = (int)long.Parse(args.Positional(0, "pin"));
                args.RejectUnknownOptions();
                var config = await client.FetchDiConfigAsync(pin, cancellationToken);
                return config is null ? null : JsonUtil.Parse(config.ToString());
            }

            case "set_di_config":
            {
                var pin = (int)long.Parse(args.Positional(0, "pin"));
                var update = new DiConfigUpdate
                {
                    PnpMode = args.GetBool("pnp_mode"),
                    IrqEdge = args.GetString("irq_edge") is { } text
                        ? EdgeExtensions.Parse(text)
                        : null,
                    DebounceMs = (int?)args.GetInt64("debounce_ms"),
                    WakeOnEvent = args.GetBool("wake_on_event"),
                };
                args.RejectUnknownOptions();

                var config = await client.SetDiConfigAsync(pin, update, cancellationToken);
                return config is null ? null : JsonUtil.Parse(config.ToString());
            }

            default:
                throw new CommandLineException(
                    $"unknown platform command '{command}'. Available: {string.Join(", ", Names)}");
        }
    }

    private static IReadOnlyList<bool> BoolValues(CommandLine args, int positional)
    {
        var text = args.GetString("values")
            ?? args.Positional(positional, "value(s)");
        return text
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part switch
            {
                "1" or "true" or "True" or "high" or "on" => true,
                "0" or "false" or "False" or "low" or "off" => false,
                _ => throw new CommandLineException($"'{part}' is not a boolean value"),
            })
            .ToList();
    }

    private static IReadOnlyList<float> FloatValues(CommandLine args, int positional)
    {
        var text = args.GetString("values") ?? args.Positional(positional, "value(s)");
        return text
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(float.Parse)
            .ToList();
    }

    /// <summary>
    /// Print pin-keyed results, which is what makes a multi-pin read readable —
    /// pydoover prints the bare list, so the list is kept alongside.
    /// </summary>
    private static JsonObject BoolArray(IReadOnlyList<bool> values, IReadOnlyList<int> pins) =>
        Keyed(values.Select(v => (JsonNode?)v).ToList(), pins);

    private static JsonObject FloatArray(IReadOnlyList<float> values, IReadOnlyList<int> pins) =>
        Keyed(values.Select(v => (JsonNode?)v).ToList(), pins);

    private static JsonObject Keyed(IReadOnlyList<JsonNode?> values, IReadOnlyList<int> pins)
    {
        var byPin = new JsonObject();
        for (var i = 0; i < values.Count && i < pins.Count; i++)
        {
            byPin[pins[i].ToString()] = JsonUtil.Clone(values[i]);
        }

        return new JsonObject
        {
            ["values"] = new JsonArray(values.Select(JsonUtil.Clone).ToArray()),
            ["by_pin"] = byPin,
        };
    }

    private static JsonNode? Number(float? value) => value is { } v ? JsonValue.Create(v) : null;

    private static JsonNode? Number(int? value) => value is { } v ? JsonValue.Create(v) : null;

    private static JsonNode? EventJson(PlatformEvent platformEvent) => new JsonObject
    {
        ["event_id"] = platformEvent.EventId,
        ["event"] = platformEvent.Event,
        ["pin"] = platformEvent.Pin,
        ["value"] = platformEvent.Value,
        ["time"] = platformEvent.Time,
        ["cm4_online"] = platformEvent.Cm4Online,
    };

    private static JsonObject IoDetailsJson(IoDetails details) => new()
    {
        ["devices"] = new JsonArray(details.Devices.Select(device => (JsonNode?)new JsonObject
        {
            ["name"] = device.Name,
            ["type"] = device.TypeName,
            ["index"] = device.Index,
            ["is_master"] = device.IsMaster,
            ["online"] = device.Online,
            ["channels"] = new JsonArray(device.Channels.Select(channel => (JsonNode?)new JsonObject
            {
                ["channel"] = channel.Channel,
                ["device_channel"] = channel.DeviceChannel,
                ["io_type"] = channel.IoType,
                ["kind"] = channel.Kind,
                ["units"] = channel.Units,
                ["supports_events"] = channel.SupportsEvents,
                ["supports_pulse_counter"] = channel.SupportsPulseCounter,
                ["supports_di_config"] = channel.SupportsDiConfig,
            }).ToArray()),
        }).ToArray()),
    };
}
