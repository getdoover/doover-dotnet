using System.Text.Json.Nodes;
using Doover.Config;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The config-schema emitter, replayed against schemas pydoover actually
/// produced.
/// <para>
/// Each case builds the same schema by hand and compares the <em>serialized
/// string</em>, so key order is part of the contract — the conditional-field
/// work added an <c>allOf</c> key whose position after <c>required</c> matters
/// as much as its contents.
/// </para>
/// </summary>
public class ConfigSchemaTests
{
    private static JsonNode? Case(string name, string key)
    {
        var cases = Fixture.LoadCompatArray("config_schemas.json");
        var found = cases.FirstOrDefault(c => JsonUtil.GetString(c, "name") == name)
            ?? throw new InvalidOperationException($"no fixture case named '{name}'");
        return JsonUtil.Get(found, key);
    }

    private static void AssertSchemaMatches(SchemaModel built, string name)
    {
        var expected = PythonJson.Dump(Case(name, "schema"), indent: 4);
        var actual = PythonJson.Dump(built.ToJson(), indent: 4);
        Assert.Equal(expected, actual);
    }

    private static ElementSchema ModeEnum(string declaredDefault)
    {
        var element = ElementSchema.Enumeration(
            "Mode", "mode", [JsonValue.Create("radar"), JsonValue.Create("submersible")]);
        element.Default = JsonValue.Create(declaredDefault);
        return element;
    }

    [Fact]
    public void FixtureCorpusIsPresent() =>
        Assert.True(Fixture.LoadCompatArray("config_schemas.json").Count >= 5);

    /// <summary>
    /// The controller's default satisfies the condition, so the <c>if</c> carries
    /// no <c>required</c>: JSON Schema's <c>properties</c> already matches an
    /// absent property, and an omitted controller does default into the branch.
    /// </summary>
    [Fact]
    public void DefaultMatchingTheConditionNeedsNoRequiredInTheIf()
    {
        var schema = new SchemaModel();
        schema.Add(ModeEnum("radar"));
        var depth = ElementSchema.Number("Depth", "depth");
        depth.ShowIf = Condition.Equal("mode", JsonValue.Create("radar"));
        schema.Add(depth);

        AssertSchemaMatches(schema, "default_matches_condition");

        var emitted = schema.ToJson();
        var branch = ((JsonArray)emitted["allOf"]!)[0];
        Assert.Null(JsonUtil.GetPath(branch, "if", "required"));

        // The conditional element is out of the object's own properties/required.
        Assert.Null(JsonUtil.GetPath(emitted, "properties", "depth"));
        Assert.Empty((JsonArray)emitted["required"]!);
    }

    /// <summary>
    /// When the controller's default does <em>not</em> satisfy the condition,
    /// the <c>if</c> gains <c>required: [controller]</c> — otherwise the branch
    /// would fire on a config that omits the controller entirely.
    /// </summary>
    [Fact]
    public void DefaultDifferingFromTheConditionRequiresTheController()
    {
        var schema = new SchemaModel();
        schema.Add(ModeEnum("submersible"));
        var depth = ElementSchema.Number("Depth", "depth");
        depth.ShowIf = Condition.Equal("mode", JsonValue.Create("radar"));
        schema.Add(depth);

        AssertSchemaMatches(schema, "default_differs_from_condition");
    }

    /// <summary>
    /// Elements sharing a controller <em>and</em> a condition share one branch,
    /// in declaration order; a different condition on the same controller is its
    /// own branch. <c>then.required</c> is omitted entirely when nothing in the
    /// branch is required.
    /// </summary>
    [Fact]
    public void SharedConditionsCollapseIntoOneBranch()
    {
        var schema = new SchemaModel();
        schema.Add(ModeEnum("radar"));

        var depth = ElementSchema.Number("Depth", "depth");
        depth.ShowIf = Condition.Equal("mode", JsonValue.Create("radar"));
        schema.Add(depth);

        var offset = ElementSchema.Number("Offset", "offset");
        offset.Default = JsonUtil.Number(0.0);
        offset.ShowIf = Condition.Equal("mode", JsonValue.Create("radar"));
        schema.Add(offset);

        var probe = ElementSchema.String("Probe", "probe");
        probe.ShowIf = Condition.Equal("mode", JsonValue.Create("submersible"));
        schema.Add(probe);

        var always = ElementSchema.Boolean("Always", "always");
        always.Default = JsonValue.Create(true);
        schema.Add(always);

        AssertSchemaMatches(schema, "shared_and_distinct_branches");

        var branches = (JsonArray)schema.ToJson()["allOf"]!;
        Assert.Equal(2, branches.Count);

        var radarProperties = (JsonObject)JsonUtil.GetPath(branches[0], "then", "properties")!;
        Assert.Equal(["depth", "offset"], radarProperties.Select(p => p.Key).ToArray());
    }

    /// <summary>
    /// Conditions work the same one level down: a nested object runs the same
    /// builder, so its own <c>allOf</c> sits after its <c>required</c> and before
    /// <c>x-collapsible</c>.
    /// </summary>
    [Fact]
    public void NestedObjectsGetTheirOwnConditionalBranches()
    {
        var useFilter = ElementSchema.Boolean("Use Filter", "use_filter");
        useFilter.Default = JsonValue.Create(false);
        useFilter.Position = 1;

        var alpha = ElementSchema.Number("Filter Alpha", "filter_alpha");
        alpha.Default = JsonUtil.Number(0.5);
        alpha.Position = 2;
        alpha.ShowIf = Condition.Equal("use_filter", JsonValue.Create(true));

        var window = ElementSchema.Integer("Filter Window", "filter_window");
        window.Position = 3;
        window.ShowIf = Condition.Equal("use_filter", JsonValue.Create(true));

        var tuning = ElementSchema.Object("Tuning", "tuning", [useFilter, alpha, window]);
        tuning.Default = new JsonObject();

        var advanced = ElementSchema.Boolean("Advanced Mode", "advanced_mode");
        advanced.Default = JsonValue.Create(false);

        var threshold = ElementSchema.Number("Threshold", "threshold");
        threshold.ShowIf = Condition.Equal("advanced_mode", JsonValue.Create(true));

        // pydoover's declaration order here is advanced_mode, threshold, tuning:
        // the Object is attached to the class after the plain elements.
        var schema = new SchemaModel();
        schema.Add(advanced);
        schema.Add(threshold);
        schema.Add(tuning);

        AssertSchemaMatches(schema, "nested_object_conditions");

        var nested = (JsonObject)JsonUtil.GetPath(schema.ToJson(), "properties", "tuning")!;
        Assert.Equal(
            [
                "title", "x-name", "x-hidden", "type", "x-required", "default", "x-position",
                "properties", "additionalElements", "required", "allOf", "x-collapsible",
                "x-defaultCollapsed",
            ],
            nested.Select(p => p.Key).ToArray());
    }

    /// <summary>The application marker elements, in declaration order.</summary>
    private sealed class AppElements
    {
        public ApplicationInterpreterHidden InterpreterHidden { get; set; }

        public ApplicationFullWidth InterpreterFullWidth { get; set; }

        public ApplicationPosition DvAppPosition { get; set; }

        public ApplicationDefaultOpen DvAppDefaultOpen { get; set; }
    }

    [Fact]
    public void ApplicationMarkerElementsMatchPydoover()
    {
        AssertSchemaMatches(ConfigReflection.BuildSchema<AppElements>(), "application_elements");

        // And they load their declared defaults from an empty config, as the
        // fixture's `loads` half records.
        var loaded = ConfigReflection.Load<AppElements>(new JsonObject());
        Assert.False(loaded.InterpreterHidden.Value);
        Assert.False(loaded.InterpreterFullWidth.Value);
        Assert.Equal(100, loaded.DvAppPosition.Value);
        Assert.Null(loaded.DvAppDefaultOpen.Value);
    }

    // -- The loading half, through the attribute reflection ------------------

    /// <summary>
    /// <c>Depth</c> is nullable because pydoover leaves an inactive conditional
    /// element <c>NotSet</c>; a C# property has to hold something, and
    /// <c>null</c> is the honest reading of "the deployment was never asked for
    /// this".
    /// </summary>
    private sealed class RadarConfig
    {
        [Config(Default = "radar")]
        public string Mode { get; set; } = string.Empty;

        // `Required` keeps the property demanded while the condition holds;
        // nullable is what "pydoover left it NotSet" reads as when it doesn't.
        [Config(Required = true, ShowIf = nameof(Mode), ShowIfValue = "radar")]
        public double? Depth { get; set; }
    }

    [Fact]
    public void AnInactiveConditionalFieldIsNotRequired()
    {
        // The condition holds (Mode's default is "radar") → the field is
        // required, and pydoover raises "Required config element depth not found".
        var error = Assert.Throws<InvalidOperationException>(
            () => ConfigReflection.Load<RadarConfig>(new JsonObject()));
        Assert.Contains("depth", error.Message, StringComparison.Ordinal);

        // The condition does not hold → the field is skipped, not demanded.
        var inactive = ConfigReflection.Load<RadarConfig>(
            new JsonObject { ["mode"] = "submersible" });
        Assert.Equal("submersible", inactive.Mode);
        Assert.Null(inactive.Depth);

        var active = ConfigReflection.Load<RadarConfig>(
            new JsonObject { ["mode"] = "radar", ["depth"] = 1.5 });
        Assert.Equal(1.5, active.Depth);
    }

    /// <summary>
    /// The reflection emits the condition against the controller's <em>config
    /// key</em> and its type's JSON flavour, so a renamed property still
    /// resolves.
    /// </summary>
    private sealed class RenamedController
    {
        [Config(Name = "sensor_kind", Default = 1)]
        public long Kind { get; set; }

        [Config(ShowIf = nameof(Kind), ShowIfValue = 2)]
        public string? Extra { get; set; }
    }

    [Fact]
    public void ARenamedControllerIsReferencedByItsConfigKey()
    {
        var schema = ConfigReflection.BuildSchema<RenamedController>().ToJson();
        var branch = ((JsonArray)schema["allOf"]!)[0];

        Assert.Equal(
            "2",
            PythonJson.Dump(JsonUtil.GetPath(branch, "if", "properties", "sensor_kind", "const")));
        Assert.Equal(
            "[\"sensor_kind\"]",
            PythonJson.Dump(JsonUtil.GetPath(branch, "if", "required")));

        Assert.Null(ConfigReflection.Load<RenamedController>(new JsonObject()).Extra);
        var loaded = ConfigReflection.Load<RenamedController>(
            new JsonObject { ["sensor_kind"] = 2, ["extra"] = "x" });
        Assert.Equal("x", loaded.Extra);
    }

    /// <summary>
    /// A custom title that does not sanitize back to the property's key is a
    /// declaration error — pydoover derives the key <em>from</em> the title, so
    /// the two languages would otherwise disagree on it.
    /// </summary>
    private sealed class MismatchedTitle
    {
        [Config(Title = "Completely Different")]
        public double SensorMinimumMa { get; set; }
    }

    [Fact]
    public void ATitleThatDoesNotSanitizeBackToTheKeyIsRejected()
    {
        var error = Assert.Throws<InvalidOperationException>(
            ConfigReflection.BuildSchema<MismatchedTitle>);
        Assert.Contains("sensor_minimum_ma", error.Message, StringComparison.Ordinal);
    }
}
