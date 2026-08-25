using System.Text.Json.Nodes;
using Doover.Testing;
using Doover.Ui;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The <c>ui_cmds</c> command protocol and the <c>ui_state</c> publish, plus the
/// <c>$config.app()</c> reference resolution the published schema goes through.
/// </summary>
public class UiRuntimeTests
{
    private const string AppKey = "my_app";

    [Fact]
    public void AnAggregateUpdateRefreshesTheCachedValuesWithoutDispatching()
    {
        var backend = new MockChannelBackend();
        var ui = new UiRuntime(backend, AppKey);
        ui.SetInteractions(["pump"]);

        var command = ui.HandleEvent(new ChannelEvent(
            EventNames.AggregateUpdate,
            UiRuntime.UiCmdsChannel,
            new JsonObject
            {
                ["aggregate"] = new JsonObject
                {
                    ["data"] = new JsonObject
                    {
                        [AppKey] = new JsonObject { ["pump"] = true },
                    },
                },
            }));

        Assert.Null(command);
        Assert.Equal(true, JsonUtil.AsBool(ui.GetValue("pump")));
    }

    [Fact]
    public void AnRpcMessageForAKnownInteractionBecomesACommand()
    {
        var ui = new UiRuntime(new MockChannelBackend(), AppKey);
        ui.SetInteractions(["pump"]);

        var command = ui.HandleEvent(CommandEvent("pump", JsonValue.Create(true), messageId: 11));

        Assert.NotNull(command);
        Assert.Equal("pump", command.Name);
        Assert.Equal(true, command.AsBool());
    }

    [Fact]
    public void ACommandForAnUnknownInteractionIsIgnored()
    {
        var ui = new UiRuntime(new MockChannelBackend(), AppKey);
        ui.SetInteractions(["pump"]);

        Assert.Null(ui.HandleEvent(CommandEvent("something_else", JsonValue.Create(true), 11)));
    }

    [Fact]
    public void ACommandStampedForAnotherAppIsIgnored()
    {
        var ui = new UiRuntime(new MockChannelBackend(), AppKey);
        ui.SetInteractions(["pump"]);

        var channelEvent = CommandEvent("pump", JsonValue.Create(true), 11);
        ((JsonObject)channelEvent.MessageData!)["app_key"] = "someone_else";

        Assert.Null(ui.HandleEvent(channelEvent));
    }

    [Fact]
    public async Task WritingBackAValueAlsoRecordsPydooversLogMessage()
    {
        var backend = new MockChannelBackend();
        var ui = new UiRuntime(backend, AppKey);

        await ui.SetValueAsync("pump", JsonValue.Create(true));

        var write = Assert.Single(backend.AggregateWrites);
        Assert.Equal(UiRuntime.UiCmdsChannel, write.Channel);
        Assert.Equal("""{"my_app":{"pump":true}}""", PythonJson.Dump(write.Data));

        var message = Assert.Single(backend.Messages);
        Assert.Equal(
            """{"type":"log","app_key":"my_app","key":"pump","value":true}""",
            PythonJson.Dump(message.Data));
    }

    [Fact]
    public async Task PublishingTheSchemaClearsThenSetsTheAppsSubtree()
    {
        var backend = new MockChannelBackend();
        var ui = new UiRuntime(backend, AppKey);
        var schema = new JsonObject { ["type"] = "uiApplication" };

        Assert.True(await ui.PublishSchemaAsync(schema));

        // pydoover's double write: clear the subtree, then set it, so removed
        // elements don't survive the aggregate merge.
        Assert.Equal(2, backend.AggregateWrites.Count);
        Assert.Equal(
            """{"state":{"children":{"my_app":null}}}""",
            PythonJson.Dump(backend.AggregateWrites[0].Data));
        Assert.Equal(
            """{"state":{"children":{"my_app":{"type":"uiApplication"}}}}""",
            PythonJson.Dump(backend.AggregateWrites[1].Data));

        // max_age_secs = -1, exactly as pydoover's _setup.
        Assert.Equal(-1.0f, backend.AggregateWrites[0].Options.MaxAgeSecs);

        // An unchanged schema publishes nothing the second time.
        Assert.False(await ui.PublishSchemaAsync(schema));
        Assert.Equal(2, backend.AggregateWrites.Count);
    }

    [Theory]
    // A plain reference resolves straight out of the config.
    [InlineData("$config.app().APP_DISPLAY_NAME", """{"APP_DISPLAY_NAME":"Level Sensor"}""", "\"Level Sensor\"")]
    // A typed reference coerces, and an absent key falls back to the literal default.
    [InlineData("$config.app().dv_app_position:number:100", """{"dv_app_position":42}""", "42")]
    [InlineData("$config.app().other_position:number:100", "{}", "100")]
    [InlineData("$config.app().scale:number:1.5", "{}", "1.5")]
    [InlineData("$config.app().interpreter_hidden:boolean:false", "{}", "false")]
    [InlineData("$config.app().interpreter_hidden:boolean:false", """{"interpreter_hidden":true}""", "true")]
    [InlineData("$config.app().interpreter_full_width:boolean:false", "{}", "false")]
    // Older exports carry pydoover's doubled suffix, and deployed configs still
    // contain them; the greedy default group swallows the extra suffix.
    [InlineData("$config.app().hidden:boolean:false:boolean:false", "{}", "false")]
    [InlineData("$config.app().hidden:boolean:false:boolean:false", """{"hidden":true}""", "true")]
    // A missing key with no default resolves to null.
    [InlineData("$config.app().dv_app_default_open:boolean", "{}", "null")]
    // Anything that isn't a config reference is returned untouched.
    [InlineData("$tag.app().level:number:null", "{}", "\"$tag.app().level:number:null\"")]
    [InlineData("$cmds.app().pump", "{}", "\"$cmds.app().pump\"")]
    [InlineData("prefix $config.app().x", "{}", "\"prefix $config.app().x\"")]
    [InlineData("$config.app().", "{}", "\"$config.app().\"")]
    public void ConfigReferencesResolveLikePydoover(string reference, string config, string expected) =>
        Assert.Equal(
            expected,
            PythonJson.Dump(UiRuntime.ResolveSingleRef(reference, JsonUtil.Parse(config))));

    [Fact]
    public void ConfigReferencesResolveRecursivelyThroughTheSchema()
    {
        var schema = new JsonObject
        {
            ["displayString"] = "$config.app().APP_DISPLAY_NAME",
            ["children"] = new JsonObject
            {
                ["a"] = new JsonObject
                {
                    ["hidden"] = "$config.app().hidden:boolean:false:boolean:false",
                },
            },
        };

        var resolved = UiRuntime.ResolveConfigRefs(
            schema, new JsonObject { ["APP_DISPLAY_NAME"] = "X" });

        Assert.Equal("X", JsonUtil.GetString(resolved, "displayString"));
        Assert.Equal(
            false,
            JsonUtil.AsBool(JsonUtil.GetPath(resolved, "children", "a", "hidden")));
    }

    private static ChannelEvent CommandEvent(string method, JsonNode? value, ulong messageId) =>
        new(
            EventNames.MessageCreate,
            UiRuntime.UiCmdsChannel,
            new JsonObject
            {
                ["id"] = messageId,
                ["data"] = new JsonObject
                {
                    ["type"] = "rpc",
                    ["method"] = method,
                    ["request"] = value,
                },
            });
}
