using System.Globalization;

namespace Doover.Docker;

/// <summary>Well-known channels (pydoover constants).</summary>
public static class DooverChannels
{
    public const string DeploymentConfig = "deployment_config";
    public const string TagValues = "tag_values";
    public const string UiState = "ui_state";
    public const string UiCmds = "ui_cmds";
    public const string UiSub = "dv-ui-sub";
    public const string Rpc = "dv-rpc";
    public const string Notifications = "notifications";
}

/// <summary>
/// Runtime options resolved from environment variables and command-line args
/// (pydoover <c>parse_args</c>): <c>--app-key</c>/<c>APP_KEY</c>,
/// <c>--dda-uri</c>/<c>DDA_URI</c>, <c>--plt-uri</c>/<c>PLT_URI</c>,
/// <c>--modbus-uri</c>/<c>MODBUS_URI</c>, <c>--config-fp</c>/<c>CONFIG_FP</c>,
/// <c>--healthcheck-port</c>/<c>HEALTHCHECK_PORT</c>,
/// <c>--remote-dev</c>/<c>REMOTE_DEV</c> (rewrites <c>localhost</c>/
/// <c>127.0.0.1</c> in every URI), <c>--debug</c>/<c>DEBUG=1</c>.
/// <para>Each CLI flag beats its environment variable, which beats the default.</para>
/// </summary>
public sealed class RunOptions
{
    public string DdaUri { get; set; } = "localhost:50051";

    public string PlatformUri { get; set; } = "localhost:50053";

    public string ModbusUri { get; set; } = "localhost:50054";

    public string AppKey { get; set; } = string.Empty;

    /// <summary>A config file to read instead of the <c>deployment_config</c> channel.</summary>
    public string? ConfigFilePath { get; set; }

    public int HealthcheckPort { get; set; } = HealthcheckServer.DefaultPort;

    public bool Debug { get; set; }

    /// <summary>How long to wait after a fatal loop error before exiting.</summary>
    public TimeSpan ErrorWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Resolve options from the process environment plus explicit args.</summary>
    public static RunOptions FromEnvironment(IEnumerable<string>? args = null)
    {
        var cli = new Dictionary<string, string>(StringComparer.Ordinal);
        var debugFlag = false;

        using (var it = (args ?? []).GetEnumerator())
        {
            while (it.MoveNext())
            {
                var arg = it.Current;
                if (arg == "--debug")
                {
                    debugFlag = true;
                }
                else if (arg.StartsWith("--", StringComparison.Ordinal) && it.MoveNext())
                {
                    // pydoover's argparse accepted both spellings of every flag
                    // (`--dda-uri` and `--dda_uri`), and device scripts use
                    // either; normalising here is what keeps both working.
                    cli[Normalise(arg[2..])] = it.Current;
                }
            }
        }

        var options = new RunOptions
        {
            DdaUri = Pick("dda_uri", "DDA_URI", "localhost:50051"),
            PlatformUri = Pick("plt_uri", "PLT_URI", "localhost:50053"),
            ModbusUri = Pick("modbus_uri", "MODBUS_URI", "localhost:50054"),
            AppKey = Pick("app_key", "APP_KEY", string.Empty),
            ConfigFilePath = Optional("config_fp", "CONFIG_FP"),
            Debug = debugFlag || Environment.GetEnvironmentVariable("DEBUG") == "1",
        };

        if (int.TryParse(
                Pick("healthcheck_port", "HEALTHCHECK_PORT", HealthcheckServer.DefaultPort.ToString(CultureInfo.InvariantCulture)),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var port))
        {
            options.HealthcheckPort = port;
        }

        if (Optional("remote_dev", "REMOTE_DEV") is { } host)
        {
            options.DdaUri = Rewrite(options.DdaUri, host);
            options.PlatformUri = Rewrite(options.PlatformUri, host);
            options.ModbusUri = Rewrite(options.ModbusUri, host);
        }

        return options;

        string Pick(string flag, string variable, string fallback) =>
            Optional(flag, variable) ?? fallback;

        string? Optional(string flag, string variable)
        {
            if (cli.TryGetValue(flag, out var value))
            {
                return value;
            }

            var fromEnvironment = Environment.GetEnvironmentVariable(variable);
            return string.IsNullOrEmpty(fromEnvironment) ? null : fromEnvironment;
        }

        static string Rewrite(string uri, string host) =>
            uri.Replace("localhost", host).Replace("127.0.0.1", host);

        static string Normalise(string name) => name.Replace('-', '_');
    }
}
