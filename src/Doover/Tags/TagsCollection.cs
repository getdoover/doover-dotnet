using System.Reflection;
using System.Text.Json.Nodes;
using Doover.Config;
using Doover.Utils;

namespace Doover.Tags;

/// <summary>
/// A declarative collection of tags — the counterpart of a pydoover <c>Tags</c>
/// subclass. Derive from it and declare <see cref="Tag{T}"/> properties; the
/// base constructor builds each handle from its <see cref="TagAttribute"/>, so
/// the property name is the tag name.
/// <code>
/// public sealed class MyTags : TagsCollection
/// {
///     [Tag(Live = true, DefaultNull = true)]
///     public Tag&lt;double&gt; Level { get; private set; } = null!;
/// }
/// </code>
/// <para>
/// The handles start detached: reads see only the declared default and writes
/// throw. <see cref="Attach"/> binds them to a runtime, which is what the
/// application runner does at startup.
/// </para>
/// </summary>
public abstract class TagsCollection
{
    private readonly List<(PropertyInfo Property, ITag Tag)> _tags = [];

    protected TagsCollection()
    {
        foreach (var property in TagProperties(GetType()))
        {
            var tag = BuildTag(property);
            property.SetValue(this, tag);
            _tags.Add((property, tag));
        }
    }

    /// <summary>Every declared tag handle, in declaration order.</summary>
    public IReadOnlyList<ITag> Tags => _tags.Select(entry => entry.Tag).ToList();

    /// <summary>Every declared tag name, in declaration order.</summary>
    public IReadOnlyList<string> TagNames => _tags.Select(entry => entry.Tag.Name).ToList();

    /// <summary>
    /// The names of live tags, in declaration order (pydoover
    /// <c>Tags.get_live_tag_keys</c>, names only — the runtime scopes them under
    /// its own app key).
    /// </summary>
    public IReadOnlyList<string> LiveTagNames =>
        _tags.Where(entry => entry.Tag.IsLive).Select(entry => entry.Tag.Name).ToList();

    /// <summary>Bind every declared tag to the runtime.</summary>
    public void Attach(TagsRuntime runtime)
    {
        foreach (var (_, tag) in _tags)
        {
            tag.Bind(runtime, remoteAppKey: null);
        }
    }

    /// <summary>
    /// Bind every declared tag to the runtime but scoped to <strong>another
    /// app's</strong> key — cross-app resolution for a whole known schema (e.g.
    /// reading another instance of the same tags class). The resulting handles
    /// are read-only.
    /// </summary>
    public void AttachRemote(TagsRuntime runtime, string appKey)
    {
        foreach (var (_, tag) in _tags)
        {
            tag.Bind(runtime, appKey);
        }
    }

    /// <summary>Look a tag up by name.</summary>
    public ITag? Find(string name) =>
        _tags.FirstOrDefault(entry => entry.Tag.Name == name).Tag;

    private static IEnumerable<PropertyInfo> TagProperties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType.IsGenericType
                        && p.PropertyType.GetGenericTypeDefinition() == typeof(Tag<>))
            .OrderBy(p => p.MetadataToken);

    private static ITag BuildTag(PropertyInfo property)
    {
        if (property.SetMethod is null)
        {
            throw new InvalidOperationException(
                $"{property.DeclaringType?.Name}.{property.Name}: a Tag<T> property needs a setter "
                + "(`{ get; private set; } = null!;`) so the collection can construct it");
        }

        var attribute = property.GetCustomAttribute<TagAttribute>();
        var name = attribute?.Name ?? ConfigNaming.ToSnakeCase(property.Name);
        var valueType = property.PropertyType.GetGenericArguments()[0];

        JsonNode? declaredDefault = null;
        var hasDefault = false;
        if (attribute?.Default is { } value)
        {
            declaredDefault = ToTagJson(valueType, value);
            hasDefault = true;
        }
        else if (attribute?.DefaultNull == true)
        {
            hasDefault = true;
        }

        var triggers = property.GetCustomAttributes<LogOnAttribute>()
            .Select(a => a.Build())
            .ToList();

        try
        {
            return (ITag)Activator.CreateInstance(
                property.PropertyType,
                name,
                attribute?.Live ?? false,
                declaredDefault,
                hasDefault,
                triggers)!;
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            // Surface the declaration error (a log_on/type mismatch) rather than
            // the reflection wrapper around it.
            throw new InvalidOperationException(
                $"{property.DeclaringType?.Name}.{property.Name}: {e.InnerException.Message}",
                e.InnerException);
        }
    }

    /// <summary>
    /// Coerce a declared default through the tag's own value type, so an
    /// integer literal on a <c>Tag&lt;double&gt;</c> still exports as a float
    /// (which is what the tag's UI reference string carries).
    /// </summary>
    private static JsonNode? ToTagJson(Type valueType, object value)
    {
        if (valueType == typeof(double) || valueType == typeof(float))
        {
            return JsonUtil.Number(Convert.ToDouble(value));
        }

        if (valueType == typeof(long) || valueType == typeof(int))
        {
            return JsonUtil.Number(Convert.ToInt64(value));
        }

        if (valueType == typeof(bool))
        {
            return JsonValue.Create(Convert.ToBoolean(value));
        }

        if (valueType == typeof(string))
        {
            return JsonValue.Create(Convert.ToString(value));
        }

        return JsonUtil.FromClr(value);
    }
}

/// <summary>
/// The tags of an application that has none — the C# stand-in for doover-rs'
/// <c>type Tags = ()</c>.
/// </summary>
public sealed class NoTags : TagsCollection;
