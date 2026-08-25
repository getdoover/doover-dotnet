using System.Text.Json.Nodes;
using Doover.Tags;
using Doover.Utils;

namespace Doover.Processor;

/// <summary>
/// How <see cref="ProcessorTags.CommitTagsAsync"/> decides what to write to
/// <em>logged history</em> (pydoover <c>LogMode</c>). The live aggregate always
/// tracks current values regardless of mode; <see cref="Never"/> is the one mode
/// that also suppresses logging a caller explicitly asked for.
/// </summary>
public enum LogMode
{
    /// <summary>
    /// Log the full app aggregate on every commit that has changes — every tag,
    /// changed or not. Dense history; the historical default.
    /// </summary>
    Always,

    /// <summary>Never write logged history. The live aggregate still updates.</summary>
    Never,

    /// <summary>Log only tags whose value differs from the stored value.</summary>
    OnlyChanged,

    /// <summary>
    /// Log every tag that was set this invocation, even when re-set to the same
    /// value — this captures "the app asserted this".
    /// </summary>
    OnlySet,
}

/// <summary>Options for <see cref="ProcessorTags.SetTag(string, JsonNode?, SetProcessorTagOptions)"/>.</summary>
public sealed class SetProcessorTagOptions
{
    /// <summary>
    /// Write under another app's key (which marks the commit as touching external
    /// tags, widening the published scope).
    /// </summary>
    public string? AppKey { get; set; }

    /// <summary>Request a logged data point for this update at commit time.</summary>
    public bool Log { get; set; }
}

/// <summary>
/// The faithful port of pydoover's <c>TagsManagerProcessor</c>: per-invocation
/// dirty/touched buffers over the seeded <c>tag_values</c> snapshot, flushed by a
/// single <see cref="CommitTagsAsync"/> at the end of the invocation.
/// <para>
/// This is deliberately its own type — the docker
/// <see cref="Doover.Tags.TagsRuntime"/> has loop-oriented buffering (max-age,
/// periodic log buckets, live tags) that has no meaning in a one-shot Lambda.
/// </para>
/// </summary>
public sealed class ProcessorTags
{
    private readonly IChannelBackend _backend;
    private readonly object _gate = new();

    /// <summary>
    /// The full <c>{app_key: {tag: value}}</c> payload, seeded from the token
    /// upgrade and mutated in place.
    /// </summary>
    private readonly JsonObject _tagValues;

    /// <summary>Tags whose value actually moved this invocation.</summary>
    private JsonObject _dirty = new();

    /// <summary>Every tag set this invocation, changed or not.</summary>
    private JsonObject _touched = new();

    private bool _updateTags;
    private bool _recordTagUpdate;
    private bool _updateExternalTags;
    private LogMode _logMode = LogMode.Always;

    public ProcessorTags(
        string appKey,
        IChannelBackend backend,
        ulong agentId,
        JsonNode? tagValues,
        bool recordTagUpdate)
    {
        AppKey = appKey;
        AgentId = agentId;
        _backend = backend;
        _tagValues = tagValues is JsonObject seeded
            ? (JsonObject)JsonUtil.Clone(seeded)!
            : new JsonObject();
        _recordTagUpdate = recordTagUpdate;
    }

    public string AppKey { get; }

    public ulong AgentId { get; }

    public LogMode LogMode
    {
        get
        {
            lock (_gate)
            {
                return _logMode;
            }
        }

        set
        {
            lock (_gate)
            {
                _logMode = value;
            }
        }
    }

    /// <summary>Read a tag from the in-memory payload, under this app's key.</summary>
    public JsonNode? GetTag(string key) => GetTag(AppKey, key);

    /// <summary>Read a tag under an explicit app key.</summary>
    public JsonNode? GetTag(string appKey, string key)
    {
        lock (_gate)
        {
            return JsonUtil.Clone(JsonUtil.GetPath(_tagValues, appKey, key));
        }
    }

    /// <summary>
    /// Set a tag under this app's key. Buffered; nothing is published until
    /// <see cref="CommitTagsAsync"/>.
    /// </summary>
    public void SetTag(string key, JsonNode? value) =>
        SetTag(key, value, new SetProcessorTagOptions());

    /// <summary>
    /// Set a tag with an explicit scope or log request — pydoover
    /// <c>TagsManagerProcessor.set_tag</c>. (Synchronous: unlike pydoover this
    /// does no I/O; only <see cref="CommitTagsAsync"/> talks to the API.)
    /// </summary>
    public void SetTag(string key, JsonNode? value, SetProcessorTagOptions options)
    {
        var appKey = options.AppKey ?? AppKey;
        lock (_gate)
        {
            var current = JsonUtil.GetPath(_tagValues, appKey, key);
            InsertNested(_touched, appKey, key, value);

            // Python compares `current == value` where a missing key reads as
            // None — so re-setting a missing tag to null is also "unchanged".
            if (JsonUtil.PythonEquals(current, value))
            {
                if (options.Log || _logMode == LogMode.OnlySet)
                {
                    _updateTags = true;
                    if (options.Log)
                    {
                        _recordTagUpdate = true;
                    }

                    if (appKey != AppKey)
                    {
                        _updateExternalTags = true;
                    }
                }

                return;
            }

            JsonUtil.GetOrAddObject(_tagValues, appKey)[key] = JsonUtil.Clone(value);
            InsertNested(_dirty, appKey, key, value);
            _updateTags = true;
            if (options.Log)
            {
                _recordTagUpdate = true;
            }

            if (appKey != AppKey)
            {
                _updateExternalTags = true;
            }
        }
    }

    /// <summary>
    /// Flush buffered changes back to the data API — the single write per
    /// invocation.
    /// <para>
    /// The aggregate carries the full current state (merge semantics) but is only
    /// pushed when a value actually moved; the logged message payload follows
    /// <see cref="LogMode"/>. <paramref name="recordLog"/> forces a logged
    /// message even when no set requested one (still subject to
    /// <see cref="LogMode.Never"/>).
    /// </para>
    /// </summary>
    public async Task CommitTagsAsync(
        bool recordLog = false,
        CancellationToken cancellationToken = default)
    {
        // Snapshot and reset under the lock; the awaits happen outside it.
        JsonNode? aggregateUpdate;
        JsonNode? logPayload;

        lock (_gate)
        {
            if (!_updateTags)
            {
                return;
            }

            // Python truthiness gates the whole update: an empty or null own
            // payload publishes nothing (`update = update and {...}`).
            JsonNode? update;
            if (_updateExternalTags)
            {
                update = IsFalsy(_tagValues) ? null : JsonUtil.Clone(_tagValues);
            }
            else
            {
                var own = JsonUtil.Get(_tagValues, AppKey);
                update = IsFalsy(own)
                    ? null
                    : new JsonObject { [AppKey] = JsonUtil.Clone(own) };
            }

            aggregateUpdate = _dirty.Count > 0 ? update : null;

            logPayload = (_recordTagUpdate || recordLog) && _logMode != LogMode.Never
                ? _logMode switch
                {
                    LogMode.Always => update,
                    LogMode.OnlyChanged => ScopePayload(_dirty, AppKey, _updateExternalTags),
                    LogMode.OnlySet => ScopePayload(_touched, AppKey, _updateExternalTags),
                    _ => null,
                }
                : null;

            _updateTags = false;
            _dirty = new JsonObject();
            _touched = new JsonObject();
        }

        if (aggregateUpdate is not null)
        {
            await _backend.UpdateChannelAggregateAsync(
                TagsRuntime.TagChannelName, aggregateUpdate, new AggregateOptions(), cancellationToken);
        }

        if (logPayload is not null)
        {
            await _backend.CreateMessageAsync(
                TagsRuntime.TagChannelName, logPayload, cancellationToken);
        }
    }

    /// <summary><c>buffer[appKey][key] = value</c> on a <c>{app_key: {tag: value}}</c> map.</summary>
    private static void InsertNested(JsonObject buffer, string appKey, string key, JsonNode? value) =>
        JsonUtil.GetOrAddObject(buffer, appKey)[key] = JsonUtil.Clone(value);

    /// <summary>Python-dict truthiness for tag payloads: null and empty object are falsy.</summary>
    private static bool IsFalsy(JsonNode? value) => value switch
    {
        null => true,
        JsonObject obj => obj.Count == 0,
        _ => false,
    };

    /// <summary>
    /// pydoover <c>_scope_payload</c>: trim a <c>{app_key: {tag: value}}</c>
    /// buffer to what this commit publishes — external keys only when explicitly
    /// written.
    /// </summary>
    private static JsonNode? ScopePayload(JsonObject source, string appKey, bool external)
    {
        if (external)
        {
            return source.Count == 0 ? null : JsonUtil.Clone(source);
        }

        var own = JsonUtil.Get(source, appKey);
        return IsFalsy(own) ? null : new JsonObject { [appKey] = JsonUtil.Clone(own) };
    }
}
