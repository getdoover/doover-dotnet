using System.Net;
using System.Text.Json.Nodes;
using Doover.Config;
using Doover.Docker;
using Doover.Tags;
using Doover.Ui;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The whole application lifecycle against a real agent: config bootstrap from
/// the <c>deployment_config</c> channel, tag attachment, the <c>ui_state</c>
/// publish with config references resolved, the per-loop tag commit, and
/// <c>ui_cmds</c> command dispatch with pydoover's write-back and response.
/// </summary>
public class ApplicationRuntimeTests
{
    private const string AppKey = "level_app";

    private sealed class TestConfig
    {
        [Config(Default = 1.0)]
        public double Gain { get; set; }

        [Config(Description = "Whether the interpreter may hide this app")]
        public ApplicationInterpreterHidden InterpreterHidden { get; set; }
    }

    private sealed class TestTags : TagsCollection
    {
        [Tag(Live = true, DefaultNull = true)]
        public Tag<double> Level { get; private set; } = null!;
    }

    private sealed class TestUi : UiTree
    {
        public TestUi(TestTags tags)
        {
            Level = new NumericVariable("Level").WithUnits("%").WithValue(tags.Level);
            Pump = new Switch("Pump");
        }

        public NumericVariable Level { get; }

        public Switch Pump { get; }
    }

    private sealed class TestApp : DooverApplication<TestConfig, TestTags, TestUi>
    {
        internal static readonly List<string> Lifecycle = [];
        internal static readonly List<UiCommand> Commands = [];
        internal static double Reading;

        protected override TestUi BuildUi(TestTags tags) => new(tags);

        public override TimeSpan LoopTargetPeriod => TimeSpan.FromMilliseconds(50);

        protected override Task SetupAsync(DooverContext context, CancellationToken cancellationToken)
        {
            lock (Lifecycle)
            {
                Lifecycle.Add($"setup:gain={Config.Gain}");
            }

            return Task.CompletedTask;
        }

        protected override async Task MainLoopAsync(
            DooverContext context,
            CancellationToken cancellationToken)
        {
            Reading += Config.Gain;
            await Tags.Level.SetAsync(Reading, cancellationToken);
        }

        protected override Task OnUiCommandAsync(
            DooverContext context,
            UiCommand command,
            CancellationToken cancellationToken)
        {
            lock (Commands)
            {
                Commands.Add(command);
            }

            return Task.CompletedTask;
        }

        protected override Task OnShutdownAsync(
            DooverContext context,
            CancellationToken cancellationToken)
        {
            lock (Lifecycle)
            {
                Lifecycle.Add("shutdown");
            }

            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task TheHostLoadsConfigPublishesTheUiAndCommitsTagsEachLoop()
    {
        TestApp.Lifecycle.Clear();
        TestApp.Commands.Clear();
        TestApp.Reading = 0;

        await using var agent = await FakeDeviceAgent.StartAsync();
        agent.State.SeedAggregate(DooverChannels.DeploymentConfig, new JsonObject
        {
            ["applications"] = new JsonObject
            {
                [AppKey] = new JsonObject
                {
                    ["AGENT_ID"] = 4242,
                    ["APP_DISPLAY_NAME"] = "Level App",
                    ["APP_KEY"] = AppKey,
                    ["gain"] = 2.0,
                },
            },
        });
        agent.State.SeedAggregate(TagsRuntime.TagChannelName, new JsonObject());
        agent.State.SeedAggregate(TagsRuntime.UiSubChannelName, new JsonObject());
        agent.State.SeedAggregate(UiRuntime.UiCmdsChannel, new JsonObject());
        agent.State.SeedAggregate(UiRuntime.UiStateChannel, new JsonObject());

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var options = new RunOptions
        {
            DdaUri = agent.Uri,
            AppKey = AppKey,
            // A port of its own: the default would collide with anything else
            // listening, including another test.
            HealthcheckPort = FreePort(),
            ErrorWait = TimeSpan.FromMilliseconds(10),
        };

        var host = Task.Run(() => DooverHost.RunAsync<TestApp>(options, stop.Token), stop.Token);

        // The typed config comes from the deployment_config channel, scoped to
        // this app's key.
        await WaitForAsync(
            () =>
            {
                lock (TestApp.Lifecycle)
                {
                    return TestApp.Lifecycle.Contains("setup:gain=2");
                }
            },
            stop.Token);

        // The UI schema is published to ui_state as pydoover's double write, with
        // $config.app() references resolved against the live config.
        await WaitForAsync(
            () => agent.State.AggregateWrites.Count(w => w.Channel == UiRuntime.UiStateChannel) >= 2,
            stop.Token);

        var published = agent.State.AggregateWrites
            .Last(w => w.Channel == UiRuntime.UiStateChannel);
        var schema = JsonUtil.GetPath(published.Data, "state", "children", AppKey);

        Assert.Equal("Level App", JsonUtil.GetString(schema, "displayString"));
        Assert.Equal(AppKey, JsonUtil.GetString(schema, "name"));
        // interpreter_hidden is declared in the config, so the reference resolves
        // to its default rather than staying a template string.
        Assert.Equal(false, JsonUtil.AsBool(JsonUtil.Get(schema, "hidden")));
        Assert.Equal(
            ["level", "pump"],
            ((JsonObject)JsonUtil.Get(schema, "children")!).Select(p => p.Key).ToArray());

        // Positions come from the global counter: 51, 52, …
        Assert.Equal(51, JsonUtil.AsLong(JsonUtil.GetPath(schema, "children", "level", "position")));
        Assert.Equal(52, JsonUtil.AsLong(JsonUtil.GetPath(schema, "children", "pump", "position")));

        // The loop's tag writes are committed to tag_values.
        await WaitForAsync(
            () => agent.State.AggregateWrites.Any(w =>
                w.Channel == TagsRuntime.TagChannelName
                && JsonUtil.GetPath(w.Data, AppKey, "level") is not null),
            stop.Token);

        // A user command on ui_cmds reaches the handler, and the runtime then
        // writes the value back and marks the request successful.
        await WaitForAsync(
            () => agent.State.SubscriberCount(UiRuntime.UiCmdsChannel) == 1, stop.Token);

        agent.State.PublishEvent(
            UiRuntime.UiCmdsChannel,
            EventNames.MessageCreate,
            new JsonObject
            {
                ["id"] = 9001,
                ["data"] = new JsonObject
                {
                    ["type"] = "rpc",
                    ["method"] = "pump",
                    ["request"] = true,
                },
            });

        await WaitForAsync(
            () =>
            {
                lock (TestApp.Commands)
                {
                    return TestApp.Commands.Count == 1;
                }
            },
            stop.Token);

        Assert.Equal("pump", TestApp.Commands[0].Name);
        Assert.Equal(true, TestApp.Commands[0].AsBool());

        await WaitForAsync(
            () => agent.State.MessageUpdates.Any(u => u.MessageId == 9001), stop.Token);

        var reply = agent.State.MessageUpdates.First(u => u.MessageId == 9001);
        Assert.Equal(
            """{"status":{"code":"success","message":null},"response":{}}""",
            PythonJson.Dump(reply.Data));

        // The write-back lands on ui_cmds, with pydoover's log message beside it.
        Assert.Contains(
            agent.State.AggregateWrites,
            w => w.Channel == UiRuntime.UiCmdsChannel
                 && JsonUtil.AsBool(JsonUtil.GetPath(w.Data, AppKey, "pump")) == true);
        Assert.Contains(
            agent.State.Messages,
            m => m.Channel == UiRuntime.UiCmdsChannel
                 && JsonUtil.GetString(m.Data, "type") == "log"
                 && JsonUtil.GetString(m.Data, "key") == "pump");

        // The healthcheck reports healthy once a loop has completed.
        Assert.True(await IsHealthyAsync(options.HealthcheckPort, stop.Token));

        await stop.CancelAsync();
        await host.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

        lock (TestApp.Lifecycle)
        {
            Assert.Contains("shutdown", TestApp.Lifecycle);
        }
    }

    private static async Task<bool> IsHealthyAsync(int port, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        for (var attempt = 0; attempt < 50; attempt++)
        {
            try
            {
                var response = await http.GetAsync($"http://127.0.0.1:{port}/", cancellationToken);
                if (response.StatusCode == HttpStatusCode.OK
                    && await response.Content.ReadAsStringAsync(cancellationToken) == "OK")
                {
                    return true;
                }
            }
            catch (HttpRequestException)
            {
                // The server may not be listening yet, or the app may not have
                // completed its first loop.
            }

            await Task.Delay(50, cancellationToken);
        }

        return false;
    }

    private static int FreePort()
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(25, cancellationToken);
        }
    }
}
