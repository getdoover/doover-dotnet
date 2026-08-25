using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Config;

/// <summary>
/// <c>doover_config.json</c> read-merge-write, mirroring pydoover
/// <c>config.Schema.export()</c> (and the identical <c>ui.UI.export()</c>):
/// <code>
/// data = json.loads(fp.read_text()) if fp.exists() else {}
/// data.setdefault(app_name, {})["config_schema"] = cls.to_schema()
/// fp.write_text(json.dumps(data, indent=4))
/// </code>
/// <para>
/// Every other key — and the order of all of them — is preserved, because the
/// file is shared with whatever else the app's repository keeps in it.
/// </para>
/// </summary>
public static class ConfigExport
{
    /// <summary>
    /// Read <paramref name="path"/> (if present), set
    /// <c>data[appName]["config_schema"]</c> and write the file back with
    /// Python <c>json.dumps(indent=4)</c> formatting.
    /// </summary>
    public static void WriteConfigSchema(string path, string appName, JsonNode? schema) =>
        WriteAppEntry(path, appName, "config_schema", schema);

    /// <summary>
    /// As <see cref="WriteConfigSchema"/> but for
    /// <c>data[appName]["ui_schema"]</c> — pydoover <c>ui.UI.export()</c>.
    /// </summary>
    public static void WriteUiSchema(string path, string appName, JsonNode? ui) =>
        WriteAppEntry(path, appName, "ui_schema", ui);

    /// <summary>
    /// The bytes <see cref="WriteConfigSchema"/> would write, without touching
    /// the filesystem — useful for checking an export in a test.
    /// </summary>
    public static string RenderAppEntry(JsonNode? existing, string appName, string key, JsonNode? value)
    {
        var data = existing as JsonObject ?? new JsonObject();
        if (data.TryGetPropertyValue(appName, out var app) && app is JsonObject appObject)
        {
            appObject[key] = JsonUtil.Clone(value);
        }
        else
        {
            data[appName] = new JsonObject { [key] = JsonUtil.Clone(value) };
        }

        return PythonJson.Dump(data, indent: 4);
    }

    private static void WriteAppEntry(string path, string appName, string key, JsonNode? value)
    {
        JsonNode? existing = null;
        if (File.Exists(path))
        {
            try
            {
                existing = JsonUtil.Parse(File.ReadAllText(path));
            }
            catch (IOException e)
            {
                throw new DooverException($"reading '{path}': {e.Message}", e);
            }
        }

        var text = RenderAppEntry(existing, appName, key, value);
        try
        {
            // No trailing newline: Python's `fp.write_text(json.dumps(...))`
            // writes exactly the dump.
            File.WriteAllText(path, text);
        }
        catch (IOException e)
        {
            throw new DooverException($"writing '{path}': {e.Message}", e);
        }
    }
}
