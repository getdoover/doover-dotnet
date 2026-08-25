using System.Text.Json.Nodes;
using Doover;
using Doover.Utils;
using Microsoft.Extensions.Logging;

namespace Doover.Cli;

/// <summary>
/// <c>doover</c> — the .NET counterpart of the pydoover CLI: a thin shell over
/// the three device-sidecar gRPC interfaces.
/// <code>
/// doover device_agent &lt;cmd&gt; [args...]
/// doover platform     &lt;cmd&gt; [args...]
/// doover modbus       &lt;cmd&gt; [args...]
/// </code>
/// <para>
/// Subcommand and argument names match pydoover's (snake_case, with kebab-case
/// accepted everywhere), so existing device scripts keep working. Results print
/// as JSON on stdout; errors go to stderr with a nonzero exit.
/// </para>
/// </summary>
internal static class Program
{
    private const string DefaultDdaUri = "localhost:50051";
    private const string DefaultPlatformUri = "localhost:50053";
    private const string DefaultModbusUri = "localhost:50054";

    /// <summary>
    /// The app key stamped into request headers. It matches the key pydoover's
    /// CLI hardcoded — it identifies the writer to the agent and the cloud, so
    /// keeping it means anything filtering on <c>app_id</c> doesn't care which
    /// binary ran.
    /// </summary>
    private const string DefaultAppKey = "pydoover-cli";

    internal static async Task<int> Main(string[] args)
    {
        using var interrupt = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            // Stream commands (listen_channel) exit cleanly on Ctrl-C rather than
            // dumping a cancellation stack.
            e.Cancel = true;
            interrupt.Cancel();
        };

        return await RunAsync(args, Console.Out, Console.Error, interrupt.Token);
    }

    /// <summary>
    /// The whole CLI, over injected writers: everything <see cref="Main"/> does
    /// except installing the Ctrl-C handler. Split out so tests can drive real
    /// commands against a fake sidecar and read what a user would see, without
    /// reaching for process-global console state.
    /// </summary>
    internal static async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage(stdout);
            return args.Length == 0 ? 1 : 0;
        }

        CommandLine parsed;
        try
        {
            parsed = CommandLine.Parse(args);
        }
        catch (CommandLineException e)
        {
            stderr.WriteLine($"Error: {e.Message}");
            return 1;
        }

        if (parsed.Debug)
        {
            DooverLog.Factory = new ConsoleLoggerFactory(LogLevel.Debug);
        }

        try
        {
            var result = await DispatchAsync(parsed, stdout, cancellationToken);
            if (result is not null)
            {
                stdout.WriteLine(PythonJson.Dump(result));
            }

            return 0;
        }
        catch (CommandLineException e)
        {
            stderr.WriteLine($"Error: {e.Message}");
            return 1;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception e)
        {
            // Also print the innermost cause — "transport error" alone doesn't say
            // the sidecar is unreachable, the underlying socket error does.
            var root = e;
            while (root.InnerException is { } inner)
            {
                root = inner;
            }

            stderr.WriteLine(
                ReferenceEquals(root, e)
                    ? $"Error: {e.Message}"
                    : $"Error: {e.Message} ({root.Message})");
            return 1;
        }
    }

    private static Task<JsonNode?> DispatchAsync(
        CommandLine parsed,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        var command = parsed.Command
            ?? throw new CommandLineException("missing command; run `doover --help`");

        switch (parsed.Section)
        {
            case "device_agent":
                return DeviceAgentCommands.RunAsync(
                    Resolve(parsed.GetString("dda_uri"), "DDA_URI", DefaultDdaUri),
                    Resolve(parsed.GetString("app_key"), "APP_KEY", DefaultAppKey),
                    command,
                    parsed,
                    stdout,
                    cancellationToken);

            case "platform":
                return PlatformCommands.RunAsync(
                    Resolve(parsed.GetString("plt_uri"), "PLT_URI", DefaultPlatformUri),
                    command,
                    parsed,
                    cancellationToken);

            case "modbus":
                return ModbusCommands.RunAsync(
                    Resolve(parsed.GetString("modbus_uri"), "MODBUS_URI", DefaultModbusUri),
                    command,
                    parsed,
                    cancellationToken);

            default:
                throw new CommandLineException(
                    $"unknown section '{parsed.Section}'. Available: device_agent, platform, modbus");
        }
    }

    /// <summary>A CLI flag beats its environment variable, which beats the default.</summary>
    private static string Resolve(string? flag, string variable, string fallback)
    {
        if (!string.IsNullOrEmpty(flag))
        {
            return flag;
        }

        var fromEnvironment = Environment.GetEnvironmentVariable(variable);
        return string.IsNullOrEmpty(fromEnvironment) ? fallback : fromEnvironment;
    }

    private static void PrintUsage(TextWriter stdout)
    {
        stdout.WriteLine(
            """
            doover — interact with the Doover device sidecars over gRPC.

            Usage:
              doover device_agent <command> [args...]
              doover platform     <command> [args...]
              doover modbus       <command> [args...]

            Global options:
              --dda-uri <uri>      Device agent gRPC URI      [env: DDA_URI]     (default localhost:50051)
              --plt-uri <uri>      Platform interface URI     [env: PLT_URI]     (default localhost:50053)
              --modbus-uri <uri>   Modbus interface URI       [env: MODBUS_URI]  (default localhost:50054)
              --app-key <key>      App key in request headers [env: APP_KEY]     (default pydoover-cli)
              --debug              Verbose logging on stderr

            Command names and arguments match pydoover's; kebab-case is accepted
            everywhere snake_case is. Results print as JSON on stdout.
            """);

        stdout.WriteLine();
        stdout.WriteLine($"device_agent: {string.Join(", ", DeviceAgentCommands.Names)}");
        stdout.WriteLine();
        stdout.WriteLine($"platform:     {string.Join(", ", PlatformCommands.Names)}");
        stdout.WriteLine();
        stdout.WriteLine($"modbus:       {string.Join(", ", ModbusCommands.Names)}");
    }
}
