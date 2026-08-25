using System.Text.Json.Nodes;
using Doover.Config;
using Doover.Docker;
using Doover.Models;
using Doover.Rpc;
using Doover.Tags;
using Doover.Ui;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The context handed to every application callback — the surface an app author
/// actually writes against. These check the wiring the convenience methods do on
/// the app's behalf: the app-key namespacing, the UI-command channel default,
/// and validating a notification before it goes out.
/// </summary>
public class DooverContextTests
{
    private const string AppKey = "my_app";

    private sealed class Harness : IAsyncDisposable
    {
        internal required FakeDeviceAgent Agent { get; init; }

        internal required DeviceAgentClient Client { get; init; }

        internal required TagsRuntime Tags { get; init; }

        internal required RpcManager Rpc { get; init; }

        internal required DooverContext Context { get; init; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Agent.DisposeAsync();
        }
    }

    private static async Task<Harness> StartAsync(
        JsonNode? tagValues = null,
        string appKey = AppKey)
    {
        var agent = await FakeDeviceAgent.StartAsync();
        agent.State.SeedAggregate(TagsRuntime.TagChannelName, tagValues ?? new JsonObject());

        var client = DeviceAgentClient.Connect(agent.Uri);
        var hub = new SubscriptionHub(client);
        var tags = new TagsRuntime(client, appKey);
        await tags.SetupAsync(hub);

        var rpc = new RpcManager(client, appKey);
        var ui = new UiRuntime(client, appKey);

        // Nothing here asserts on app events; the subscribe test builds its own
        // context so it can watch them.
        var context = new DooverContext(
            client, hub, appKey, tags, rpc, ui, _ => { }, DooverLog.For<DooverContextTests>());

        return new Harness
        {
            Agent = agent,
            Client = client,
            Tags = tags,
            Rpc = rpc,
            Context = context,
        };
    }

    private static IReadOnlyList<JsonNode?> TagWrites(FakeDeviceAgent agent) => agent.State
        .AggregateWrites
        .Where(write => write.Channel == TagsRuntime.TagChannelName
                        && write.Data is JsonObject { Count: > 0 })
        .Select(write => write.Data)
        .ToList();

    [Fact]
    public async Task SettingTagsNamespacesThemUnderTheAppKey()
    {
        await using var harness = await StartAsync();

        await harness.Context.SetTagsAsync(new Dictionary<string, JsonNode?>
        {
            ["level"] = 42.5,
            ["state"] = "running",
        });
        await harness.Tags.CommitTagsAsync();

        // Every app writes into the one shared channel, so the key is what keeps
        // two apps from overwriting each other.
        Assert.Equal(
            """{"my_app":{"level":42.5,"state":"running"}}""",
            PythonJson.Dump(Assert.Single(TagWrites(harness.Agent))));
    }

    [Fact]
    public async Task AnEmptyAppKeyWritesAtTheChannelRoot()
    {
        // The processor runtime and bare-tag cases use no app namespace.
        await using var harness = await StartAsync(appKey: "");

        await harness.Context.SetTagsAsync(
            new Dictionary<string, JsonNode?> { ["global_flag"] = true });
        await harness.Tags.CommitTagsAsync();

        Assert.Equal(
            """{"global_flag":true}""",
            PythonJson.Dump(Assert.Single(TagWrites(harness.Agent))));
    }

    [Fact]
    public async Task SettingNoTagsWritesNothing()
    {
        await using var harness = await StartAsync();

        await harness.Context.SetTagsAsync(new Dictionary<string, JsonNode?>());
        await harness.Tags.CommitTagsAsync();

        Assert.Empty(TagWrites(harness.Agent));
    }

    [Fact]
    public async Task AReadSeesItsOwnPendingWriteBeforeTheCommit()
    {
        await using var harness = await StartAsync();

        await harness.Context.SetTagAsync("level", 7);

        // Writes are buffered until the end of the loop, but the app must not
        // read a stale value in the meantime.
        Assert.Equal(7L, JsonUtil.AsLong(harness.Context.GetTag("level")));
    }

    [Fact]
    public async Task AnotherAppsTagIsReadableByItsKey()
    {
        await using var harness = await StartAsync(new JsonObject
        {
            ["sensor_app"] = new JsonObject { ["level"] = 12.5 },
            [AppKey] = new JsonObject { ["level"] = 1.0 },
        });

        Assert.Equal(12.5, JsonUtil.AsDouble(harness.Context.GetRemoteTag("sensor_app", "level")));
        // The unqualified read still means this app's own tag.
        Assert.Equal(1.0, JsonUtil.AsDouble(harness.Context.GetTag("level")));
        Assert.Null(harness.Context.GetRemoteTag("no_such_app", "level"));
    }

    [Fact]
    public async Task ATagRefResolvesThroughTheContext()
    {
        await using var harness = await StartAsync(new JsonObject
        {
            ["sensor_app"] = new JsonObject { ["level"] = 3.5 },
        });

        var configured = harness.Context.RemoteTag<double>(new TagRef
        {
            ReferenceName = "upstream",
            AppName = "sensor_app",
            TagName = "level",
        });

        Assert.NotNull(configured);
        Assert.Equal(3.5, configured.GetOr(0));
        Assert.Null(harness.Context.RemoteTag<double>(new TagRef()));
    }

    [Fact]
    public async Task AUiCommandGoesOutOnTheUiCommandsChannel()
    {
        await using var harness = await StartAsync();

        // pydoover's UICommandsManager.call is an RPC call with the channel
        // defaulted; sending it on dv-rpc would never reach the UI.
        var call = harness.Context.CallUiCommandAsync(
            "pump", new JsonObject { ["on"] = true },
            new CallOptions { Timeout = TimeSpan.FromMinutes(2) });

        var request = await WaitForMessageAsync(harness.Agent);
        Assert.Equal(UiRuntime.UiCmdsChannel, request.Channel);
        Assert.Equal("pump", JsonUtil.GetString(request.Data, "method"));
        var requestId = harness.Agent.State.LastMessageId;

        // Complete it the way the responder would, so the call doesn't hang.
        await harness.Rpc.HandleEventAsync(new ChannelEvent(
            EventNames.MessageUpdate,
            UiRuntime.UiCmdsChannel,
            new JsonObject
            {
                ["id"] = requestId,
                ["data"] = new JsonObject
                {
                    ["status"] = new JsonObject { ["code"] = "success" },
                    ["response"] = new JsonObject { ["ok"] = true },
                },
            }));

        Assert.Equal("""{"ok":true}""", PythonJson.Dump(await call));
    }

    [Fact]
    public async Task AnExplicitChannelForAUiCommandIsRespected()
    {
        await using var harness = await StartAsync();

        // Only the dv-rpc default is overridden — a caller naming another channel
        // means it.
        var options = CallOptions.On("custom_cmds");
        options.Timeout = TimeSpan.FromMinutes(2);
        var call = harness.Context.CallUiCommandAsync("pump", null, options);

        var request = await WaitForMessageAsync(harness.Agent);
        Assert.Equal("custom_cmds", request.Channel);
        var requestId = harness.Agent.State.LastMessageId;

        await harness.Rpc.HandleEventAsync(new ChannelEvent(
            EventNames.MessageUpdate,
            "custom_cmds",
            new JsonObject
            {
                ["id"] = requestId,
                ["data"] = new JsonObject
                {
                    ["status"] = new JsonObject { ["code"] = "success" },
                    ["response"] = new JsonObject(),
                },
            }));

        await call;
    }

    [Fact]
    public async Task ANotificationIsValidatedBeforeItIsSent()
    {
        await using var harness = await StartAsync();

        // The server silently replaces a payload it can't deserialise, so a bad
        // notification would otherwise surface as an unreadable phone alert.
        await Assert.ThrowsAsync<InvalidPayloadException>(
            () => harness.Context.SendNotificationAsync(new Notification("   ")));

        Assert.Empty(harness.Agent.State.Messages);
    }

    [Fact]
    public async Task AValidNotificationGoesOutOnTheNotificationsChannel()
    {
        await using var harness = await StartAsync();

        var messageId = await harness.Context.SendNotificationAsync(
            new Notification("Level below 10%").WithTitle("Tank low"));

        Assert.True(messageId > 0);
        var message = Assert.Single(harness.Agent.State.Messages);
        Assert.Equal(Notification.Channel, message.Channel);
        Assert.Equal("Tank low", JsonUtil.GetString(message.Data, "title"));
    }

    [Fact]
    public async Task TheDeploymentConfigIsScopedToThisApp()
    {
        await using var harness = await StartAsync();

        harness.Context.ApplyDeploymentConfig(new JsonObject
        {
            ["applications"] = new JsonObject
            {
                [AppKey] = new JsonObject
                {
                    ["AGENT_ID"] = "4242",
                    ["APP_DISPLAY_NAME"] = "My App",
                    ["threshold"] = 80,
                },
                ["other_app"] = new JsonObject { ["threshold"] = 10 },
            },
        });

        Assert.Equal("4242", JsonUtil.AsString(harness.Context.AgentId));
        Assert.Equal("My App", harness.Context.AppDisplayName);
        // Scoped: the sibling app's value must not leak in.
        Assert.Equal(80L, JsonUtil.AsLong(harness.Context.Config.Get("threshold")));
    }

    [Fact]
    public async Task AConfigWithoutThisAppLeavesAnEmptyConfigRatherThanThrowing()
    {
        await using var harness = await StartAsync();

        // A misconfigured deployment shouldn't take the app down on boot; it gets
        // an empty config and a warning.
        harness.Context.ApplyDeploymentConfig(new JsonObject
        {
            ["applications"] = new JsonObject { ["someone_else"] = new JsonObject() },
        });

        Assert.Null(harness.Context.AgentId);
        Assert.Equal(string.Empty, harness.Context.AppDisplayName);
        Assert.Null(harness.Context.Config.Get("threshold"));
    }

    [Fact]
    public async Task ALiveConfigUpdateReplacesTheSnapshot()
    {
        await using var harness = await StartAsync();

        harness.Context.ApplyDeploymentConfig(Deployment(80));
        var first = harness.Context.Config;

        harness.Context.ApplyDeploymentConfig(Deployment(90));

        // The config can be re-injected while the app runs, so a handle held
        // across loops must not be the way the app reads it.
        Assert.Equal(80L, JsonUtil.AsLong(first.Get("threshold")));
        Assert.Equal(90L, JsonUtil.AsLong(harness.Context.Config.Get("threshold")));

        static JsonObject Deployment(int threshold) => new()
        {
            ["applications"] = new JsonObject
            {
                [AppKey] = new JsonObject { ["threshold"] = threshold },
            },
        };
    }

    [Fact]
    public async Task TheConnectionFlagsComeFromTheAgentClient()
    {
        await using var harness = await StartAsync();

        // Setup already made requests, so the flags are meaningful.
        Assert.True(harness.Context.IsDdaAvailable);
        Assert.True(harness.Context.IsDdaOnline);
        Assert.True(harness.Context.HasDdaBeenOnline);
    }

    [Fact]
    public async Task SubscribingRoutesChannelEventsToTheApp()
    {
        var agent = await FakeDeviceAgent.StartAsync();
        await using var ownedAgent = agent;
        agent.State.SeedAggregate("my_channel", new JsonObject { ["seeded"] = true });
        using var client = DeviceAgentClient.Connect(agent.Uri);

        var hub = new SubscriptionHub(client);
        var tags = new TagsRuntime(client, AppKey);
        var events = new List<ChannelEvent>();
        var gate = new object();
        var context = new DooverContext(
            client,
            hub,
            AppKey,
            tags,
            new RpcManager(client, AppKey),
            new UiRuntime(client, AppKey),
            channelEvent =>
            {
                lock (gate)
                {
                    events.Add(channelEvent);
                }
            },
            DooverLog.For<DooverContextTests>());

        context.Subscribe("my_channel");

        // The channel's boot state arrives first, through the same path as live
        // events, so the app never has to fetch it separately.
        var sync = await WaitForEventAsync(events, gate, e => e.IsChannelSync);
        Assert.True(JsonUtil.AsBool(JsonUtil.GetPath(sync.AggregateData, "seeded")));

        agent.State.PublishEvent(
            "my_channel",
            EventNames.MessageCreate,
            new JsonObject { ["id"] = 5, ["data"] = new JsonObject { ["hello"] = true } });

        var created = await WaitForEventAsync(events, gate, e => e.IsMessageCreate);
        Assert.Equal("my_channel", created.Channel);
        Assert.Equal(5UL, created.MessageId);
        Assert.True(JsonUtil.AsBool(JsonUtil.Get(created.MessageData, "hello")));
    }

    private static async Task<ChannelEvent> WaitForEventAsync(
        List<ChannelEvent> events,
        object gate,
        Func<ChannelEvent, bool> match)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            lock (gate)
            {
                if (events.FirstOrDefault(match) is { } found)
                {
                    return found;
                }
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("the expected channel event never arrived");
    }

    private static async Task<RecordedAgentMessage> WaitForMessageAsync(FakeDeviceAgent agent)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (agent.State.Messages.Count > 0)
            {
                return agent.State.Messages[0];
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("no message was written");
    }
}
