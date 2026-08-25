using System.Text.Json.Nodes;

namespace Doover.Config;

/// <summary>
/// A type that builds its own config element instead of being mapped from its
/// CLR shape — the C# counterpart of doover-rs' <c>ConfigElementBuild</c> +
/// <c>FromConfigValue</c> traits, and of the pydoover helper elements that
/// hard-code their own name and description (<c>config.ApplicationPosition()</c>
/// exports under <c>dv_app_position</c> whatever the attribute is called).
/// <para>
/// Implement it to add a reusable element kind of your own; the built-in doover
/// markers (<see cref="ApplicationPosition"/>, <see cref="TagRef"/>, …) all do.
/// </para>
/// </summary>
public interface IConfigElementType
{
    /// <summary>
    /// Build the element. Implementations may ignore the passed title and name
    /// when the element is a fixed doover-defined one.
    /// </summary>
    static abstract ElementSchema CreateConfigElement(string title, string name);

    /// <summary>Parse an instance out of one deployment-config value.</summary>
    static abstract object? ReadConfigValue(JsonNode? value);

    /// <summary>
    /// This value as JSON — used when the type appears as a declared default or
    /// as the compared value of a <c>ShowIf</c> condition.
    /// </summary>
    JsonNode? WriteConfigValue();
}
