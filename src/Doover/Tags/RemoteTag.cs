using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Doover.Config;
using Doover.Utils;
using Microsoft.Extensions.Logging;

namespace Doover.Tags;

/// <summary>
/// A typed, read-only handle on a tag published by <strong>another</strong>
/// application — the port of pydoover's <c>RemoteTag</c>.
/// <para>
/// Its app key and tag name are resolved at runtime (from a
/// <see cref="TagRef"/> the operator fills in, or supplied directly), so —
/// unlike <see cref="Tag{T}"/>, whose name is fixed at declaration — the target
/// can vary per deployment.
/// </para>
/// <para>
/// Reads come from the runtime's live <c>tag_values</c> cache: the runtime
/// already subscribes to the whole channel, so a remote tag on any app key stays
/// fresh without extra wiring. There is no setter — you don't own another app's
/// tags.
/// </para>
/// </summary>
public sealed class RemoteTag<T>
{
    private readonly TagsRuntime _runtime;
    private readonly JsonNode? _default;

    /// <summary>
    /// Bind to an explicit upstream app key and tag name — the cross-app
    /// resolution done by hand. Prefer <see cref="Resolve"/> when the target
    /// comes from a <see cref="TagRef"/> config element.
    /// </summary>
    public RemoteTag(TagsRuntime runtime, string appKey, string tagName, JsonNode? declaredDefault = null)
    {
        _runtime = runtime;
        AppKey = appKey;
        TagName = tagName;
        _default = declaredDefault;
    }

    /// <summary>The resolved upstream app key.</summary>
    public string AppKey { get; }

    /// <summary>The resolved upstream tag name.</summary>
    public string TagName { get; }

    /// <summary>
    /// Resolve a <see cref="TagRef"/> config binding into a live remote handle.
    /// <para>
    /// Returns <c>null</c> when the operator hasn't pointed the reference at an
    /// app + tag yet (pydoover's <c>optional=True</c> remote tag) — callers treat
    /// that as "no upstream configured". Cross-<em>agent</em> references (a set
    /// <c>agent_id</c>) also resolve to <c>null</c>, mirroring pydoover's
    /// not-yet-implemented cross-agent path.
    /// </para>
    /// </summary>
    public static RemoteTag<T>? Resolve(
        TagsRuntime runtime,
        TagRef tagRef,
        JsonNode? declaredDefault = null,
        ILogger? logger = null)
    {
        if (!string.IsNullOrEmpty(tagRef.AgentId))
        {
            (logger ?? DooverLog.For<RemoteTag<T>>()).LogWarning(
                "remote tag '{Reference}': cross-agent references are not supported yet; ignoring",
                tagRef.ReferenceName);
            return null;
        }

        return tagRef.IsConfigured
            ? new RemoteTag<T>(runtime, tagRef.AppName, tagRef.TagName, declaredDefault)
            : null;
    }

    /// <summary>The current raw value from the upstream app's <c>tag_values</c> slot.</summary>
    public JsonNode? GetJson() => _runtime.GetTag(AppKey, TagName);

    /// <summary>
    /// The current value, falling back to the declared default (pydoover
    /// <c>RemoteTag.value</c>).
    /// </summary>
    public bool TryGet([MaybeNullWhen(false)] out T value)
    {
        if (GetJson() is { } raw)
        {
            var (ok, decoded) = TagValue<T>.FromJson(raw);
            if (ok)
            {
                value = decoded;
                return true;
            }
        }

        if (_default is not null)
        {
            var (ok, decoded) = TagValue<T>.FromJson(_default);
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
    /// Invoke <paramref name="callback"/> with the decoded value whenever the
    /// upstream tag changes. A change that clears the tag delivers the declared
    /// default, or nothing.
    /// </summary>
    public void Subscribe(Action<T?> callback) =>
        _runtime.SubscribeToTag(AppKey, TagName, (_, value) =>
        {
            var (ok, decoded) = value is not null ? TagValue<T>.FromJson(value) : (false, default(T)!);
            if (!ok && _default is not null)
            {
                (ok, decoded) = TagValue<T>.FromJson(_default);
            }

            callback(ok ? decoded : default);
        });

    /// <summary>
    /// Mirror the upstream tag into <em>this</em> app's namespace under
    /// <paramref name="localName"/> (pydoover
    /// <c>RemoteTag(republish_locally=True)</c>): seed the current value and
    /// re-publish every subsequent change, so this app's own UI and tags can
    /// consume it as a local tag. Best-effort; returns the seeded raw value.
    /// </summary>
    public async Task<JsonNode?> RepublishLocallyAsync(
        string localName,
        CancellationToken cancellationToken = default)
    {
        var ownKey = _runtime.AppKey;

        // Re-publish on every upstream change.
        _runtime.SubscribeToTag(AppKey, TagName, (path, value) =>
        {
            if (value is null)
            {
                return;
            }

            var clone = JsonUtil.Clone(value);
            _ = path;
            _ = Task.Run(
                () => _runtime.SetTagAsync(ownKey, localName, clone, options: null, CancellationToken.None),
                CancellationToken.None);
        });

        // Seed the current value.
        var current = GetJson();
        if (current is not null)
        {
            await _runtime.SetTagAsync(ownKey, localName, current, options: null, cancellationToken);
        }

        return current;
    }

    public override string ToString() => $"RemoteTag<{typeof(T).Name}>('{AppKey}.{TagName}')";
}
