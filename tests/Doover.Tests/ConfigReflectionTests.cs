using System.Text.Json.Nodes;
using Doover.Config;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The type-to-element mapping: which CLR shape becomes which config element,
/// and how a deployment config loads back into it.
/// </summary>
public class ConfigReflectionTests
{
    /// <summary>
    /// A nested object declared as a record — the shape most people reach for.
    /// Loading goes through the primary constructor, matching parameters to
    /// config properties by name.
    /// </summary>
    private sealed record Point(
        [property: Config(Description = "Level / depth in metres")] double Level,
        [property: Config(Description = "Volume in litres")] double Volume);

    private enum Mode
    {
        Submersible,
        RadarInverted,

        [ConfigChoice("radar-legacy")]
        Legacy,
    }

    private sealed class Everything
    {
        [Config(Description = "Analog input pin", Min = 0, Max = 15)]
        public int Pin { get; set; }

        [Config(Default = 4.0, Min = 0.0, MultipleOf = 0.5)]
        public double Threshold { get; set; }

        [Config(Length = 32, Pattern = @"^[a-z]+$", Default = "tank")]
        public string Name { get; set; } = "tank";

        [Config(Default = Mode.Submersible)]
        public Mode Mode { get; set; }

        [Config(ItemTitle = "Curve Point", MinItems = 2, MaxItems = 32)]
        public List<Point> Curve { get; set; } = [];

        [Config(ItemTitle = "Extra Pin")]
        public int[] ExtraPins { get; set; } = [];

        [Config(Description = "Optional override")]
        public double? Override { get; set; }

        [Config(Hidden = true, Advanced = true, Deprecated = true, Default = false)]
        public bool Legacy { get; set; }

        [ConfigIgnore]
        public string Computed => "not config";
    }

    [Fact]
    public void ClrShapesMapToTheExpectedElementKinds()
    {
        var schema = ConfigReflection.BuildSchema<Everything>();
        var byName = schema.Elements.ToDictionary(e => e.Name);

        Assert.Equal(
            ["pin", "threshold", "name", "mode", "curve", "extra_pins", "override", "legacy"],
            schema.Elements.Select(e => e.Name).ToArray());

        Assert.Equal(ElementKind.Integer, byName["pin"].Kind);
        Assert.Equal(ElementKind.Number, byName["threshold"].Kind);
        Assert.Equal(ElementKind.String, byName["name"].Kind);
        Assert.Equal(ElementKind.Enum, byName["mode"].Kind);
        Assert.Equal(ElementKind.Array, byName["curve"].Kind);
        Assert.Equal(ElementKind.Array, byName["extra_pins"].Kind);
        Assert.Equal(ElementKind.Number, byName["override"].Kind);
        Assert.Equal(ElementKind.Boolean, byName["legacy"].Kind);

        // A [ConfigIgnore] property is not an element at all.
        Assert.DoesNotContain("computed", byName.Keys);
    }

    [Fact]
    public void BoundsKeepTheFlavourOfTheLiteralTheyWereWrittenAs()
    {
        var json = ConfigReflection.BuildSchema<Everything>().ToJson();

        // `Min = 0` on an integer element stays an integer; `Min = 0.0` on a
        // number element stays a float. Getting this wrong changes the schema.
        Assert.Equal("0", PythonJson.Dump(JsonUtil.GetPath(json, "properties", "pin", "minimum")));
        Assert.Equal("15", PythonJson.Dump(JsonUtil.GetPath(json, "properties", "pin", "maximum")));
        Assert.Equal(
            "0.0",
            PythonJson.Dump(JsonUtil.GetPath(json, "properties", "threshold", "minimum")));
        Assert.Equal(
            "0.5",
            PythonJson.Dump(JsonUtil.GetPath(json, "properties", "threshold", "multipleOf")));
    }

    [Fact]
    public void StringAndArrayConstraintsLandOnTheRightKeys()
    {
        var json = ConfigReflection.BuildSchema<Everything>().ToJson();
        var name = JsonUtil.GetPath(json, "properties", "name");
        var curve = JsonUtil.GetPath(json, "properties", "curve");

        Assert.Equal(32, JsonUtil.AsLong(JsonUtil.Get(name, "length")));
        Assert.Equal("^[a-z]+$", JsonUtil.GetString(name, "pattern"));

        Assert.Equal(2, JsonUtil.AsLong(JsonUtil.Get(curve, "minItems")));
        Assert.Equal(32, JsonUtil.AsLong(JsonUtil.Get(curve, "maxItems")));

        // The item element takes its title from ItemTitle, and its key from
        // sanitizing that title — as pydoover's Array(element=…) does.
        var items = JsonUtil.Get(curve, "items");
        Assert.Equal("Curve Point", JsonUtil.GetString(items, "title"));
        Assert.Equal("curve_point", JsonUtil.GetString(items, "x-name"));
        Assert.Equal("object", JsonUtil.GetString(items, "type"));

        // A nested object's children are 1-based, unlike the root's 0-based.
        Assert.Equal(
            1,
            JsonUtil.AsLong(JsonUtil.GetPath(items, "properties", "level", "x-position")));
        Assert.Equal(
            2,
            JsonUtil.AsLong(JsonUtil.GetPath(items, "properties", "volume", "x-position")));
        // An array's item element itself carries no position.
        Assert.Null(JsonUtil.Get(items, "x-position"));
    }

    [Fact]
    public void EnumChoicesSplitOnCamelCaseUnlessRenamed()
    {
        var json = ConfigReflection.BuildSchema<Everything>().ToJson();
        var mode = JsonUtil.GetPath(json, "properties", "mode");

        // The `enum` key comes first, as pydoover's Enum.to_dict() puts it.
        Assert.Equal("enum", ((JsonObject)mode!).First().Key);
        Assert.Equal(
            """["Submersible","Radar Inverted","radar-legacy"]""",
            PythonJson.Dump(JsonUtil.Get(mode, "enum")));
        Assert.Equal("""["string","null"]""", PythonJson.Dump(JsonUtil.Get(mode, "type")));
    }

    [Fact]
    public void FlagsAndNullabilityDriveRequiredness()
    {
        var json = ConfigReflection.BuildSchema<Everything>().ToJson();

        // No default and not nullable → required.
        Assert.Equal("""["pin","curve","extra_pins"]""", PythonJson.Dump(JsonUtil.Get(json, "required")));

        // A nullable property is pydoover's default=None: optional, emitting null.
        var optional = JsonUtil.GetPath(json, "properties", "override");
        Assert.Equal(false, JsonUtil.AsBool(JsonUtil.Get(optional, "x-required")));
        Assert.True(((JsonObject)optional!).ContainsKey("default"));
        Assert.Null(JsonUtil.Get(optional, "default"));

        var legacy = JsonUtil.GetPath(json, "properties", "legacy");
        Assert.Equal(true, JsonUtil.AsBool(JsonUtil.Get(legacy, "x-hidden")));
        Assert.Equal(true, JsonUtil.AsBool(JsonUtil.Get(legacy, "x-advanced")));
        Assert.Equal(true, JsonUtil.AsBool(JsonUtil.Get(legacy, "deprecated")));
    }

    [Fact]
    public void ADeploymentConfigLoadsBackIntoEveryShape()
    {
        var loaded = ConfigReflection.Load<Everything>(new JsonObject
        {
            ["pin"] = 3,
            ["threshold"] = 12,
            ["name"] = "sump",
            ["mode"] = "radar-legacy",
            ["curve"] = new JsonArray(
                new JsonObject { ["level"] = 0, ["volume"] = 0 },
                new JsonObject { ["level"] = 0.5, ["volume"] = 250 }),
            ["extra_pins"] = new JsonArray(1, 2, 3),
            ["override"] = 7.5,
        });

        Assert.Equal(3, loaded.Pin);
        // An integer in the config loads into a double property, as pydoover's
        // duck typing would.
        Assert.Equal(12.0, loaded.Threshold);
        Assert.Equal("sump", loaded.Name);
        Assert.Equal(Mode.Legacy, loaded.Mode);
        Assert.Equal([1, 2, 3], loaded.ExtraPins);
        Assert.Equal(7.5, loaded.Override);

        // The nested records came through their primary constructor.
        Assert.Equal(2, loaded.Curve.Count);
        Assert.Equal(0.5, loaded.Curve[1].Level);
        Assert.Equal(250.0, loaded.Curve[1].Volume);

        // And the omitted keys fell back to their declared defaults.
        Assert.False(loaded.Legacy);
    }

    [Fact]
    public void AMissingRequiredElementNamesTheKey()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => ConfigReflection.Load<Everything>(new JsonObject { ["curve"] = new JsonArray() }));
        Assert.Contains("'pin'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownEnumChoiceListsTheValidOnes()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => ConfigReflection.Load<Everything>(new JsonObject
            {
                ["pin"] = 1,
                ["curve"] = new JsonArray(),
                ["extra_pins"] = new JsonArray(),
                ["mode"] = "Ultrasonic",
            }));

        Assert.Contains("Ultrasonic", error.Message, StringComparison.Ordinal);
        Assert.Contains("Radar Inverted", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACollectionWithoutAnItemTitleIsADeclarationError()
    {
        var error = Assert.Throws<InvalidOperationException>(
            ConfigReflection.BuildSchema<MissingItemTitle>);
        Assert.Contains("ItemTitle", error.Message, StringComparison.Ordinal);
    }

    private sealed class MissingItemTitle
    {
        public List<double> Points { get; set; } = [];
    }

    [Fact]
    public void ABoundOnTheWrongElementKindIsADeclarationError()
    {
        var error = Assert.Throws<InvalidOperationException>(
            ConfigReflection.BuildSchema<PatternOnANumber>);
        Assert.Contains("Pattern applies only to String", error.Message, StringComparison.Ordinal);
    }

    private sealed class PatternOnANumber
    {
        [Config(Pattern = "nope")]
        public double Value { get; set; }
    }

    [Fact]
    public void RequiredAndDefaultTogetherIsADeclarationError()
    {
        var error = Assert.Throws<InvalidOperationException>(
            ConfigReflection.BuildSchema<RequiredWithDefault>);
        Assert.Contains("contradict", error.Message, StringComparison.Ordinal);
    }

    private sealed class RequiredWithDefault
    {
        [Config(Required = true, Default = 1.0)]
        public double? Value { get; set; }
    }

    [Fact]
    public void ASchemaLevelAttributeSetsTheRootTitleAndAdvancedFlag()
    {
        var json = ConfigReflection.BuildSchema<NamedSchema>().ToJson();
        Assert.Equal("my_schema", JsonUtil.GetString(json, "title"));
        Assert.Equal(true, JsonUtil.AsBool(JsonUtil.Get(json, "x-advanced")));
    }

    [Config(Title = "my_schema", Advanced = true)]
    private sealed class NamedSchema
    {
        [Config(Default = 1.0)]
        public double Value { get; set; }
    }

    [Fact]
    public void AConfiglessAppHasAnEmptySchemaAndDemandsNothing()
    {
        var json = ConfigReflection.BuildSchema<NoConfig>().ToJson();

        Assert.Equal("$default", JsonUtil.GetString(json, "title"));
        Assert.Empty((JsonObject)JsonUtil.Get(json, "properties")!);
        Assert.Empty((JsonArray)JsonUtil.Get(json, "required")!);
        Assert.NotNull(ConfigReflection.Load<NoConfig>(new JsonObject()));
    }
}
