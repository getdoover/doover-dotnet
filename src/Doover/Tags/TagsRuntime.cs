using System.Diagnostics;
using System.Text.Json.Nodes;
using Doover.Docker;
using Doover.Utils;
using Microsoft.Extensions.Logging;

namespace Doover.Tags;

/// <summary>Options for a tag write (pydoover <c>set_tags</c> keyword args).</summary>
public sealed class SetTagOptions
{
    /// <summary>Skip the write when the value matches the cached + pending state.</summary>
    public bool OnlyIfChanged { get; set; } = true;

    /// <summary>Publish immediately instead of waiting for the end-of-loop commit.</summary>
    public bool Flush { get; set; }

    /// <summary>
    /// Record this update as a logged data point at the end of this loop rather
    /// than waiting for the 15-minute periodic log flush.
    /// </summary>
    public bool Log { get; set; }
}

/// <summary>A tag subscription callback: the path, and the changed subtree from the update diff.</summary>
public delegate void TagCallback(KeyPath path, JsonNode? value);

/// <summary>
/// The port of pydoover's <c>TagsManagerDocker</c>.
/// <para>
/// Tags live in the <c>tag_values</c> channel aggregate, namespaced per app:
/// <c>{&lt;app_key&gt;: {&lt;tag&gt;: value}}</c>. Writes are buffered per loop
/// iteration and flushed once by the runner
/// (<see cref="CommitTagsAsync"/>), with the publish max-age driven by whether
/// anyone actually has the app open. Live tags are additionally streamed as
/// one-shot messages while a user watches them.
/// </para>
/// <para>
/// All state sits behind one lock, and the lock is never held across an await.
/// </para>
/// </summary>
public sealed class TagsRuntime
{
    /// <summary>The channel persisted tag values live on.</summary>
    public const string TagChannelName = "tag_values";

    /// <summary>The channel live tags are streamed to as one-shots.</summary>
    public const string LiveTagChannelName = "tag_values";

    /// <summary>Per-device observation channel (the <c>dv-ui-sub</c> bucket layout).</summary>
    public const string UiSubChannelName = "dv-ui-sub";

    /// <summary>
    /// Claims older than this are treated as dropped (the customer site
    /// re-stamps every 120 s while a tab is visible).
    /// </summary>
    public const double UiSubFreshMs = 120_000.0;

    /// <summary>Default aggregate max-age when nobody has the app open (15 min).</summary>
    public const float TagCloudMaxAge = 60.0f * 15.0f;

    /// <summary>Aggregate max-age while a user has the app open.</summary>
    public const float TagObservedMaxAge = 3.0f;

    private readonly DeviceAgentClient _client;
    private readonly ILogger _logger;
    private readonly TimeSpan _logInterval = TimeSpan.FromSeconds(TagCloudMaxAge);
    private readonly object _gate = new();

    // -- state, all guarded by _gate --

    /// <summary>
    /// Cached <c>tag_values</c> aggregate, kept current by the channel
    /// subscription and by applying our own flushes.
    /// </summary>
    private JsonNode? _tagValues = new JsonObject();

    /// <summary>Buffered writes awaiting the end-of-loop flush.</summary>
    private JsonNode? _pendingAggregate = new JsonObject();

    /// <summary>Changes awaiting the periodic (15-min) log flush.</summary>
    private JsonNode? _pendingLog = new JsonObject();

    /// <summary>Changes promoted to logging at the end of this loop.</summary>
    private JsonNode? _pendingImmediateLog = new JsonObject();

    private bool _dirty;
    private long _lastLogFlushTicks = -1;
    private List<KeyPath> _liveTagKeys = [];
    private JsonNode? _uiSub = new JsonObject();
    private readonly List<(KeyPath Path, TagCallback Callback)> _subscriptions = [];

    /// <summary>
    /// <c>log_on</c> triggers per tag path, evaluated on every single-tag set
    /// (pydoover keeps the equivalent state on the <c>Tags</c> instance).
    /// </summary>
    private readonly List<(KeyPath Path, TriggerSet Triggers)> _logTriggers = [];

    public TagsRuntime(DeviceAgentClient client, string appKey, ILogger? logger = null)
    {
        _client = client;
        AppKey = appKey;
        _logger = logger ?? DooverLog.For<TagsRuntime>();
    }

    public string AppKey { get; }

    /// <summary>
    /// Register the <c>tag_values</c> + <c>dv-ui-sub</c> subscriptions and wait
    /// for their initial sync (pydoover <c>TagsManagerDocker.setup</c>).
    /// </summary>
    public async Task SetupAsync(SubscriptionHub hub, CancellationToken cancellationToken = default)
    {
        hub.Subscribe(
            TagChannelName,
            EventSubscriptions.AggregateUpdate | EventSubscriptions.ChannelSync,
            channelEvent =>
            {
                if (channelEvent.IsChannelSync)
                {
                    OnTagSync(channelEvent);
                }
                else
                {
                    OnTagUpdate(channelEvent);
                }
            });

        hub.Subscribe(
            UiSubChannelName,
            EventSubscriptions.AggregateUpdate | EventSubscriptions.ChannelSync,
            channelEvent =>
            {
                if (channelEvent.AggregateData is { } data)
                {
                    lock (_gate)
                    {
                        _uiSub = JsonUtil.Clone(data);
                    }
                }
            });

        await hub.WaitForChannelsSyncAsync(
            [TagChannelName, UiSubChannelName],
            TimeSpan.FromSeconds(10),
            cancellationToken);
    }

    private void OnTagSync(ChannelEvent channelEvent)
    {
        lock (_gate)
        {
            _tagValues = JsonUtil.Clone(channelEvent.AggregateData) ?? new JsonObject();
        }
    }

    private void OnTagUpdate(ChannelEvent channelEvent)
    {
        if (channelEvent.AggregateData is not { } newValues)
        {
            return;
        }

        // Compute what changed, refresh the cache, then notify subscribers
        // outside the lock.
        List<(KeyPath Path, TagCallback Callback, JsonNode? Value)> matches;
        lock (_gate)
        {
            var diff = Diff.Generate(_tagValues, newValues, doDelete: false);
            _tagValues = JsonUtil.Clone(newValues);
            if (diff is not JsonObject { Count: > 0 })
            {
                return;
            }

            matches = _subscriptions
                .Where(s => s.Path.ExistsIn(diff))
                .Select(s => (s.Path, s.Callback, JsonUtil.Clone(s.Path.Lookup(diff))))
                .ToList();
        }

        foreach (var (path, callback, value) in matches)
        {
            try
            {
                callback(path, value);
            }
            catch (Exception e)
            {
                _logger.LogError("tag subscription for '{Path}' threw: {Error}", path, e.Message);
            }
        }
    }

    /// <summary>
    /// Register a callback for updates to a tag path, scoped under
    /// <paramref name="appKey"/> (pass this app's key for own tags, an empty
    /// string for global paths).
    /// </summary>
    public void SubscribeToTag(string appKey, string key, TagCallback callback)
    {
        var path = KeyPath.Scoped(appKey, key);
        lock (_gate)
        {
            _subscriptions.RemoveAll(s => s.Path.Equals(path));
            _subscriptions.Add((path, callback));
        }
    }

    /// <summary>
    /// Register <c>log_on</c> triggers for a tag path (called for every declared
    /// tag with triggers when a collection attaches).
    /// <para>
    /// The declared default is the <c>prev</c> fallback during evaluation,
    /// mirroring pydoover <c>Tags._get_tag_value</c>. Re-registering a path
    /// replaces its triggers and resets their state.
    /// </para>
    /// </summary>
    public void RegisterLogTriggers(
        string appKey,
        string key,
        IReadOnlyList<LogTrigger> triggers,
        JsonNode? declaredDefault,
        bool hasDefault)
    {
        var path = KeyPath.Scoped(appKey, key);
        lock (_gate)
        {
            _logTriggers.RemoveAll(t => t.Path.Equals(path));
            _logTriggers.Add((path, new TriggerSet(triggers, declaredDefault, hasDefault)));
        }
    }

    /// <summary>
    /// Evaluate the registered triggers for one tag path against an incoming
    /// value — pydoover <c>Tags._set_tag_value</c>: <c>prev</c> is the current
    /// cached + pending value, falling back to the declared default. Every
    /// trigger runs (state must advance) even when the caller already requested
    /// <c>log: true</c>.
    /// </summary>
    private bool EvaluateLogTriggers(KeyPath path, JsonNode? value)
    {
        lock (_gate)
        {
            var entry = _logTriggers.FirstOrDefault(t => t.Path.Equals(path));
            if (entry.Triggers is null)
            {
                return false;
            }

            var current = Diff.Apply(_tagValues, _pendingAggregate, doDelete: false);
            var hasPrevious = path.TryLookup(current, out var previous);
            return entry.Triggers.Evaluate(previous, hasPrevious, value);
        }
    }

    /// <summary>Register the fully-qualified paths of live tags (pydoover <c>set_live_tags</c>).</summary>
    public void SetLiveTags(IEnumerable<KeyPath> keys)
    {
        lock (_gate)
        {
            _liveTagKeys = keys.ToList();
        }
    }

    // -- observation (`dv-ui-sub`) helpers ----------------------------------

    private static List<JsonNode?> FreshEntries(JsonNode? uiSub, string bucket)
    {
        var now = (double)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (JsonUtil.Get(uiSub, bucket) is not JsonObject entries)
        {
            return [];
        }

        return entries
            .Select(entry => entry.Value)
            .Where(entry =>
            {
                var stamp = entry is JsonObject obj
                    ? JsonUtil.AsDouble(JsonUtil.Get(obj, "ts"))
                    : JsonUtil.AsDouble(entry);
                return stamp is { } ts && now - ts < UiSubFreshMs;
            })
            .ToList();
    }

    /// <summary>Whether <em>any</em> user has an active claim on this agent.</summary>
    public bool IsBeingObserved
    {
        get
        {
            lock (_gate)
            {
                return new[] { "agent_open", "group_open", "app_open", "live_tag_open" }
                    .Any(bucket => FreshEntries(_uiSub, bucket).Count > 0);
            }
        }
    }

    /// <summary>Whether some user has this agent's page open.</summary>
    public bool IsAgentOpen
    {
        get
        {
            lock (_gate)
            {
                return FreshEntries(_uiSub, "agent_open").Count > 0;
            }
        }
    }

    /// <summary>Whether some user is viewing a context that renders this agent.</summary>
    public bool IsGroupOpen
    {
        get
        {
            lock (_gate)
            {
                return FreshEntries(_uiSub, "group_open").Count > 0;
            }
        }
    }

    /// <summary>
    /// Whether some user has this app expanded on the customer site — this is
    /// what drives the aggregate max-age.
    /// </summary>
    public bool IsAppOpen
    {
        get
        {
            if (AppKey.Length == 0)
            {
                return false;
            }

            lock (_gate)
            {
                return FreshEntries(_uiSub, "app_open").Any(entry =>
                    JsonUtil.Get(entry, "apps") is JsonArray apps
                    && apps.Any(app => JsonUtil.AsString(app) == AppKey));
            }
        }
    }

    private static HashSet<string> LiveTagsOpened(JsonNode? uiSub)
    {
        var opened = new HashSet<string>();
        foreach (var entry in FreshEntries(uiSub, "live_tag_open"))
        {
            if (JsonUtil.Get(entry, "tags") is JsonArray tags)
            {
                foreach (var tag in tags)
                {
                    if (JsonUtil.AsString(tag) is { } name)
                    {
                        opened.Add(name);
                    }
                }
            }
        }

        return opened;
    }

    /// <summary>
    /// Whether some user has this tag in live mode (qualified
    /// <c>&lt;app_key&gt;.&lt;tag&gt;</c> on the wire).
    /// </summary>
    public bool IsLiveTagOpen(string tagName, string? appKey = null)
    {
        var key = appKey ?? AppKey;
        var qualified = key.Length == 0 ? tagName : $"{key}.{tagName}";
        lock (_gate)
        {
            return LiveTagsOpened(_uiSub).Contains(qualified);
        }
    }

    private float MaxAgeSecs => IsAppOpen ? TagObservedMaxAge : TagCloudMaxAge;

    // -- reads --------------------------------------------------------------

    /// <summary>
    /// Read a tag from the cached channel state overlaid with pending writes. An
    /// empty <paramref name="appKey"/> reads a global (unscoped) tag.
    /// </summary>
    public JsonNode? GetTag(string appKey, string key)
    {
        var path = KeyPath.Scoped(appKey, key);
        lock (_gate)
        {
            var current = Diff.Apply(_tagValues, _pendingAggregate, doDelete: false);
            return JsonUtil.Clone(path.Lookup(current));
        }
    }

    // -- writes -------------------------------------------------------------

    /// <summary>
    /// Set a single tag scoped under <paramref name="appKey"/> (empty for
    /// global).
    /// <para>
    /// Any registered <c>log_on</c> triggers are evaluated first and a fired
    /// trigger promotes the write to <c>log: true</c> (pydoover
    /// <c>Tags._set_tag_value</c>) — note pydoover's <c>only_if_changed</c>
    /// check still runs afterwards, so a fired trigger whose value didn't
    /// actually change writes nothing.
    /// </para>
    /// </summary>
    public Task SetTagAsync(
        string appKey,
        string key,
        JsonNode? value,
        SetTagOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new SetTagOptions();
        var path = KeyPath.Scoped(appKey, key);
        var fired = EvaluateLogTriggers(path, value);
        var effective = fired && !options.Log
            ? new SetTagOptions
            {
                OnlyIfChanged = options.OnlyIfChanged,
                Flush = options.Flush,
                Log = true,
            }
            : options;

        return SetNestedTagsAsync(path.Construct(value), effective, cancellationToken);
    }

    /// <summary>
    /// Publish multiple tag values; <paramref name="tags"/> is the already-nested
    /// <c>{app_key: {tag: value}}</c> shape (pydoover <c>set_tags</c>).
    /// </summary>
    public async Task SetNestedTagsAsync(
        JsonNode? tags,
        SetTagOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new SetTagOptions();
        JsonNode? flushPayload = null;

        lock (_gate)
        {
            if (options.OnlyIfChanged)
            {
                var current = Diff.Apply(_tagValues, _pendingAggregate, doDelete: false);
                var diff = Diff.Generate(current, tags, doDelete: false);
                if (diff is not JsonObject { Count: > 0 })
                {
                    _logger.LogDebug("set_tags: value did not change existing values");
                    return;
                }
            }

            if (options.Log)
            {
                // Promote to the immediate-log bucket and dedupe the periodic
                // bucket so the same change isn't logged twice.
                Diff.ApplyInPlace(ref _pendingImmediateLog, tags, doDelete: false);
                StripPaths(_pendingLog, tags);
            }
            else
            {
                // Preserve nulls so setting a tag to null propagates as "clear
                // this tag" rather than silently disappearing.
                Diff.ApplyInPlace(ref _pendingLog, tags, doDelete: false);
            }

            Diff.ApplyInPlace(ref _pendingAggregate, tags, doDelete: false);
            if (options.Flush)
            {
                flushPayload = JsonUtil.Clone(_pendingAggregate);
            }
            else
            {
                _dirty = true;
            }
        }

        if (flushPayload is null)
        {
            return;
        }

        _logger.LogDebug("set_tags: flushing to dda");
        await _client.UpdateChannelAggregateAsync(
            TagChannelName,
            flushPayload,
            new AggregateOptions { MaxAgeSecs = MaxAgeSecs },
            cancellationToken);

        lock (_gate)
        {
            Diff.ApplyInPlace(ref _tagValues, _pendingAggregate, doDelete: true);
            _dirty = false;
        }
    }

    /// <summary>
    /// End-of-loop commit: flush buffered writes, stream live tags, and write any
    /// due log messages (pydoover <c>commit_tags</c>).
    /// </summary>
    public async Task CommitTagsAsync(CancellationToken cancellationToken = default)
    {
        await FlushTagsAsync(cancellationToken);
        await FlushLiveTagsAsync(cancellationToken);
        await FlushImmediateLogsAsync(cancellationToken);

        bool periodicDue;
        lock (_gate)
        {
            periodicDue = _pendingLog is JsonObject { Count: > 0 }
                          && (_lastLogFlushTicks < 0
                              || Stopwatch.GetElapsedTime(_lastLogFlushTicks) >= _logInterval);
        }

        if (periodicDue)
        {
            await FlushLogsAsync(cancellationToken);
        }
    }

    /// <summary>Flush buffered tag changes to the aggregate.</summary>
    public async Task FlushTagsAsync(CancellationToken cancellationToken = default)
    {
        JsonNode? data;
        lock (_gate)
        {
            if (!_dirty)
            {
                return;
            }

            _dirty = false;
            data = _pendingAggregate;
            _pendingAggregate = new JsonObject();
        }

        await _client.UpdateChannelAggregateAsync(
            TagChannelName,
            data,
            new AggregateOptions { MaxAgeSecs = MaxAgeSecs },
            cancellationToken);

        lock (_gate)
        {
            Diff.ApplyInPlace(ref _tagValues, data, doDelete: true);
        }
    }

    /// <summary>
    /// Publish current values of live tags as a one-shot message — only the
    /// subset some user has live mode enabled on. Best-effort.
    /// </summary>
    public async Task FlushLiveTagsAsync(CancellationToken cancellationToken = default)
    {
        JsonNode? payload;
        lock (_gate)
        {
            if (_liveTagKeys.Count == 0)
            {
                return;
            }

            var opened = LiveTagsOpened(_uiSub);
            if (opened.Count == 0)
            {
                return;
            }

            var current = Diff.Apply(_tagValues, _pendingAggregate, doDelete: false);
            JsonNode? built = new JsonObject();
            foreach (var path in _liveTagKeys)
            {
                if (!opened.Contains(path.QualifiedName) || !path.TryLookup(current, out var value))
                {
                    continue;
                }

                Diff.ApplyInPlace(ref built, path.Construct(value), doDelete: false);
            }

            if (built is not JsonObject { Count: > 0 })
            {
                return;
            }

            payload = built;
        }

        try
        {
            await _client.SendOneShotMessageAsync(
                LiveTagChannelName, payload, options: null, cancellationToken);
        }
        catch (DooverException e)
        {
            _logger.LogTrace("live tag flush skipped: {Error}", e.Message);
        }
    }

    /// <summary>Flush tag updates marked for logging as a channel message.</summary>
    public async Task FlushImmediateLogsAsync(CancellationToken cancellationToken = default)
    {
        JsonNode? data;
        lock (_gate)
        {
            if (_pendingImmediateLog is not JsonObject { Count: > 0 })
            {
                return;
            }

            data = _pendingImmediateLog;
            _pendingImmediateLog = new JsonObject();
        }

        await _client.CreateMessageAsync(TagChannelName, data, options: null, cancellationToken);
    }

    /// <summary>Flush the periodic log buffer as a channel message.</summary>
    public async Task FlushLogsAsync(CancellationToken cancellationToken = default)
    {
        JsonNode? data;
        lock (_gate)
        {
            if (_pendingLog is not JsonObject { Count: > 0 })
            {
                return;
            }

            _lastLogFlushTicks = Stopwatch.GetTimestamp();
            data = _pendingLog;
            _pendingLog = new JsonObject();
        }

        await _client.CreateMessageAsync(TagChannelName, data, options: null, cancellationToken);
    }

    /// <summary>
    /// Backfill historical logged tag values: one message per
    /// <c>(unixMillis, tags)</c> point, scoped under
    /// <paramref name="appKey"/> (pydoover <c>log_history</c>). Returns the
    /// number of messages written.
    /// </summary>
    public async Task<int> LogHistoryAsync(
        string appKey,
        IEnumerable<(ulong TimestampMs, JsonNode? Tags)> points,
        CancellationToken cancellationToken = default)
    {
        var count = 0;
        foreach (var (timestampMs, tags) in points)
        {
            if (tags is not JsonObject { Count: > 0 })
            {
                continue;
            }

            var payload = appKey.Length == 0
                ? JsonUtil.Clone(tags)
                : new JsonObject { [appKey] = JsonUtil.Clone(tags) };
            await _client.CreateMessageAtAsync(TagChannelName, payload, timestampMs, cancellationToken);
            count++;
        }

        return count;
    }

    /// <summary>
    /// Recursively remove leaf keys present in <paramref name="paths"/> from
    /// <paramref name="target"/> — dedupes the periodic-log buffer when the same
    /// keys were promoted to the immediate-log buffer (pydoover
    /// <c>_strip_paths</c>).
    /// </summary>
    internal static void StripPaths(JsonNode? target, JsonNode? paths)
    {
        if (target is not JsonObject targetMap || paths is not JsonObject pathMap)
        {
            return;
        }

        foreach (var (key, value) in pathMap.ToList())
        {
            if (!targetMap.TryGetPropertyValue(key, out var existing))
            {
                continue;
            }

            if (value is JsonObject && existing is JsonObject existingMap)
            {
                StripPaths(existingMap, value);
                if (existingMap.Count == 0)
                {
                    targetMap.Remove(key);
                }
            }
            else
            {
                targetMap.Remove(key);
            }
        }
    }
}
