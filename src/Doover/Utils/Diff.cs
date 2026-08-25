using System.Text.Json.Nodes;

namespace Doover.Utils;

/// <summary>
/// The doover diff/merge engine — a faithful port of <c>pydoover/utils/diff.py</c>.
/// <para>
/// Diffs are the substrate under aggregate updates and tag flushing, so the
/// semantics here must match pydoover exactly:
/// </para>
/// <list type="bullet">
/// <item><c>null</c> in a diff means <em>delete the key</em> when
/// <c>doDelete</c> is true, and <em>set the key to null</em> when it is false.</item>
/// <item>A non-object diff (or applying onto non-object data) replaces the data
/// wholesale with the diff — including any <c>null</c> values inside it.</item>
/// <item>Generating a diff for a nested object that comes out empty drops the
/// key from the diff entirely (Python's truthiness check on the sub-diff).</item>
/// <item>Value comparison follows Python semantics: <c>1 == 1.0</c> and
/// <c>True == 1</c>, so integer and float (and bool) representations of the same
/// number are <em>not</em> a change.</item>
/// </list>
/// </summary>
public static class Diff
{
    /// <summary>
    /// Apply a doover-compatible diff to a JSON object, returning a new object
    /// (pydoover <c>apply_diff(data, diff, do_delete, clone=True)</c>).
    /// </summary>
    public static JsonNode? Apply(JsonNode? data, JsonNode? diff, bool doDelete) =>
        ApplyCore(JsonUtil.Clone(data), diff, doDelete);

    /// <summary>
    /// Apply a diff to <paramref name="data"/> in place (pydoover's
    /// <c>clone=False</c>). The reference is replaced outright when either side
    /// is not an object, which is Python's wholesale-replacement path.
    /// </summary>
    public static void ApplyInPlace(ref JsonNode? data, JsonNode? diff, bool doDelete) =>
        data = ApplyCore(data, diff, doDelete);

    private static JsonNode? ApplyCore(JsonNode? data, JsonNode? diff, bool doDelete)
    {
        if (diff is not JsonObject diffMap || data is not JsonObject dataMap)
        {
            return JsonUtil.Clone(diff);
        }

        foreach (var (key, value) in diffMap)
        {
            if (value is JsonObject)
            {
                // Python recurses on `data.get(k, {})`, so a key that is present
                // but not an object falls through apply_diff's non-object path
                // and is replaced by the diff verbatim — inner nulls included.
                // A key that is *absent* recurses from `{}`, where those same
                // nulls are deletions of keys that were never there.
                var present = dataMap.TryGetPropertyValue(key, out var existing);
                if (present && existing is JsonObject)
                {
                    ApplyCore(existing, value, doDelete);
                }
                else if (present)
                {
                    dataMap[key] = JsonUtil.Clone(value);
                }
                else
                {
                    dataMap[key] = ApplyCore(new JsonObject(), value, doDelete);
                }
            }
            else if (value is null)
            {
                if (doDelete)
                {
                    dataMap.Remove(key);
                }
                else
                {
                    dataMap[key] = null;
                }
            }
            else
            {
                dataMap[key] = JsonUtil.Clone(value);
            }
        }

        return dataMap;
    }

    /// <summary>
    /// Generate a doover-compatible diff between two JSON objects (pydoover
    /// <c>generate_diff(old, new, do_delete)</c>).
    /// <para>
    /// The diff contains every key that differs between <paramref name="old"/>
    /// and <paramref name="updated"/>. Keys present in <paramref name="old"/>
    /// but absent from <paramref name="updated"/> are set to <c>null</c> when
    /// <paramref name="doDelete"/> is true.
    /// </para>
    /// </summary>
    public static JsonNode? Generate(JsonNode? old, JsonNode? updated, bool doDelete)
    {
        if (old is not JsonObject oldMap || updated is not JsonObject newMap)
        {
            return JsonUtil.Clone(updated);
        }

        var diff = new JsonObject();
        foreach (var (key, value) in newMap)
        {
            if (value is JsonObject)
            {
                // An absent key recurses from `{}`; a key present holding JSON
                // null does not — it falls through to the wholesale-replacement
                // path, exactly as Python's `old_map.get(k, {})` does.
                var oldValue = oldMap.TryGetPropertyValue(key, out var found) ? found : new JsonObject();
                var sub = Generate(oldValue, value, doDelete);
                // Python drops falsy (empty) sub-diffs. `sub` is always an object
                // here: either the recursive diff, or `value` itself when the old
                // value was not an object.
                if (sub is JsonObject { Count: > 0 })
                {
                    diff[key] = sub;
                }
            }
            else if (!oldMap.TryGetPropertyValue(key, out var oldValue)
                     || !JsonUtil.PythonEquals(oldValue, value))
            {
                diff[key] = JsonUtil.Clone(value);
            }
        }

        if (doDelete)
        {
            foreach (var key in oldMap.Select(entry => entry.Key).ToList())
            {
                if (!newMap.ContainsKey(key))
                {
                    diff[key] = null;
                }
            }
        }

        return diff;
    }
}
