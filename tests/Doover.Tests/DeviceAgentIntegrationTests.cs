using System.Text.Json.Nodes;
using Doover.Docker;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The device-agent client over real gRPC against an in-process agent.
/// <para>
/// These are the tests that cover the layer no fixture can: the
/// <c>data_json</c> codec, the response-header to exception mapping, proto field
/// presence (a default write must omit <c>qos</c> and <c>agent_id</c>, not send
/// their defaults), and the subscription stream.
/// </para>
/// </summary>
public class DeviceAgentIntegrationTests
{
    [Fact]
    public async Task TestCommsEchoesAndUpdatesTheConnectionFlags()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);

        Assert.False(client.Status.IsAvailable);

        Assert.Equal("hello", await client.TestCommsAsync("hello"));

        Assert.True(client.Status.IsAvailable);
        Assert.True(client.Status.IsOnline);
        Assert.True(client.Status.HasBeenOnline);
    }

    [Fact]
    public async Task AMissingChannelReadsAsNullRatherThanThrowing()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);

        // A 404 response header is "no such channel", not an error the caller
        // has to catch.
        Assert.Null(await client.FetchChannelAggregateAsync("nope"));
        Assert.Null(await client.FetchChannelDataAsync("nope"));
    }

    [Fact]
    public async Task PayloadsSurviveTheDataJsonCodecLosslessly()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);

        // An integer above 2^53 is exactly what the protobuf Struct encoding
        // corrupts, which is why the client requests JSON_ONLY and speaks
        // data_json instead.
        var payload = new JsonObject
        {
            ["big_id"] = 9_007_199_254_740_993L,
            ["nested"] = new JsonObject { ["float"] = 4.0, ["int"] = 4 },
            ["list"] = new JsonArray(1, "two", true, null),
        };

        await client.UpdateChannelAggregateAsync("state", payload);
        var read = await client.FetchChannelDataAsync("state");

        Assert.Equal(PythonJson.Dump(payload), PythonJson.Dump(read));
    }

    [Fact]
    public async Task ADefaultWriteOmitsQosAndAgentIdOnTheWire()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);

        await client.UpdateChannelAggregateAsync("state", new JsonObject { ["a"] = 1 });
        await client.CreateMessageAsync("log", new JsonObject { ["a"] = 1 });

        // Absent must mean "the agent's normal routing": a proto3 enum's zero
        // value would silently reclassify every existing client's writes as
        // fire-and-forget, which is why the field has explicit presence.
        var write = Assert.Single(agent.State.AggregateWrites);
        Assert.Null(write.Qos);
        Assert.Null(write.AgentId);

        var message = Assert.Single(agent.State.Messages);
        Assert.Null(message.Qos);
        Assert.Null(message.AgentId);

        // And the client stamps a timestamp itself, as pydoover does.
        Assert.True(message.Timestamp > 0);
    }

    [Fact]
    public async Task AtMostOnceQosReachesTheWireAsZero()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);

        await client.UpdateChannelAggregateAsync(
            "state",
            new JsonObject { ["a"] = 1 },
            new AggregateOptions { Qos = Qos.AtMostOnce });

        Assert.Equal(0u, Assert.Single(agent.State.AggregateWrites).Qos);
    }

    [Fact]
    public async Task ACrossAgentChannelIsAddressedAndCachedSeparately()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);

        agent.State.SeedAggregate("state", new JsonObject { ["owner"] = "mine" });
        agent.State.SeedAggregate("77:state", new JsonObject { ["owner"] = "theirs" });

        Assert.Equal(
            "mine",
            JsonUtil.GetString(await client.FetchChannelDataAsync("state"), "owner"));
        Assert.Equal(
            "theirs",
            JsonUtil.GetString(
                await client.FetchChannelDataAsync(ChannelRef.OnAgent("state", 77)),
                "owner"));

        // A write names the owning agent on the wire.
        await client.UpdateChannelAggregateAsync(
            ChannelRef.OnAgent("state", 77), new JsonObject { ["x"] = 1 });
        Assert.Equal(77ul, Assert.Single(agent.State.AggregateWrites).AgentId);
    }

    [Fact]
    public async Task AnInvalidPayloadIsRejectedBeforeItReachesTheWire()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);

        await Assert.ThrowsAsync<InvalidPayloadException>(
            () => client.UpdateChannelAggregateAsync("state", new JsonObject { ["bad key"] = 1 }));

        Assert.Empty(agent.State.AggregateWrites);
    }

    [Fact]
    public async Task ASubscriptionDeliversTypedEvents()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var received = new List<ChannelEvent>();
        var reader = Task.Run(async () =>
        {
            await foreach (var channelEvent in client.SubscribeEventsAsync("state", null, timeout.Token))
            {
                received.Add(channelEvent);
                if (received.Count == 2)
                {
                    return;
                }
            }
        }, timeout.Token);

        await WaitForAsync(() => agent.State.SubscriberCount("state") == 1, timeout.Token);

        agent.State.PublishEvent(
            "state",
            EventNames.AggregateUpdate,
            new JsonObject
            {
                ["aggregate"] = new JsonObject { ["data"] = new JsonObject { ["level"] = 42 } },
                ["request_data"] = new JsonObject { ["data"] = new JsonObject { ["level"] = 42 } },
            });
        agent.State.PublishEvent(
            "state",
            EventNames.MessageCreate,
            new JsonObject { ["id"] = 7, ["author_id"] = 3, ["data"] = new JsonObject { ["x"] = 1 } });

        await reader;

        Assert.Equal(2, received.Count);

        Assert.True(received[0].IsAggregateUpdate);
        Assert.Equal(42, JsonUtil.AsLong(JsonUtil.Get(received[0].AggregateData, "level")));
        Assert.Equal(42, JsonUtil.AsLong(JsonUtil.Get(received[0].AggregateDiff, "level")));

        Assert.True(received[1].IsMessageCreate);
        Assert.Equal(7ul, received[1].MessageId);
        Assert.Equal(3ul, received[1].AuthorId);

        // The client always asks for the lossless encoding and, by default, for
        // the agent's replay of messages missed while offline.
        var subscribe = Assert.Single(agent.State.Subscribes);
        Assert.Equal("state", subscribe.Channel);
        Assert.True(subscribe.ReplayMissedMessages);
    }

    [Fact]
    public async Task LiveOnlySubscriptionsAskTheAgentNotToReplay()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var reader = Task.Run(async () =>
        {
            await foreach (var _ in client.SubscribeEventsAsync(
                               "state",
                               new SubscribeOptions { ReplayMissedMessages = false },
                               timeout.Token))
            {
                return;
            }
        }, timeout.Token);

        await WaitForAsync(() => agent.State.Subscribes.Count == 1, timeout.Token);
        Assert.False(Assert.Single(agent.State.Subscribes).ReplayMissedMessages);

        await timeout.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader);
    }

    [Fact]
    public async Task TheSubscriptionHubSeedsItsCacheAndSynthesizesAChannelSync()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);
        await using var hub = new SubscriptionHub(client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        agent.State.SeedAggregate("state", new JsonObject { ["level"] = 5 });

        var events = new List<ChannelEvent>();
        hub.Subscribe("state", EventSubscriptions.All, channelEvent =>
        {
            lock (events)
            {
                events.Add(channelEvent);
            }
        });

        // The synthetic ChannelSync hands subscribers the boot state through the
        // same path as live events.
        await WaitForAsync(
            () =>
            {
                lock (events)
                {
                    return events.Count >= 1;
                }
            },
            timeout.Token);

        Assert.True(events[0].IsChannelSync);
        Assert.Equal(5, JsonUtil.AsLong(JsonUtil.Get(events[0].AggregateData, "level")));

        await WaitForAsync(() => hub.IsChannelSynced("state"), timeout.Token);
        Assert.Equal(5, JsonUtil.AsLong(JsonUtil.Get(hub.CachedAggregate("state"), "level")));

        // A live aggregate update refreshes the cache before dispatch.
        await WaitForAsync(() => agent.State.SubscriberCount("state") == 1, timeout.Token);
        agent.State.PublishEvent(
            "state",
            EventNames.AggregateUpdate,
            new JsonObject
            {
                ["aggregate"] = new JsonObject { ["data"] = new JsonObject { ["level"] = 9 } },
            });

        await WaitForAsync(
            () => JsonUtil.AsLong(JsonUtil.Get(hub.CachedAggregate("state"), "level")) == 9,
            timeout.Token);
    }

    [Fact]
    public async Task TheHubCreatesAMissingOwnChannelButNotOneOnAnotherAgent()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);
        await using var hub = new SubscriptionHub(client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        hub.Subscribe("mine", EventSubscriptions.All, _ => { });
        hub.Subscribe(ChannelRef.OnAgent("theirs", 77), EventSubscriptions.All, _ => { });

        // Our own missing channel is created with an empty aggregate...
        await WaitForAsync(
            () => agent.State.AggregateWrites.Any(w => w.Channel == "mine"), timeout.Token);

        // ...but a channel absent on another agent stays absent: creating it
        // there would invent a channel on a device we don't own.
        await WaitForAsync(() => agent.State.Subscribes.Count == 2, timeout.Token);
        Assert.DoesNotContain(agent.State.AggregateWrites, w => w.AgentId == 77);
    }

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(20, cancellationToken);
        }
    }
}
