using System.Globalization;
using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Ui;

/// <summary>
/// A user command for one of this app's interactions, delivered to the
/// application's command handler.
/// </summary>
public sealed class UiCommand
{
    internal UiCommand(string name, JsonNode? value, ulong? messageId)
    {
        Name = name;
        Value = value;
        MessageId = messageId;
    }

    /// <summary>The interaction's element name (the RPC <c>method</c>).</summary>
    public string Name { get; }

    /// <summary>The commanded value (the RPC <c>request</c> payload).</summary>
    public JsonNode? Value { get; }

    /// <summary>
    /// The request message id (<c>null</c> for one-shot commands, which cannot
    /// be responded to).
    /// </summary>
    internal ulong? MessageId { get; }

    /// <summary>Whether this command targets the given element.</summary>
    public bool Is(UiElement element) => Name == element.Name;

    public bool? AsBool() => JsonUtil.AsBool(Value);

    public double? AsDouble() => JsonUtil.AsDouble(Value);

    public long? AsInt64() => JsonUtil.AsLong(Value);

    public string? AsString() => JsonUtil.AsString(Value);

    public override string ToString() => $"{Name} = {PythonJson.Dump(Value)}";
}

/// <summary>
/// UI runtime wiring — the port of pydoover's <c>UICommandsManager</c>
/// (<c>pydoover/ui/manager.py</c>) plus the <c>ui_state</c> publishing half of
/// <c>Application._setup</c>.
/// <para>Protocol, verified against pydoover:</para>
/// <list type="bullet">
/// <item><strong>Commands are RPC messages on <c>ui_cmds</c></strong>:
/// <c>UICommandsManager</c> extends <c>RPCManager</c>, so an incoming command is
/// a <c>MessageCreate</c>/<c>OneShotMessage</c> whose payload is
/// <c>{"type": "rpc", "method": &lt;interaction name&gt;, "request": &lt;value&gt;, …}</c>.
/// The interaction's default handler writes the value back into the
/// <c>ui_cmds</c> aggregate, records a <c>{"type": "log", …}</c> message, and the
/// manager then updates the request message with a <c>success</c>
/// status.</item>
/// <item><strong><c>AggregateUpdate</c>/<c>ChannelSync</c> events on
/// <c>ui_cmds</c></strong> only refresh the cached current values — they do NOT
/// dispatch commands.</item>
/// <item><strong><c>ui_state</c> publish</strong>: after setup, pydoover clears
/// then sets its subtree (<c>{"state": {"children": {app_key: null}}}</c>
/// followed by the schema) with <c>max_age_secs=-1</c>, with
/// <c>$config.app()</c> references resolved against the deployment config.
/// pydoover does this only for non-static UIs and never re-publishes; this
/// runtime additionally re-publishes whenever the serialized schema changes
/// after a main loop — a superset with identical wire behaviour when the app
/// never mutates its UI.</item>
/// </list>
/// </summary>
public sealed class UiRuntime
{
    /// <summary>The channel UI commands arrive on / values are written back to.</summary>
    public const string UiCmdsChannel = "ui_cmds";

    /// <summary>The channel the UI schema is published to.</summary>
    public const string UiStateChannel = "ui_state";

    private readonly IChannelBackend _backend;
    private readonly object _gate = new();

    /// <summary>This app's subtree of the <c>ui_cmds</c> aggregate.</summary>
    private JsonNode? _values = new JsonObject();

    private HashSet<string> _interactions = [];
    private string? _lastPublished;

    public UiRuntime(IChannelBackend backend, string appKey)
    {
        _backend = backend;
        AppKey = appKey;
    }

    public string AppKey { get; }

    /// <summary>
    /// Register the interaction names commands may target (pydoover
    /// <c>_set_interactions</c>, names only).
    /// </summary>
    public void SetInteractions(IEnumerable<string> names)
    {
        lock (_gate)
        {
            _interactions = names.ToHashSet();
        }
    }

    /// <summary>
    /// Process a <c>ui_cmds</c> event: aggregate updates refresh the cached
    /// values; message events that carry an RPC command for one of this app's
    /// interactions become a <see cref="UiCommand"/> for the runner to deliver.
    /// </summary>
    public UiCommand? HandleEvent(ChannelEvent channelEvent)
    {
        if (channelEvent.IsAggregateUpdate || channelEvent.IsChannelSync)
        {
            // pydoover `_on_aggregate_update`: values = aggregate.data[app_key]
            var values = JsonUtil.Get(channelEvent.AggregateData, AppKey);
            lock (_gate)
            {
                _values = JsonUtil.Clone(values) ?? new JsonObject();
            }

            return null;
        }

        if (!channelEvent.IsMessageCreate && !channelEvent.IsOneShot)
        {
            return null;
        }

        var data = channelEvent.MessageData;
        if (data is null || JsonUtil.GetString(data, "type") != "rpc")
        {
            return null;
        }

        if (JsonUtil.GetString(data, "method") is not { } method)
        {
            return null;
        }

        if (JsonUtil.GetString(data, "app_key") is { } target && target != AppKey)
        {
            return null;
        }

        lock (_gate)
        {
            if (!_interactions.Contains(method))
            {
                // No matching interaction — not our command (pydoover's
                // `_get_handler` KeyError path silently ignores it).
                return null;
            }
        }

        if (data is not JsonObject obj || !obj.TryGetPropertyValue("request", out var value))
        {
            return null;
        }

        var messageId = channelEvent.IsOneShot ? null : channelEvent.MessageId;
        return new UiCommand(method, JsonUtil.Clone(value), messageId);
    }

    /// <summary>
    /// The cached current value of an interaction from the <c>ui_cmds</c>
    /// aggregate (pydoover <c>UICommandsManager.get_value</c>, without the
    /// element-default fallback).
    /// </summary>
    public JsonNode? GetValue(string name)
    {
        lock (_gate)
        {
            return JsonUtil.Clone(JsonUtil.Get(_values, name));
        }
    }

    /// <summary>
    /// Write an interaction value back into the <c>ui_cmds</c> aggregate, and —
    /// when <paramref name="logUpdate"/> — record the pydoover
    /// <c>{"type": "log", "app_key", "key", "value"}</c> message (pydoover
    /// <c>UICommandsManager.set_value</c>).
    /// </summary>
    public async Task SetValueAsync(
        string name,
        JsonNode? value,
        bool logUpdate = true,
        CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject
        {
            [AppKey] = new JsonObject { [name] = JsonUtil.Clone(value) },
        };
        await _backend.UpdateChannelAggregateAsync(
            UiCmdsChannel, payload, new AggregateOptions(), cancellationToken);

        if (!logUpdate)
        {
            return;
        }

        var log = new JsonObject
        {
            ["type"] = "log",
            ["app_key"] = AppKey,
            ["key"] = name,
            ["value"] = JsonUtil.Clone(value),
        };
        await _backend.CreateMessageAsync(UiCmdsChannel, log, cancellationToken);
    }

    /// <summary>
    /// Update the command's request message with pydoover's <c>success</c>
    /// status payload. One-shot commands have no message to respond to (a no-op).
    /// </summary>
    public Task RespondSuccessAsync(UiCommand command, CancellationToken cancellationToken = default)
    {
        if (command.MessageId is not { } id)
        {
            return Task.CompletedTask;
        }

        var data = new JsonObject
        {
            ["status"] = new JsonObject { ["code"] = "success", ["message"] = null },
            ["response"] = new JsonObject(),
        };
        return _backend.UpdateMessageAsync(
            UiCmdsChannel, id, data, new UpdateMessageOptions(), cancellationToken);
    }

    /// <summary>Update the command's request message with pydoover's <c>error</c> status payload.</summary>
    public Task RespondErrorAsync(
        UiCommand command,
        string code,
        string message,
        CancellationToken cancellationToken = default)
    {
        if (command.MessageId is not { } id)
        {
            return Task.CompletedTask;
        }

        var data = new JsonObject
        {
            ["status"] = new JsonObject
            {
                ["code"] = "error",
                ["message"] = new JsonObject { ["code"] = code, ["message"] = message },
            },
            ["response"] = new JsonObject(),
        };
        return _backend.UpdateMessageAsync(
            UiCmdsChannel, id, data, new UpdateMessageOptions(), cancellationToken);
    }

    /// <summary>
    /// Publish the (config-resolved) schema to <c>ui_state</c> if it changed
    /// since the last publish.
    /// <para>
    /// Every publish is pydoover's double write — clear the app's subtree
    /// (<c>null</c>), then set it — so removed elements don't survive the
    /// aggregate merge. <c>max_age_secs = -1</c>, exactly as pydoover's
    /// <c>_setup</c>. Returns whether a publish happened.
    /// </para>
    /// </summary>
    public async Task<bool> PublishSchemaAsync(
        JsonNode? schema,
        CancellationToken cancellationToken = default)
    {
        var serialized = PythonJson.Dump(schema);
        lock (_gate)
        {
            if (_lastPublished == serialized)
            {
                return false;
            }
        }

        var options = new AggregateOptions { MaxAgeSecs = -1.0f };

        await _backend.UpdateChannelAggregateAsync(
            UiStateChannel, Wrap(null), options, cancellationToken);
        await _backend.UpdateChannelAggregateAsync(
            UiStateChannel, Wrap(JsonUtil.Clone(schema)), options, cancellationToken);

        lock (_gate)
        {
            _lastPublished = serialized;
        }

        return true;

        JsonObject Wrap(JsonNode? inner) => new()
        {
            ["state"] = new JsonObject
            {
                ["children"] = new JsonObject { [AppKey] = inner },
            },
        };
    }

    // -----------------------------------------------------------------------
    // $config.app() reference resolution (pydoover ui/declarative.py
    // `_resolve_config_refs`)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Recursively resolve <c>$config.app().KEY[:type[:default]]</c> references
    /// in a UI schema against the deployment config object — the runtime half of
    /// pydoover <c>UI.to_schema(resolve_config=True)</c>.
    /// </summary>
    public static JsonNode? ResolveConfigRefs(JsonNode? value, JsonNode? config)
    {
        switch (value)
        {
            case JsonObject obj:
            {
                var resolved = new JsonObject();
                foreach (var (key, child) in obj)
                {
                    resolved[key] = ResolveConfigRefs(child, config);
                }

                return resolved;
            }

            case JsonArray array:
                return new JsonArray(array.Select(item => ResolveConfigRefs(item, config)).ToArray());

            default:
                if (JsonUtil.AsString(value) is { } text && text.Contains("$config.app()."))
                {
                    return ResolveSingleRef(text, config);
                }

                return JsonUtil.Clone(value);
        }
    }

    /// <summary>
    /// Hand-rolled equivalent of pydoover's
    /// <c>re.fullmatch(r"\$config\.app\(\)\.(\w+)(?::(\w+))?(?::(.+))?", value)</c>:
    /// a non-matching string is returned unchanged.
    /// </summary>
    internal static JsonNode? ResolveSingleRef(string text, JsonNode? config)
    {
        const string prefix = "$config.app().";
        if (!text.StartsWith(prefix, StringComparison.Ordinal))
        {
            return JsonValue.Create(text);
        }

        var rest = text[prefix.Length..];
        var keyLength = rest.TakeWhile(IsWordChar).Count();
        if (keyLength == 0)
        {
            return JsonValue.Create(text);
        }

        var key = rest[..keyLength];
        var tail = rest[keyLength..];

        string? typeHint = null;
        string? declaredDefault = null;

        if (tail.Length > 0)
        {
            if (tail[0] != ':')
            {
                return JsonValue.Create(text);
            }

            var afterColon = tail[1..];
            var hintLength = afterColon.TakeWhile(IsWordChar).Count();
            if (hintLength == 0)
            {
                return JsonValue.Create(text);
            }

            typeHint = afterColon[..hintLength];
            var remainder = afterColon[hintLength..];
            if (remainder.Length > 0)
            {
                if (remainder[0] != ':' || remainder.Length == 1)
                {
                    // The regex's `(.+)` needs at least one character.
                    return JsonValue.Create(text);
                }

                // `.+` is greedy: the whole remainder — including any further
                // colons (the doubled ":boolean:false:boolean:false" quirk) — is
                // the default.
                declaredDefault = remainder[1..];
            }
        }

        // The raw value: the config's, else the (string) default from the
        // reference itself.
        var fromConfig = JsonUtil.Get(config, key);
        JsonNode? raw = fromConfig is not null
            ? JsonUtil.Clone(fromConfig)
            : declaredDefault is not null
                ? JsonValue.Create(declaredDefault)
                : null;

        if (raw is null)
        {
            return null;
        }

        switch (typeHint)
        {
            case "boolean":
            {
                if (JsonUtil.AsBool(raw) is { } flag)
                {
                    return JsonValue.Create(flag);
                }

                var asText = PythonStringOf(raw).ToLowerInvariant();
                return JsonValue.Create(asText is "true" or "1" or "yes");
            }

            case "number":
            {
                if (JsonUtil.IsNumber(raw))
                {
                    return raw;
                }

                // pydoover: float(raw) if "." in str(raw) else int(raw), falling
                // back to raw on failure.
                var asText = PythonStringOf(raw);
                if (asText.Contains('.'))
                {
                    return double.TryParse(asText, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                        ? JsonUtil.Number(d)
                        : raw;
                }

                return long.TryParse(asText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)
                    ? JsonUtil.Number(l)
                    : raw;
            }

            case "string":
                return JsonValue.Create(PythonStringOf(raw));

            default:
                return raw;
        }
    }

    private static bool IsWordChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    /// <summary>Python's <c>str()</c> of a JSON scalar, for the coercion paths above.</summary>
    private static string PythonStringOf(JsonNode? value) => value switch
    {
        null => "None",
        _ => value.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.String => JsonUtil.AsString(value) ?? string.Empty,
            System.Text.Json.JsonValueKind.True => "True",
            System.Text.Json.JsonValueKind.False => "False",
            System.Text.Json.JsonValueKind.Null => "None",
            _ => PythonJson.Dump(value),
        },
    };
}
