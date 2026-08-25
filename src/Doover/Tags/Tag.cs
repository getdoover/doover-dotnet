using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Tags;

/// <summary>The untyped surface of a tag handle, for reflection and the runtime.</summary>
public interface ITag
{
    /// <summary>The tag name — the key inside this app's <c>tag_values</c> namespace.</summary>
    string Name { get; }

    /// <summary>
    /// Whether this tag was declared live (republished as a one-shot message
    /// each loop iteration while a user watches it).
    /// </summary>
    bool IsLive { get; }

    /// <summary>The declared tag type (pydoover <c>Tag.tag_type</c>).</summary>
    string TagType { get; }

    /// <summary>Whether a default was declared at all (pydoover's <c>NotSet</c> is false).</summary>
    bool HasDefault { get; }

    /// <summary>The declared default, if any.</summary>
    JsonNode? DeclaredDefault { get; }

    /// <summary>The auto-logging rules declared on this tag (pydoover <c>log_on=</c>).</summary>
    IReadOnlyList<LogTrigger> LogOn { get; }

    /// <summary>
    /// The <c>$tag.app().&lt;name&gt;:&lt;type&gt;[:&lt;default&gt;]</c> string
    /// this tag serializes to when referenced from a UI element.
    /// </summary>
    string UiReference { get; }

    /// <summary>The current value as raw JSON, or <c>null</c> when unset.</summary>
    JsonNode? GetJson();

    internal void Bind(TagsRuntime runtime, string? remoteAppKey);
}

/// <summary>
/// A typed tag handle — a pydoover <c>Tag</c> declaration plus its runtime
/// <c>BoundTag</c> proxy.
/// <para>
/// Detached, it only knows its declaration (name / type / default / live);
/// attached to a <see cref="TagsRuntime"/>, its reads and writes route through
/// the buffered tag manager scoped under the runtime's app key.
/// </para>
/// <para>
/// Declare tags as properties of a <see cref="TagsCollection"/>; the collection
/// constructs and binds them. doover-rs' <c>Option&lt;T&gt;</c> return maps to
/// <see cref="TryGet"/> here — a <c>Tag&lt;double&gt;</c> that has never been
/// set is not <c>0.0</c>.
/// </para>
/// </summary>
public sealed class Tag<T> : ITag
{
    private TagsRuntime? _runtime;

    /// <summary>
    /// Cross-app resolution: when set, this handle reads another app's namespace
    /// (<c>tag_values.&lt;remote_app_key&gt;.&lt;name&gt;</c>) instead of the
    /// runtime's own app key. Remote handles are read-only.
    /// </summary>
    private string? _remoteAppKey;

    /// <summary>
    /// Declare a detached tag (pydoover <c>Tag(tag_type, default=…, live=…)</c>;
    /// the type comes from <typeparamref name="T"/>).
    /// </summary>
    public Tag(
        string name,
        bool live = false,
        JsonNode? declaredDefault = null,
        bool hasDefault = false,
        IReadOnlyList<LogTrigger>? logOn = null)
    {
        Name = name;
        IsLive = live;
        DeclaredDefault = declaredDefault;
        HasDefault = hasDefault;
        LogOn = logOn ?? [];
        if (LogOn.Count > 0)
        {
            LogTriggerValidation.Validate(TagType, LogOn);
        }
    }

    public string Name { get; }

    public bool IsLive { get; }

    public string TagType => TagValue<T>.TagType;

    public bool HasDefault { get; }

    public JsonNode? DeclaredDefault { get; }

    public IReadOnlyList<LogTrigger> LogOn { get; }

    /// <summary>Whether this handle points at another app's namespace (read-only).</summary>
    public bool IsRemote => _remoteAppKey is not null;

    public string UiReference =>
        TagTypes.TagReference(Name, TagTypes.ToUiTagType(TagType), DeclaredDefault, HasDefault);

    void ITag.Bind(TagsRuntime runtime, string? remoteAppKey)
    {
        _runtime = runtime;
        _remoteAppKey = remoteAppKey;

        // `log_on` triggers are not registered for remote tags — we don't own
        // them, so we don't log their transitions.
        if (remoteAppKey is null && LogOn.Count > 0)
        {
            runtime.RegisterLogTriggers(runtime.AppKey, Name, LogOn, DeclaredDefault, HasDefault);
        }
    }

    /// <summary>The app key this handle reads from.</summary>
    private string EffectiveAppKey => _remoteAppKey ?? _runtime?.AppKey ?? string.Empty;

    public JsonNode? GetJson() => _runtime?.GetTag(EffectiveAppKey, Name);

    /// <summary>
    /// The current value from the runtime's cached + pending state, falling back
    /// to the declared default (pydoover <c>BoundTag.get</c>). A detached handle
    /// only sees the default.
    /// </summary>
    public bool TryGet([MaybeNullWhen(false)] out T value)
    {
        var raw = GetJson();
        if (raw is not null)
        {
            var (ok, decoded) = TagValue<T>.FromJson(raw);
            if (ok)
            {
                value = decoded;
                return true;
            }
        }

        if (HasDefault && DeclaredDefault is not null)
        {
            var (ok, decoded) = TagValue<T>.FromJson(DeclaredDefault);
            if (ok)
            {
                value = decoded;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>The current value, or <paramref name="fallback"/> when unset.</summary>
    public T GetOr(T fallback) => TryGet(out var value) ? value : fallback;

    /// <summary>
    /// Buffer a tag write, flushed at the end of the loop iteration (pydoover
    /// <c>BoundTag.set(value)</c>).
    /// </summary>
    public Task SetAsync(T value, CancellationToken cancellationToken = default) =>
        SetAsync(value, new SetTagOptions(), cancellationToken);

    /// <summary>
    /// As <see cref="SetAsync(T, CancellationToken)"/>, additionally recording
    /// the update as a logged data point at the end of this loop rather than
    /// waiting for the periodic log flush (pydoover
    /// <c>BoundTag.set(value, log=True)</c>).
    /// </summary>
    public Task SetLoggedAsync(T value, CancellationToken cancellationToken = default) =>
        SetAsync(value, new SetTagOptions { Log = true }, cancellationToken);

    /// <summary>Buffer a tag write with explicit options.</summary>
    public Task SetAsync(T value, SetTagOptions options, CancellationToken cancellationToken = default)
    {
        if (_remoteAppKey is { } remote)
        {
            throw new InvalidOperationException(
                $"tag '{Name}': remote (cross-app) tag on '{remote}' is read-only");
        }

        var runtime = _runtime
            ?? throw new InvalidOperationException($"tag '{Name}': tags not attached");
        return runtime.SetTagAsync(
            runtime.AppKey,
            Name,
            TagValue<T>.ToJson(value),
            options,
            cancellationToken);
    }

    /// <summary>
    /// Invoke <paramref name="callback"/> with the decoded value whenever this
    /// tag changes. A change that clears the tag delivers the declared default,
    /// or nothing.
    /// </summary>
    public void Subscribe(Action<T?> callback)
    {
        var runtime = _runtime
            ?? throw new InvalidOperationException($"tag '{Name}': tags not attached");
        runtime.SubscribeToTag(EffectiveAppKey, Name, (_, value) =>
        {
            var (ok, decoded) = value is not null
                ? TagValue<T>.FromJson(value)
                : (false, default(T)!);
            if (!ok && HasDefault && DeclaredDefault is not null)
            {
                (ok, decoded) = TagValue<T>.FromJson(DeclaredDefault);
            }

            callback(ok ? decoded : default);
        });
    }

    public override string ToString() =>
        $"Tag<{typeof(T).Name}>('{Name}'{(IsLive ? ", live" : string.Empty)})";
}
