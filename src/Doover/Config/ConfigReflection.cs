using System.Collections;
using System.Reflection;
using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Config;

/// <summary>
/// Turns an annotated C# class into a doover config schema, and a deployment
/// config back into an instance of that class.
/// <para>
/// This is what doover-rs gets from <c>#[derive(Config)]</c>. A derive macro
/// runs at compile time; reflection runs at startup and at
/// <c>export</c>, which is the same practical guarantee for a config schema —
/// with the trade that a malformed declaration surfaces as an exception on the
/// first schema build rather than as a compile error. Every such check throws
/// eagerly and names the property, so it fails on the first run rather than in
/// the field.
/// </para>
/// </summary>
public static class ConfigReflection
{
    /// <summary>
    /// The root schema for a config class (pydoover <c>Schema.to_schema()</c>).
    /// Top-level elements are 0-based, matching <c>Schema.add_element</c>.
    /// </summary>
    public static SchemaModel BuildSchema(Type type)
    {
        var model = new SchemaModel();
        var classAttribute = type.GetCustomAttribute<ConfigAttribute>();
        if (classAttribute?.Title is { } title)
        {
            model.Title = title;
        }

        if (classAttribute?.Advanced == true)
        {
            model.Advanced = true;
        }

        foreach (var element in BuildElements(type, basePosition: 0))
        {
            model.Add(element);
        }

        return model;
    }

    /// <summary>The root schema for a config class.</summary>
    public static SchemaModel BuildSchema<T>() => BuildSchema(typeof(T));

    /// <summary>
    /// Load a typed config from a deployment-config object (pydoover
    /// <c>Schema.from_dict</c>).
    /// </summary>
    public static object Load(Type type, JsonNode? value)
    {
        var properties = ConfigProperties(type);
        var elements = BuildElements(type, basePosition: 0);
        return Construct(type, properties, elements, value);
    }

    /// <summary>Load a typed config from a deployment-config object.</summary>
    public static T Load<T>(JsonNode? value) => (T)Load(typeof(T), value);

    // -----------------------------------------------------------------------
    // Schema building
    // -----------------------------------------------------------------------

    /// <summary>
    /// Every config property of a type, in declaration order.
    /// <para>
    /// <see cref="Type.GetProperties()"/> does not promise declaration order, so
    /// the metadata token is used to restore it — it increases with declaration
    /// order within a type, which is what both the <c>x-position</c> values and
    /// the emitted key order depend on.
    /// </para>
    /// </summary>
    internal static IReadOnlyList<PropertyInfo> ConfigProperties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0)
            .Where(p => p.CanRead)
            .Where(p => p.GetCustomAttribute<ConfigIgnoreAttribute>() is null)
            // A record's compiler-generated `EqualityContract` is not config.
            .Where(p => p.Name != "EqualityContract")
            .OrderBy(p => p.MetadataToken)
            .ToList();

    /// <summary>
    /// The elements of one object level. <paramref name="basePosition"/> is 0
    /// for a root schema and 1 for a nested object — pydoover's
    /// <c>Object._add_cls_element</c> assigns positions after insertion, so the
    /// first child of an object gets 1.
    /// </summary>
    internal static List<ElementSchema> BuildElements(Type type, int basePosition)
    {
        var properties = ConfigProperties(type);
        var keys = properties.ToDictionary(p => p.Name, p => KeyFor(p), StringComparer.Ordinal);

        var elements = new List<ElementSchema>(properties.Count);
        for (var i = 0; i < properties.Count; i++)
        {
            elements.Add(BuildElement(properties[i], basePosition + i, properties, keys));
        }

        return elements;
    }

    private static string KeyFor(PropertyInfo property)
    {
        var attribute = property.GetCustomAttribute<ConfigAttribute>();
        return attribute?.Name ?? ConfigNaming.ToSnakeCase(property.Name);
    }

    private static ElementSchema BuildElement(
        PropertyInfo property,
        int position,
        IReadOnlyList<PropertyInfo> siblings,
        IReadOnlyDictionary<string, string> keys)
    {
        var attribute = property.GetCustomAttribute<ConfigAttribute>();
        var key = keys[property.Name];

        if (attribute?.Name is { } explicitName && !ConfigNaming.IsValidKey(explicitName))
        {
            throw new InvalidOperationException(
                $"invalid config key '{explicitName}' on {Describe(property)}: keys must only "
                + "contain alphanumeric characters, hyphens (-), underscores (_) and spaces ( )");
        }

        var title = attribute?.Title ?? ConfigNaming.ToDisplayTitle(property.Name);

        // pydoover derives the key from the title; verify a custom title
        // round-trips to the property's key so C# and Python declarations of the
        // same schema agree.
        if (attribute?.Title is not null && attribute.Name is null)
        {
            var sanitized = ConfigNaming.SanitizeDisplayName(title);
            if (sanitized != key)
            {
                throw new InvalidOperationException(
                    $"{Describe(property)}: Title = \"{title}\" sanitizes to '{sanitized}' but the "
                    + $"element key is '{key}'; pydoover derives the config key from the title, so "
                    + $"rename the property or set Name = \"{key}\" explicitly");
            }
        }

        var (coreType, isNullable) = UnwrapNullable(property);
        var element = CreateElement(coreType, title, key, attribute, property);
        element.Position = position;

        if (attribute is not null)
        {
            ApplyAttribute(element, attribute, coreType, property, siblings, keys);
        }

        // The default, and with it whether the element is required.
        if (attribute?.Default is { } declaredDefault)
        {
            element.Default = ToConfigValue(coreType, declaredDefault, property);
        }
        else if (isNullable && attribute?.Required != true)
        {
            // pydoover `default=None`: emitted as `"default": null`, optional.
            element.Default = null;
        }

        if (attribute?.Required == true)
        {
            if (attribute.Default is not null)
            {
                throw new InvalidOperationException(
                    $"{Describe(property)}: Required and Default contradict each other — an "
                    + "element with a default is never required");
            }

            // pydoover's `required=True` kwarg: `x-required` stops being derived
            // from the presence of a default.
            element.ClearDefault();
            element.Required = true;
        }

        return element;
    }

    private static ElementSchema CreateElement(
        Type coreType,
        string title,
        string key,
        ConfigAttribute? attribute,
        PropertyInfo property)
    {
        if (TryGetElementFactory(coreType, out var factory))
        {
            return (ElementSchema)factory.Invoke(null, [title, key])!;
        }

        if (coreType.IsEnum)
        {
            return ElementSchema.Enumeration(title, key, EnumChoices(coreType));
        }

        if (TryGetCollectionItemType(coreType, out var itemType))
        {
            var itemTitle = attribute?.ItemTitle
                ?? throw new InvalidOperationException(
                    $"{Describe(property)}: collection properties need "
                    + "[Config(ItemTitle = \"…\")] — the display title of the array's item element");
            var itemKey = ConfigNaming.SanitizeDisplayName(itemTitle);
            var (itemCore, _) = UnwrapNullableType(itemType);
            var items = CreateElement(itemCore, itemTitle, itemKey, attribute: null, property);
            // An array's item element carries no position (pydoover never
            // assigns one), so clear whatever a nested object build left.
            items.Position = null;
            return ElementSchema.Array(title, key, items);
        }

        return ScalarKind(coreType) switch
        {
            ElementKind.Integer => ElementSchema.Integer(title, key),
            ElementKind.Number => ElementSchema.Number(title, key),
            ElementKind.Boolean => ElementSchema.Boolean(title, key),
            ElementKind.String => ElementSchema.String(title, key),
            _ => BuildObjectElement(coreType, title, key),
        };
    }

    private static ElementSchema BuildObjectElement(Type type, string title, string key)
    {
        var element = ElementSchema.Object(title, key, BuildElements(type, basePosition: 1));
        if (type.GetCustomAttribute<ConfigAttribute>() is { } classAttribute)
        {
            element.Collapsible = classAttribute.Collapsible;
            element.DefaultCollapsed = classAttribute.DefaultCollapsed;
        }

        return element;
    }

    private static void ApplyAttribute(
        ElementSchema element,
        ConfigAttribute attribute,
        Type coreType,
        PropertyInfo property,
        IReadOnlyList<PropertyInfo> siblings,
        IReadOnlyDictionary<string, string> keys)
    {
        if (attribute.Description is { } description)
        {
            element.Description = description;
        }

        if (attribute.Hidden)
        {
            element.Hidden = true;
        }

        if (attribute.Advanced)
        {
            element.Advanced = true;
        }

        if (attribute.Deprecated)
        {
            element.Deprecated = true;
        }

        if (attribute.Format is { } format)
        {
            element.Format = format;
        }

        if (attribute.Pattern is { } pattern)
        {
            RequireKind(element, ElementKind.String, "Pattern", property);
            element.Strings.Pattern = pattern;
        }

        if (attribute.Length is { } length)
        {
            RequireKind(element, ElementKind.String, "Length", property);
            element.Strings.Length = Convert.ToInt64(length);
        }

        SetBound(attribute.Min, "Min", value => element.Numeric.Minimum = value);
        SetBound(attribute.ExclusiveMin, "ExclusiveMin", value => element.Numeric.ExclusiveMinimum = value);
        SetBound(attribute.Max, "Max", value => element.Numeric.Maximum = value);
        SetBound(attribute.ExclusiveMax, "ExclusiveMax", value => element.Numeric.ExclusiveMaximum = value);
        SetBound(attribute.MultipleOf, "MultipleOf", value => element.Numeric.MultipleOf = value);

        if (attribute.MinItems is { } minItems)
        {
            RequireKind(element, ElementKind.Array, "MinItems", property);
            element.MinItems = Convert.ToInt64(minItems);
        }

        if (attribute.MaxItems is { } maxItems)
        {
            RequireKind(element, ElementKind.Array, "MaxItems", property);
            element.MaxItems = Convert.ToInt64(maxItems);
        }

        if (attribute.UniqueItems is { } uniqueItems)
        {
            RequireKind(element, ElementKind.Array, "UniqueItems", property);
            element.UniqueItems = Convert.ToBoolean(uniqueItems);
        }

        if (attribute.ShowIf is { } controllerName)
        {
            element.ShowIf = BuildCondition(controllerName, attribute, property, siblings, keys);
        }

        // A bound written as `Min = 0` boxes an int and a bound written as
        // `Min = 0.0` boxes a double, so passing it through FromClr is what
        // keeps `"minimum": 0` from becoming `"minimum": 0.0`.
        void SetBound(object? value, string what, Action<JsonNode?> assign)
        {
            if (value is null)
            {
                return;
            }

            if (element.Kind is not (ElementKind.Integer or ElementKind.Number))
            {
                throw new InvalidOperationException(
                    $"{Describe(property)}: {what} applies only to integer and number elements, "
                    + $"not {element.Kind}");
            }

            assign(JsonUtil.FromClr(value));
        }
    }

    private static Condition BuildCondition(
        string controllerName,
        ConfigAttribute attribute,
        PropertyInfo property,
        IReadOnlyList<PropertyInfo> siblings,
        IReadOnlyDictionary<string, string> keys)
    {
        if (controllerName == property.Name)
        {
            throw new InvalidOperationException(
                $"{Describe(property)}: a config element cannot depend on itself");
        }

        var controller = siblings.FirstOrDefault(p => p.Name == controllerName)
            ?? throw new InvalidOperationException(
                $"{Describe(property)}: ShowIf = \"{controllerName}\" names no property of this "
                + "class — a condition can only reference a sibling config property");

        // Coerce through the controller's own type so the compared value gets
        // the same JSON representation the controller's schema uses (an enum
        // property compares against its choice string, not the CLR member name).
        var (controllerType, _) = UnwrapNullable(controller);
        var value = attribute.ShowIfValue is null
            ? null
            : ToConfigValue(controllerType, attribute.ShowIfValue, controller);
        return Condition.Equal(keys[controllerName], value);
    }

    private static void RequireKind(
        ElementSchema element,
        ElementKind kind,
        string what,
        PropertyInfo property)
    {
        if (element.Kind != kind)
        {
            throw new InvalidOperationException(
                $"{Describe(property)}: {what} applies only to {kind} elements, not {element.Kind}");
        }
    }

    // -----------------------------------------------------------------------
    // Value conversion
    // -----------------------------------------------------------------------

    /// <summary>
    /// Convert a declared default (or a <c>ShowIf</c> value) into the JSON the
    /// schema stores, viewed through the property's own type — so an enum
    /// becomes its choice string and an integer property's <c>0</c> stays
    /// <c>0</c>.
    /// </summary>
    internal static JsonNode? ToConfigValue(Type coreType, object? value, PropertyInfo property)
    {
        if (value is null)
        {
            return null;
        }

        if (coreType.IsEnum)
        {
            // Attribute arguments arrive boxed as the enum's underlying type
            // when written as a cast, and as the enum when written as a member.
            var member = value is string name
                ? name
                : EnumChoiceName(coreType, Enum.ToObject(coreType, value));
            return JsonValue.Create(member);
        }

        if (value is IConfigElementType custom)
        {
            return custom.WriteConfigValue();
        }

        // An integral literal on a number property must still export as a float,
        // and vice versa, so the *property* type decides the flavour.
        return ScalarKind(coreType) switch
        {
            ElementKind.Number => JsonUtil.Number(Convert.ToDouble(value)),
            ElementKind.Integer => JsonUtil.Number(Convert.ToInt64(value)),
            ElementKind.Boolean => JsonValue.Create(Convert.ToBoolean(value)),
            ElementKind.String => JsonValue.Create(Convert.ToString(value)),
            _ => JsonUtil.FromClr(value),
        };
    }

    /// <summary>
    /// Parse one deployment-config value into <paramref name="targetType"/>.
    /// <paramref name="context"/> names the element in any error.
    /// </summary>
    internal static object? ReadValue(Type targetType, JsonNode? node, string context)
    {
        var (coreType, _) = UnwrapNullableType(targetType);

        if (node is null)
        {
            return targetType.IsValueType && Nullable.GetUnderlyingType(targetType) is null
                ? Activator.CreateInstance(targetType)
                : null;
        }

        if (TryGetValueReader(coreType, out var reader))
        {
            return reader.Invoke(null, [node]);
        }

        if (coreType.IsEnum)
        {
            var text = JsonUtil.AsString(node)
                ?? throw new InvalidOperationException(
                    $"{context}: expected a string for enum {coreType.Name}, got {PythonJson.Dump(node)}");
            return ParseEnumChoice(coreType, text, context);
        }

        if (TryGetCollectionItemType(coreType, out var itemType))
        {
            if (node is not JsonArray array)
            {
                throw new InvalidOperationException(
                    $"{context}: expected an array, got {PythonJson.Dump(node)}");
            }

            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(itemType))!;
            var index = 0;
            foreach (var item in array)
            {
                list.Add(ReadValue(itemType, item, $"{context}[{index}]"));
                index++;
            }

            if (coreType.IsArray)
            {
                var typed = Array.CreateInstance(itemType, list.Count);
                list.CopyTo(typed, 0);
                return typed;
            }

            if (coreType.IsAssignableFrom(list.GetType()))
            {
                return list;
            }

            // A concrete collection type (e.g. Collection<T>) that takes an
            // IEnumerable<T>; fall back to its list constructor.
            return Activator.CreateInstance(coreType, list)
                ?? throw new InvalidOperationException($"{context}: cannot build {coreType.Name}");
        }

        switch (ScalarKind(coreType))
        {
            case ElementKind.Boolean:
                return JsonUtil.AsBool(node)
                    ?? throw Mismatch(context, "a boolean", node);
            case ElementKind.String:
                return JsonUtil.AsString(node)
                    ?? throw Mismatch(context, "a string", node);
            case ElementKind.Integer:
            {
                // JSON does not distinguish int from float; accept a whole float
                // as pydoover does.
                long? number = JsonUtil.AsLong(node);
                if (number is null && JsonUtil.AsDouble(node) is { } asDouble
                    && asDouble == Math.Floor(asDouble))
                {
                    number = (long)asDouble;
                }

                return Convert.ChangeType(
                    number ?? throw Mismatch(context, "an integer", node),
                    coreType);
            }

            case ElementKind.Number:
            {
                var number = JsonUtil.AsDouble(node) ?? throw Mismatch(context, "a number", node);
                return Convert.ChangeType(number, coreType);
            }
        }

        if (coreType == typeof(JsonNode) || coreType == typeof(JsonObject) || coreType == typeof(JsonArray))
        {
            return JsonUtil.Clone(node);
        }

        // A nested object.
        var properties = ConfigProperties(coreType);
        var elements = BuildElements(coreType, basePosition: 1);
        return Construct(coreType, properties, elements, node);
    }

    private static InvalidOperationException Mismatch(string context, string expected, JsonNode? node) =>
        new($"{context}: expected {expected}, got {PythonJson.Dump(node)}");

    /// <summary>
    /// Load one element per its schema: a required-but-missing element is an
    /// error; otherwise the schema default applies when the key is absent or
    /// null.
    /// <para>
    /// An inactive conditional element takes its own default and is never
    /// reported missing, however required it is — pydoover skips the required
    /// check for a field the deployment was never asked to fill in.
    /// </para>
    /// </summary>
    internal static object? LoadElement(
        Type targetType,
        JsonNode? data,
        ElementSchema element,
        IReadOnlyList<ElementSchema> siblings)
    {
        var key = element.Name;
        var present = data is JsonObject obj && obj.TryGetPropertyValue(key, out _);
        var value = present ? JsonUtil.Get(data, key) : null;

        if (!present && !element.ConditionHolds(data, siblings))
        {
            return ReadValue(targetType, element.Default, $"inactive conditional config element '{key}'");
        }

        if (present && value is not null)
        {
            return ReadValue(targetType, value, $"config element '{key}'");
        }

        if (!element.IsRequired)
        {
            // Absent or null: fall back to the declared default. A missing
            // default means the element is optional-with-null.
            return ReadValue(targetType, element.Default, $"config element '{key}' default");
        }

        if (present)
        {
            // Required but explicitly null in the config.
            return ReadValue(targetType, value, $"config element '{key}'");
        }

        throw new InvalidOperationException(
            $"required config element '{key}' not found in deployment config");
    }

    private static object Construct(
        Type type,
        IReadOnlyList<PropertyInfo> properties,
        IReadOnlyList<ElementSchema> elements,
        JsonNode? data)
    {
        var values = new object?[properties.Count];
        for (var i = 0; i < properties.Count; i++)
        {
            values[i] = LoadElement(properties[i].PropertyType, data, elements[i], elements);
        }

        // A record (or any type with only a parameterised constructor) is built
        // through that constructor, matching parameters to properties by name;
        // everything else is built empty and filled through its setters.
        var parameterless = type.GetConstructor(Type.EmptyTypes);
        if (parameterless is not null)
        {
            var instance = parameterless.Invoke(null);
            for (var i = 0; i < properties.Count; i++)
            {
                var property = properties[i];
                if (property.SetMethod is null)
                {
                    continue;
                }

                property.SetValue(instance, values[i]);
            }

            return instance;
        }

        var constructor = type.GetConstructors()
            .OrderByDescending(c => c.GetParameters().Length)
            .FirstOrDefault()
            ?? throw new InvalidOperationException($"config type {type.Name} has no usable constructor");

        var arguments = constructor.GetParameters().Select(parameter =>
        {
            var index = properties.ToList().FindIndex(p =>
                string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                return values[index];
            }

            if (parameter.HasDefaultValue)
            {
                return parameter.DefaultValue;
            }

            throw new InvalidOperationException(
                $"config type {type.Name}: constructor parameter '{parameter.Name}' matches no "
                + "config property");
        }).ToArray();

        return constructor.Invoke(arguments);
    }

    // -----------------------------------------------------------------------
    // Type inspection
    // -----------------------------------------------------------------------

    private static ElementKind? ScalarKindOrNull(Type type) => Type.GetTypeCode(type) switch
    {
        TypeCode.Boolean => ElementKind.Boolean,
        TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or TypeCode.UInt16
            or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 =>
            ElementKind.Integer,
        TypeCode.Single or TypeCode.Double or TypeCode.Decimal => ElementKind.Number,
        TypeCode.String or TypeCode.Char => ElementKind.String,
        _ => null,
    };

    private static ElementKind ScalarKind(Type type) => ScalarKindOrNull(type) ?? ElementKind.Object;

    /// <summary>
    /// The property's type with <c>Nullable&lt;T&gt;</c> unwrapped, plus whether
    /// it is nullable at all — including a nullable <em>reference</em> type,
    /// which is where <c>string?</c> differs from <c>string</c>.
    /// </summary>
    internal static (Type CoreType, bool IsNullable) UnwrapNullable(PropertyInfo property)
    {
        var underlying = Nullable.GetUnderlyingType(property.PropertyType);
        if (underlying is not null)
        {
            return (underlying, true);
        }

        if (property.PropertyType.IsValueType)
        {
            return (property.PropertyType, false);
        }

        var nullability = new NullabilityInfoContext().Create(property);
        return (property.PropertyType, nullability.ReadState == NullabilityState.Nullable);
    }

    private static (Type CoreType, bool IsNullable) UnwrapNullableType(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type);
        return underlying is not null ? (underlying, true) : (type, !type.IsValueType);
    }

    private static bool TryGetCollectionItemType(Type type, out Type itemType)
    {
        if (type == typeof(string) || typeof(JsonNode).IsAssignableFrom(type))
        {
            itemType = typeof(object);
            return false;
        }

        if (type.IsArray)
        {
            itemType = type.GetElementType()!;
            return true;
        }

        var enumerable = type.GetInterfaces()
            .Concat(type.IsInterface ? [type] : [])
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
        if (enumerable is not null)
        {
            itemType = enumerable.GetGenericArguments()[0];
            return true;
        }

        itemType = typeof(object);
        return false;
    }

    private static bool TryGetElementFactory(Type type, out MethodInfo factory)
    {
        if (typeof(IConfigElementType).IsAssignableFrom(type))
        {
            factory = type.GetMethod(
                nameof(IConfigElementType.CreateConfigElement),
                BindingFlags.Public | BindingFlags.Static,
                [typeof(string), typeof(string)])
                ?? throw new InvalidOperationException(
                    $"{type.Name} implements IConfigElementType but does not expose a public static "
                    + "CreateConfigElement(string, string)");
            return true;
        }

        factory = null!;
        return false;
    }

    private static bool TryGetValueReader(Type type, out MethodInfo reader)
    {
        if (typeof(IConfigElementType).IsAssignableFrom(type))
        {
            reader = type.GetMethod(
                nameof(IConfigElementType.ReadConfigValue),
                BindingFlags.Public | BindingFlags.Static,
                [typeof(JsonNode)])
                ?? throw new InvalidOperationException(
                    $"{type.Name} implements IConfigElementType but does not expose a public static "
                    + "ReadConfigValue(JsonNode?)");
            return true;
        }

        reader = null!;
        return false;
    }

    // -----------------------------------------------------------------------
    // Enums
    // -----------------------------------------------------------------------

    internal static IEnumerable<JsonNode?> EnumChoices(Type enumType) =>
        enumType.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(f => (JsonNode?)JsonValue.Create(ChoiceOf(f)))
            .ToList();

    private static string ChoiceOf(FieldInfo member) =>
        member.GetCustomAttribute<ConfigChoiceAttribute>()?.Choice
        ?? ConfigNaming.CamelToTitle(member.Name);

    internal static string EnumChoiceName(Type enumType, object value)
    {
        var name = Enum.GetName(enumType, value)
            ?? throw new InvalidOperationException($"{value} is not a member of {enumType.Name}");
        var field = enumType.GetField(name, BindingFlags.Public | BindingFlags.Static)!;
        return ChoiceOf(field);
    }

    private static object ParseEnumChoice(Type enumType, string text, string context)
    {
        foreach (var field in enumType.GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (ChoiceOf(field) == text)
            {
                return field.GetValue(null)!;
            }
        }

        var expected = string.Join(
            "', '",
            enumType.GetFields(BindingFlags.Public | BindingFlags.Static).Select(ChoiceOf));
        throw new InvalidOperationException(
            $"{context}: invalid value '{text}' for enum {enumType.Name}; expected one of: '{expected}'");
    }

    private static string Describe(PropertyInfo property) =>
        $"{property.DeclaringType?.Name}.{property.Name}";
}
