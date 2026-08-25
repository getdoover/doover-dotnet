using System.Text.Json.Nodes;
using Doover.Docker;
using Doover.Tags;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The docker tags runtime against a real agent: buffered writes flushed once per
/// loop, the max-age rule driven by whether anyone has the app open, the
/// immediate-versus-periodic log buckets, and <c>log_on</c> triggers promoting a
/// write to an immediate log point.
/// </summary>
public class TagsRuntimeTests
{
    private const string AppKey = "my_app";

    private sealed class LevelTags : TagsCollection
    {
        [Tag(Live = true, DefaultNull = true)]
        public Tag<double> Level { get; private set; } = null!;

        [Tag(DefaultNull = true)]
        public Tag<string> State { get; private set; } = null!;

        [Tag(DefaultNull = true)]
        [LogOnCross(100.0)]
        public Tag<double> Pressure { get; private set; } = null!;
    }

    [Fact]
    public async Task WritesAreBufferedUntilTheEndOfLoopCommit()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);
        var runtime = new TagsRuntime(client, AppKey);

        var tags = new LevelTags();
        tags.Attach(runtime);

        await tags.Level.SetAsync(42.5);
        await tags.State.SetAsync("running");

        // Nothing on the wire yet — this is the whole point of the buffer.
        Assert.Empty(agent.State.AggregateWrites);

        // ...but a read already sees it, overlaid on the cached channel state.
        Assert.Equal(42.5, tags.Level.GetOr(0));

        await runtime.CommitTagsAsync();

        var write = Assert.Single(agent.State.AggregateWrites);
        Assert.Equal(TagsRuntime.TagChannelName, write.Channel);
        Assert.Equal("""{"my_app":{"level":42.5,"state":"running"}}""", PythonJson.Dump(write.Data));

        // Nobody has the app open, so the write coalesces at the 15-minute
        // max-age rather than being pushed to the cloud immediately.
        Assert.Equal(TagsRuntime.TagCloudMaxAge, write.MaxAgeSecs);
    }

    [Fact]
    public async Task AnUnchangedValueWritesNothing()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);
        var runtime = new TagsRuntime(client, AppKey);

        var tags = new LevelTags();
        tags.Attach(runtime);

        await tags.Level.SetAsync(1.0);
        await runtime.CommitTagsAsync();
        Assert.Single(agent.State.AggregateWrites);

        // Re-setting the same value is not a change, so the buffer stays empty
        // and the commit is a no-op.
        await tags.Level.SetAsync(1.0);
        await runtime.CommitTagsAsync();
        Assert.Single(agent.State.AggregateWrites);
    }

    [Fact]
    public async Task AnExplicitLogRequestBecomesAMessageAtCommit()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);
        var runtime = new TagsRuntime(client, AppKey);

        var tags = new LevelTags();
        tags.Attach(runtime);

        await tags.Level.SetLoggedAsync(7.5);
        await runtime.CommitTagsAsync();

        // The live aggregate updates, and the logged point is its own message.
        Assert.Single(agent.State.AggregateWrites);
        var message = Assert.Single(agent.State.Messages);
        Assert.Equal(TagsRuntime.TagChannelName, message.Channel);
        Assert.Equal("""{"my_app":{"level":7.5}}""", PythonJson.Dump(message.Data));
    }

    [Fact]
    public async Task APlainWriteIsHeldForThePeriodicLogFlush()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);
        var runtime = new TagsRuntime(client, AppKey);

        var tags = new LevelTags();
        tags.Attach(runtime);

        await tags.Level.SetAsync(1.0);
        await runtime.CommitTagsAsync();

        // The first commit flushes the periodic bucket too — there is no previous
        // flush to be within the interval of.
        var logged = Assert.Single(agent.State.Messages);
        Assert.Equal("""{"my_app":{"level":1.0}}""", PythonJson.Dump(logged.Data));

        // The next change is buffered for the *next* interval, not logged now.
        await tags.Level.SetAsync(2.0);
        await runtime.CommitTagsAsync();
        Assert.Single(agent.State.Messages);
    }

    [Fact]
    public async Task AFiredLogTriggerPromotesTheWriteToAnImmediateLogPoint()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);
        var runtime = new TagsRuntime(client, AppKey);

        var tags = new LevelTags();
        tags.Attach(runtime);

        // Below the threshold: no crossing, so nothing is promoted.
        await tags.Pressure.SetAsync(80.0);
        await runtime.FlushImmediateLogsAsync();
        Assert.Empty(agent.State.Messages);

        // Crossing 100 upwards fires the trigger, which promotes this write to
        // the immediate-log bucket.
        await tags.Pressure.SetAsync(120.0);
        await runtime.FlushImmediateLogsAsync();

        var message = Assert.Single(agent.State.Messages);
        Assert.Equal("""{"my_app":{"pressure":120.0}}""", PythonJson.Dump(message.Data));
    }

    [Fact]
    public async Task AnImmediateLogIsDedupedFromThePeriodicBucket()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);
        var runtime = new TagsRuntime(client, AppKey);

        var tags = new LevelTags();
        tags.Attach(runtime);

        await tags.Level.SetAsync(1.0);
        // Promoting `state` must strip it from the periodic bucket, or the same
        // change would be logged twice.
        await tags.State.SetLoggedAsync("running");

        await runtime.FlushImmediateLogsAsync();
        await runtime.FlushLogsAsync();

        Assert.Equal(2, agent.State.Messages.Count);
        Assert.Equal("""{"my_app":{"state":"running"}}""", PythonJson.Dump(agent.State.Messages[0].Data));
        Assert.Equal("""{"my_app":{"level":1.0}}""", PythonJson.Dump(agent.State.Messages[1].Data));
    }

    [Fact]
    public async Task AnOpenAppTightensTheAggregateMaxAge()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);
        await using var hub = new SubscriptionHub(client);
        var runtime = new TagsRuntime(client, AppKey);

        // A fresh claim on this app, as the customer site re-stamps while a tab
        // is visible.
        agent.State.SeedAggregate(TagsRuntime.UiSubChannelName, new JsonObject
        {
            ["app_open"] = new JsonObject
            {
                ["session-1"] = new JsonObject
                {
                    ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ["apps"] = new JsonArray(AppKey),
                },
            },
        });
        agent.State.SeedAggregate(TagsRuntime.TagChannelName, new JsonObject());

        await runtime.SetupAsync(hub);
        Assert.True(runtime.IsAppOpen);
        Assert.True(runtime.IsBeingObserved);

        var tags = new LevelTags();
        tags.Attach(runtime);
        await tags.Level.SetAsync(1.0);
        await runtime.FlushTagsAsync();

        var write = agent.State.AggregateWrites.Last(w => w.Channel == TagsRuntime.TagChannelName);
        Assert.Equal(TagsRuntime.TagObservedMaxAge, write.MaxAgeSecs);
    }

    [Fact]
    public async Task LiveTagsAreStreamedOnlyWhileSomeoneIsWatchingThem()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);
        await using var hub = new SubscriptionHub(client);
        var runtime = new TagsRuntime(client, AppKey);

        agent.State.SeedAggregate(TagsRuntime.TagChannelName, new JsonObject());
        agent.State.SeedAggregate(TagsRuntime.UiSubChannelName, new JsonObject
        {
            ["live_tag_open"] = new JsonObject
            {
                ["session-1"] = new JsonObject
                {
                    ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ["tags"] = new JsonArray($"{AppKey}.level"),
                },
            },
        });

        await runtime.SetupAsync(hub);

        var tags = new LevelTags();
        tags.Attach(runtime);
        runtime.SetLiveTags(tags.LiveTagNames.Select(name => KeyPath.Scoped(AppKey, name)));

        Assert.True(runtime.IsLiveTagOpen("level"));
        Assert.False(runtime.IsLiveTagOpen("state"));

        await tags.Level.SetAsync(3.5);
        await runtime.FlushLiveTagsAsync();

        // One-shots are recorded as messages by the fake; only the watched tag is
        // in the payload.
        var oneShot = Assert.Single(agent.State.Messages);
        Assert.Equal("""{"my_app":{"level":3.5}}""", PythonJson.Dump(oneShot.Data));
    }

    [Fact]
    public async Task ARemoteTagReadsAnotherAppsNamespaceAndRefusesWrites()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);
        await using var hub = new SubscriptionHub(client);
        var runtime = new TagsRuntime(client, AppKey);

        agent.State.SeedAggregate(TagsRuntime.TagChannelName, new JsonObject
        {
            ["upstream_app"] = new JsonObject { ["ai_reading"] = 12.5 },
        });
        agent.State.SeedAggregate(TagsRuntime.UiSubChannelName, new JsonObject());
        await runtime.SetupAsync(hub);

        var remote = new RemoteTag<double>(runtime, "upstream_app", "ai_reading");
        Assert.Equal(12.5, remote.GetOr(0));

        // A whole declared schema can be bound to another app's key, read-only.
        var mirrored = new LevelTags();
        mirrored.AttachRemote(runtime, "upstream_app");
        await Assert.ThrowsAsync<InvalidOperationException>(() => mirrored.Level.SetAsync(1.0));
    }

    [Fact]
    public async Task LogHistoryBackfillsOneMessagePerPoint()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);
        var runtime = new TagsRuntime(client, AppKey);

        var written = await runtime.LogHistoryAsync(AppKey,
        [
            (1_700_000_000_000, new JsonObject { ["level"] = 1 }),
            (1_700_000_060_000, new JsonObject { ["level"] = 2 }),
            // An empty payload is skipped rather than posted.
            (1_700_000_120_000, new JsonObject()),
        ]);

        Assert.Equal(2, written);
        Assert.Equal(2, agent.State.Messages.Count);
        Assert.Equal(1_700_000_000_000ul, agent.State.Messages[0].Timestamp);
        Assert.Equal("""{"my_app":{"level":1}}""", PythonJson.Dump(agent.State.Messages[0].Data));
    }

    [Fact]
    public void DeclarationsCarryPydooversTagTypesAndUiReferences()
    {
        var tags = new LevelTags();

        Assert.Equal(["level", "state", "pressure"], tags.TagNames);
        Assert.Equal(["level"], tags.LiveTagNames);

        Assert.Equal("number", tags.Level.TagType);
        Assert.Equal("string", tags.State.TagType);

        // A declared `default=None` serializes as `:null` in the UI reference; no
        // declared default at all would omit the suffix entirely.
        Assert.Equal("$tag.app().level:number:null", tags.Level.UiReference);
        Assert.Equal("$tag.app().state:string:null", tags.State.UiReference);
    }

    [Fact]
    public void ATriggerThatDoesNotApplyToTheTagTypeIsADeclarationError()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new MismatchedTriggerTags());
        Assert.Contains("log_on accepts", error.Message, StringComparison.Ordinal);
    }

    private sealed class MismatchedTriggerTags : TagsCollection
    {
        // Cross applies to numeric tags; this one is a string.
        [Tag(DefaultNull = true)]
        [LogOnCross(1.0)]
        public Tag<string> State { get; private set; } = null!;
    }
}
