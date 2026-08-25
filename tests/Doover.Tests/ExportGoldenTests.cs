using System.Text.Json.Nodes;
using Doover.Config;
using Doover.Docker;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// Golden-file tests for the declarative framework: the C# replica of
/// <c>analog-level-sensor</c> must reproduce that app's pydoover-generated
/// <c>doover_config.json</c> byte for byte, through the same read-merge-write
/// export path a real app uses.
/// <para>
/// The fixture is a byte-exact copy of the app's checked-in
/// <c>doover_config.json</c>; regenerating it from pydoover is a deliberate,
/// reviewed act.
/// </para>
/// </summary>
public class ExportGoldenTests
{
    private const string AppName = "analog_level_sensor";

    private static JsonNode? GoldenSubtree(string key) =>
        JsonUtil.GetPath(
            Fixture.Load(Path.Combine("Fixtures", "analog_level_sensor_doover_config.json")),
            AppName,
            key);

    [Fact]
    public void ConfigSchemaMatchesTheGoldenFile()
    {
        var built = ConfigReflection.BuildSchema<AnalogLevelSensor.Config>().ToJson();
        Assert.Equal(
            PythonJson.Dump(GoldenSubtree("config_schema"), indent: 4),
            PythonJson.Dump(built, indent: 4));
    }

    [Fact]
    public void UiSchemaMatchesTheGoldenFile()
    {
        var ui = new AnalogLevelSensor.Ui(new AnalogLevelSensor.Tags());
        ui.AssignPositions();

        Assert.Equal(
            PythonJson.Dump(GoldenSubtree("ui_schema"), indent: 4),
            PythonJson.Dump(ui.ToSchema(), indent: 4));
    }

    /// <summary>
    /// The whole export, through the host's <c>export</c> path, re-run over the
    /// real file: the app's checked-in <c>doover_config.json</c> is a full
    /// manifest (image name, build args, lambda config, …) with the two schemas
    /// embedded in it, so re-exporting must leave the file byte-identical.
    /// <para>
    /// This is the test that matters in practice — an export that churns the
    /// file on every run makes the app's diff unreadable — and it pins the
    /// <c>json.dumps(indent=4)</c> formatting and the absence of a trailing
    /// newline along with the schemas.
    /// </para>
    /// </summary>
    [Fact]
    public void ReExportingLeavesTheGoldenFileUnchanged()
    {
        var golden = Fixture.LoadText(
            Path.Combine("Fixtures", "analog_level_sensor_doover_config.json"));
        var path = Path.Combine(Path.GetTempPath(), $"doover-dotnet-export-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, golden);
            Assert.True(DooverHost.WriteExport<AnalogLevelSensor.App>(path, AppName));
            Assert.Equal(golden, File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TheExportPreservesEveryOtherKeyAndTheirOrder()
    {
        var path = Path.Combine(Path.GetTempPath(), $"doover-dotnet-merge-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(
                path,
                """{"other": 1, "my_app": {"id": 42, "config_schema": {"old": true}, "z": null}}""");

            ConfigExport.WriteConfigSchema(path, "my_app", new JsonObject { ["new"] = true });

            var written = JsonUtil.Parse(File.ReadAllText(path));
            Assert.Equal(["other", "my_app"], ((JsonObject)written!).Select(p => p.Key).ToArray());

            var app = (JsonObject)JsonUtil.Get(written, "my_app")!;
            Assert.Equal(["id", "config_schema", "z"], app.Select(p => p.Key).ToArray());
            Assert.Equal("{\"new\":true}", PythonJson.Dump(JsonUtil.Get(app, "config_schema")));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ConfigLoadsTheAppsRealDeploymentConfig()
    {
        var appConfig = Fixture.Load(
            Path.Combine("Fixtures", "analog_level_sensor_app_config.json"));
        var config = ConfigReflection.Load<AnalogLevelSensor.Config>(appConfig);

        Assert.Equal(3, config.AiPin);
        Assert.Equal(0.615, config.FullLevel);
        Assert.Equal(4.0816, config.SensorMaximumMetres);
        Assert.Equal(AnalogLevelSensor.SensorType.Submersible, config.SensorType);

        // The values the fixture omits fall back to the declared defaults.
        Assert.Null(config.PowerPin);
        Assert.Equal(1.0, config.PollingFrequency);
        Assert.True(config.HideVolume);
        Assert.Equal("L", config.VolumeUnits);
        Assert.Equal(100, config.Position.Value);

        // And the volume curve loads as typed nested objects.
        Assert.Equal(11, config.VolumeCurve.Count);
        Assert.Equal(0.0, config.VolumeCurve[0].Level);
        Assert.Equal(600.0, config.VolumeCurve[^1].Volume);
    }
}
