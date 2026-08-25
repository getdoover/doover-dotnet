using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Config;

/// <summary>
/// The deployment config as raw JSON — the untyped half of pydoover's
/// <c>config</c> package, for apps that would rather read keys than declare a
/// schema. It comes from <c>CONFIG_FP</c> in development and from the
/// <c>deployment_config</c> channel in production.
/// </summary>
public sealed class DeploymentConfig
{
    public DeploymentConfig(JsonNode? root = null)
    {
        Root = root ?? new JsonObject();
    }

    public JsonNode? Root { get; }

    public static DeploymentConfig FromFile(string path)
    {
        try
        {
            return new DeploymentConfig(JsonUtil.Parse(File.ReadAllText(path)));
        }
        catch (IOException e)
        {
            throw new DooverException($"reading config '{path}': {e.Message}", e);
        }
    }

    /// <summary>Raw value at a top-level key.</summary>
    public JsonNode? Get(string key) => JsonUtil.Get(Root, key);

    public string? GetString(string key) => JsonUtil.AsString(Get(key));

    public double? GetDouble(string key) => JsonUtil.AsDouble(Get(key));

    public long? GetInt64(string key) => JsonUtil.AsLong(Get(key));

    public bool? GetBool(string key) => JsonUtil.AsBool(Get(key));

    /// <summary>Load this config into a typed schema class.</summary>
    public T As<T>() => ConfigReflection.Load<T>(Root);

    public override string ToString() => PythonJson.Dump(Root);
}
