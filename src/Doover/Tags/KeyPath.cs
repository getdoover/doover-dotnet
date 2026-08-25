using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Tags;

/// <summary>
/// A tag key as a normalized nested path into the <c>tag_values</c> aggregate
/// (pydoover <c>KeyPath</c>). The first segment is usually an app key.
/// </summary>
public sealed class KeyPath : IEquatable<KeyPath>
{
    private readonly string[] _path;

    /// <summary>A path from raw segments (already fully qualified).</summary>
    public KeyPath(params string[] parts)
    {
        if (parts.Length == 0)
        {
            throw new ArgumentException("KeyPath requires at least one segment", nameof(parts));
        }

        _path = parts;
    }

    /// <summary>
    /// A path scoped under an app key (pydoover <c>KeyPath(key, app_key=…)</c>).
    /// An empty app key produces an unscoped (global) path.
    /// </summary>
    public static KeyPath Scoped(string appKey, params string[] parts) =>
        appKey.Length == 0 ? new KeyPath(parts) : new KeyPath([appKey, .. parts]);

    public IReadOnlyList<string> Segments => _path;

    /// <summary><c>&lt;app_key&gt;.&lt;tag&gt;</c> — how the site qualifies tags on the wire.</summary>
    public string QualifiedName => string.Join('.', _path);

    /// <summary>Wrap a leaf value into a nested object along this path.</summary>
    public JsonNode? Construct(JsonNode? value)
    {
        var result = JsonUtil.Clone(value);
        for (var i = _path.Length - 1; i >= 0; i--)
        {
            result = new JsonObject { [_path[i]] = result };
        }

        return result;
    }

    /// <summary>
    /// Resolve this path against a nested value. A present-but-null leaf reports
    /// <c>found: true</c> with a <c>null</c> value, distinguishing it from a
    /// missing key.
    /// </summary>
    public bool TryLookup(JsonNode? root, out JsonNode? value)
    {
        value = null;
        var current = root;
        foreach (var part in _path)
        {
            if (current is not JsonObject obj || !obj.TryGetPropertyValue(part, out current))
            {
                return false;
            }
        }

        value = current;
        return true;
    }

    /// <summary>The value at this path, or <c>null</c> if missing or JSON null.</summary>
    public JsonNode? Lookup(JsonNode? root) => TryLookup(root, out var value) ? value : null;

    /// <summary>Whether this path exists in a nested value.</summary>
    public bool ExistsIn(JsonNode? root) => TryLookup(root, out _);

    public bool Equals(KeyPath? other) => other is not null && _path.SequenceEqual(other._path);

    public override bool Equals(object? obj) => Equals(obj as KeyPath);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var part in _path)
        {
            hash.Add(part);
        }

        return hash.ToHashCode();
    }

    public override string ToString() => QualifiedName;
}
