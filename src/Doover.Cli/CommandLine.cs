using System.Globalization;
using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Cli;

/// <summary>
/// A small argument parser built to keep pydoover's exact command surface.
/// <para>
/// It is hand-rolled rather than delegating to a parsing library for one reason:
/// the contract is "anything pydoover's argparse accepted still parses", which
/// means snake_case names with kebab-case aliases, options that are accepted and
/// deliberately ignored, and no reformatting of what a caller already types.
/// Encoding that in a general-purpose parser's model costs more than the parsing
/// itself.
/// </para>
/// </summary>
internal sealed class CommandLine
{
    private readonly Dictionary<string, string?> _options = new(StringComparer.Ordinal);
    private readonly List<string> _positionals = [];
    private readonly HashSet<string> _read = new(StringComparer.Ordinal);

    private CommandLine()
    {
    }

    /// <summary>
    /// Options pydoover exposed that no longer select anything here — the Rust
    /// and C# clients dial on demand, take their service name from the compiled-in
    /// proto, and always emit JSON. Accepted and ignored so existing device
    /// scripts keep parsing.
    /// </summary>
    private static readonly HashSet<string> IgnoredValueOptions = new(StringComparer.Ordinal)
    {
        "service_name", "dda_timeout", "max_conn_attempts",
        "time_between_connection_attempts", "timeout", "config", "files",
    };

    private static readonly HashSet<string> IgnoredFlags = new(StringComparer.Ordinal)
    {
        "json", "enable_traceback",
    };

    /// <summary>
    /// Options that are flags rather than name/value pairs. Anything else
    /// consumes the following token, or an <c>=</c>-joined value.
    /// </summary>
    private static readonly HashSet<string> KnownFlags = new(StringComparer.Ordinal)
    {
        "debug", "include_aggregate", "replace_data", "clear_attachments", "save_log",
        "suppress_response", "no_print", "swap", "include_system_events", "pnp_mode",
        "wake_on_event", "tcp",
    };

    internal string? Section { get; private set; }

    internal string? Command { get; private set; }

    internal bool Debug { get; private set; }

    internal IReadOnlyList<string> Positionals => _positionals;

    /// <summary>
    /// Parse <c>doover [global options] &lt;section&gt; &lt;command&gt; [args]</c>.
    /// Global options may appear anywhere, as they could with argparse.
    /// </summary>
    internal static CommandLine Parse(string[] args)
    {
        var parsed = new CommandLine();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (parsed.Section is null)
                {
                    parsed.Section = Normalise(arg);
                }
                else if (parsed.Command is null)
                {
                    parsed.Command = Normalise(arg);
                }
                else
                {
                    parsed._positionals.Add(arg);
                }

                continue;
            }

            var body = arg[2..];
            string? inlineValue = null;
            var equals = body.IndexOf('=');
            if (equals >= 0)
            {
                inlineValue = body[(equals + 1)..];
                body = body[..equals];
            }

            var name = Normalise(body);

            if (name == "shell")
            {
                // pydoover's --shell existed only to amortise Python's ~0.8 s
                // interpreter startup across calls, which this binary doesn't pay.
                // Callers that probe for it (doover-cockpit's shell transport)
                // treat the rejection as "unsupported" and fall back to one-off
                // spawns — which against this binary is the faster path anyway.
                throw new CommandLineException(
                    "--shell is not supported: this client starts fast enough that "
                    + "batching calls through a shell is slower than spawning it per call");
            }

            if (name == "debug")
            {
                parsed.Debug = true;
                continue;
            }

            if (IgnoredFlags.Contains(name))
            {
                continue;
            }

            if (KnownFlags.Contains(name) && inlineValue is null)
            {
                parsed._options[name] = null;
                continue;
            }

            var value = inlineValue ?? (i + 1 < args.Length ? args[++i] : null);
            if (value is null)
            {
                throw new CommandLineException($"--{body} needs a value");
            }

            if (!IgnoredValueOptions.Contains(name))
            {
                parsed._options[name] = value;
            }
        }

        return parsed;
    }

    /// <summary>pydoover accepted both spellings everywhere; one canonical form here.</summary>
    private static string Normalise(string name) => name.Replace('-', '_');

    internal bool HasFlag(string name)
    {
        _read.Add(name);
        return _options.ContainsKey(name);
    }

    internal string? GetString(string name)
    {
        _read.Add(name);
        return _options.TryGetValue(name, out var value) ? value : null;
    }

    internal string RequireString(string name) =>
        GetString(name) ?? throw new CommandLineException($"--{name.Replace('_', '-')} is required");

    internal long? GetInt64(string name) =>
        GetString(name) is { } text
            ? long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value
                : throw new CommandLineException($"--{name.Replace('_', '-')} must be an integer")
            : null;

    internal ulong? GetUInt64(string name) =>
        GetString(name) is { } text
            ? ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value
                : throw new CommandLineException($"--{name.Replace('_', '-')} must be an integer")
            : null;

    internal float? GetSingle(string name) =>
        GetString(name) is { } text
            ? float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value
                : throw new CommandLineException($"--{name.Replace('_', '-')} must be a number")
            : null;

    /// <summary>
    /// A comma-separated integer list, as pydoover's <c>nargs="+"</c> arguments
    /// accepted (and as a repeated option would spell).
    /// </summary>
    internal IReadOnlyList<int>? GetInt32List(string name) =>
        GetString(name) is { } text
            ? text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(part => int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                    ? value
                    : throw new CommandLineException($"--{name.Replace('_', '-')} must be a comma-separated integer list"))
                .ToList()
            : null;

    internal IReadOnlyList<string>? GetStringList(string name) =>
        GetString(name) is { } text
            ? text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            : null;

    internal bool? GetBool(string name) => GetString(name) switch
    {
        null => HasFlag(name) ? true : null,
        "true" or "1" or "yes" => true,
        "false" or "0" or "no" => false,
        var other => throw new CommandLineException(
            $"--{name.Replace('_', '-')} must be true or false, got '{other}'"),
    };

    /// <summary>
    /// A unix-millisecond stamp or an ISO-8601 datetime, as pydoover's
    /// <c>datetime.fromisoformat</c>-typed arguments accepted.
    /// </summary>
    internal ulong? GetTimestampMs(string name)
    {
        if (GetString(name) is not { } text)
        {
            return null;
        }

        if (ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var millis))
        {
            return millis;
        }

        if (DateTimeOffset.TryParse(
                text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return (ulong)parsed.ToUnixTimeMilliseconds();
        }

        throw new CommandLineException(
            $"--{name.Replace('_', '-')} must be unix milliseconds or an ISO-8601 datetime");
    }

    /// <summary>A positional argument, by index.</summary>
    internal string Positional(int index, string what) =>
        index < _positionals.Count
            ? _positionals[index]
            : throw new CommandLineException($"missing argument: {what}");

    /// <summary>A positional JSON object argument, e.g. <c>'{"level": 42}'</c>.</summary>
    internal JsonNode? PositionalJson(int index, string what)
    {
        var text = Positional(index, what);
        try
        {
            return JsonUtil.Parse(text);
        }
        catch (DooverJsonException e)
        {
            throw new CommandLineException($"{what} is not valid JSON: {e.Message}");
        }
    }

    /// <summary>
    /// Complain about options this command never looked at — a typo in a device
    /// script should fail loudly rather than be silently dropped.
    /// </summary>
    internal void RejectUnknownOptions()
    {
        var unknown = _options.Keys.Where(key => !_read.Contains(key)).ToList();
        if (unknown.Count > 0)
        {
            throw new CommandLineException(
                $"unknown option(s) for this command: {string.Join(", ", unknown.Select(k => "--" + k.Replace('_', '-')))}");
        }
    }
}

/// <summary>A usage error: reported to stderr with a nonzero exit, no stack trace.</summary>
internal sealed class CommandLineException : Exception
{
    internal CommandLineException(string message) : base(message)
    {
    }
}
