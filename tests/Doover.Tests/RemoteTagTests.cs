using System.Text.Json.Nodes;
using Doover.Config;
using Doover.Docker;
using Doover.Tags;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// Remote tags: reading another app's published tag out of the shared
/// <c>tag_values</c> channel, resolving one from an operator-filled
/// <see cref="TagRef"/>, and mirroring one into this app's own namespace.
/// </summary>
public class RemoteTagTests
{
    private const string AppKey = "my_app";
    private const string UpstreamKey = "sensor_app";

    private static async Task<(FakeDeviceAgent Agent, DeviceAgentClient Client, TagsRuntime Runtime)>
        StartAsync(JsonNode? seedTagValues = null)
    {
        var agent = await FakeDeviceAgent.StartAsync();
        if (seedTagValues is not null)
        {
            agent.State.SeedAggregate(TagsRuntime.TagChannelName, seedTagValues);
        }

        var client = DeviceAgentClient.Connect(agent.Uri);
        var runtime = new TagsRuntime(client, AppKey);
        await runtime.SetupAsync(new SubscriptionHub(client));
        return (agent, client, runtime);
    }

    /// <summary>An aggregate-update event carrying the whole new channel state.</summary>
    private static void PublishTagValues(FakeDeviceAgent agent, JsonNode? tagValues) =>
        agent.State.PublishEvent(
            TagsRuntime.TagChannelName,
            EventNames.AggregateUpdate,
            new JsonObject { ["aggregate"] = new JsonObject { ["data"] = tagValues } });

    /// <summary>The tag_values writes this app made, ignoring the runtime's setup traffic.</summary>
    private static IReadOnlyList<JsonNode?> TagWrites(FakeDeviceAgent agent) => agent.State
        .AggregateWrites
        .Where(write => write.Channel == TagsRuntime.TagChannelName
                        && write.Data is JsonObject { Count: > 0 })
        .Select(write => write.Data)
        .ToList();

    private static JsonObject Upstream(params (string Key, JsonNode? Value)[] tags)
    {
        var app = new JsonObject();
        foreach (var (key, value) in tags)
        {
            app[key] = value;
        }

        return new JsonObject { [UpstreamKey] = app };
    }

    [Fact]
    public async Task ARemoteTagReadsTheUpstreamAppsSlot()
    {
        var (agent, client, runtime) = await StartAsync(Upstream(("level", 42.5)));
        await using var ownedAgent = agent;
        using var ownedClient = client;

        var remote = new RemoteTag<double>(runtime, UpstreamKey, "level");

        Assert.Equal(42.5, remote.GetOr(0));
        Assert.True(remote.TryGet(out var value));
        Assert.Equal(42.5, value);
    }

    [Fact]
    public async Task AnUpstreamTagThatIsNotThereFallsBackToTheDeclaredDefault()
    {
        var (agent, client, runtime) = await StartAsync();
        await using var ownedAgent = agent;
        using var ownedClient = client;

        var withDefault = new RemoteTag<double>(runtime, UpstreamKey, "level", JsonValue.Create(7.5));
        var without = new RemoteTag<double>(runtime, UpstreamKey, "level");

        Assert.Equal(7.5, withDefault.GetOr(0));
        // No default and no value is "unset", not zero — the caller supplies the
        // fallback so it can tell the difference.
        Assert.False(without.TryGet(out _));
        Assert.Equal(-1, without.GetOr(-1));
    }

    [Fact]
    public async Task AnUpstreamChangeIsVisibleWithoutExtraWiring()
    {
        var (agent, client, runtime) = await StartAsync(Upstream(("level", 1.0)));
        await using var ownedAgent = agent;
        using var ownedClient = client;

        var remote = new RemoteTag<double>(runtime, UpstreamKey, "level");
        Assert.Equal(1.0, remote.GetOr(0));

        var seen = new TaskCompletionSource<double?>();
        remote.Subscribe(value => seen.TrySetResult(value));

        // The runtime already subscribes to the whole channel, so an upstream
        // write reaches a remote tag on any app key.
        PublishTagValues(agent, Upstream(("level", 2.0)));

        Assert.Equal(2.0, await seen.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2.0, remote.GetOr(0));
    }

    [Fact]
    public async Task ResolvingAConfiguredReferenceBindsToItsAppAndTag()
    {
        var (agent, client, runtime) = await StartAsync(Upstream(("level", 3.5)));
        await using var ownedAgent = agent;
        using var ownedClient = client;

        var reference = new TagRef
        {
            ReferenceName = "upstream",
            AppName = UpstreamKey,
            TagName = "level",
        };

        var remote = RemoteTag<double>.Resolve(runtime, reference);

        Assert.NotNull(remote);
        Assert.Equal(UpstreamKey, remote.AppKey);
        Assert.Equal("level", remote.TagName);
        Assert.Equal(3.5, remote.GetOr(0));
    }

    [Theory]
    // Neither filled, then each half on its own: a reference is only usable when
    // both are set, and a half-filled one is the operator mid-edit.
    [InlineData("", "")]
    [InlineData(UpstreamKey, "")]
    [InlineData("", "level")]
    public async Task AnUnconfiguredReferenceResolvesToNothing(string appName, string tagName)
    {
        var (agent, client, runtime) = await StartAsync();
        await using var ownedAgent = agent;
        using var ownedClient = client;

        var reference = new TagRef { AppName = appName, TagName = tagName };

        Assert.Null(RemoteTag<double>.Resolve(runtime, reference));
    }

    [Fact]
    public async Task ACrossAgentReferenceResolvesToNothingRatherThanReadingLocally()
    {
        var (agent, client, runtime) = await StartAsync(Upstream(("level", 9.0)));
        await using var ownedAgent = agent;
        using var ownedClient = client;

        var reference = new TagRef
        {
            ReferenceName = "upstream",
            AgentId = "12345",
            AppName = UpstreamKey,
            TagName = "level",
        };

        // Silently reading this agent's own tag of the same name would be worse
        // than reading nothing: the value would look right and be wrong.
        Assert.Null(RemoteTag<double>.Resolve(runtime, reference));
    }

    [Fact]
    public async Task RepublishingSeedsTheCurrentValueIntoThisAppsNamespace()
    {
        var (agent, client, runtime) = await StartAsync(Upstream(("level", 12.5)));
        await using var ownedAgent = agent;
        using var ownedClient = client;

        var remote = new RemoteTag<double>(runtime, UpstreamKey, "level");
        var seeded = await remote.RepublishLocallyAsync("upstream_level");

        Assert.Equal(12.5, JsonUtil.AsDouble(seeded));

        await runtime.CommitTagsAsync();

        // Written under this app's key, so this app's own UI and tags can read it
        // as a local tag.
        Assert.Equal(
            """{"my_app":{"upstream_level":12.5}}""",
            PythonJson.Dump(Assert.Single(TagWrites(agent))));
    }

    [Fact]
    public async Task RepublishingWithNothingUpstreamYetWritesNothing()
    {
        var (agent, client, runtime) = await StartAsync();
        await using var ownedAgent = agent;
        using var ownedClient = client;

        var remote = new RemoteTag<double>(runtime, UpstreamKey, "level");

        Assert.Null(await remote.RepublishLocallyAsync("upstream_level"));

        await runtime.CommitTagsAsync();
        // Nothing to mirror yet, so nothing is published — an app that isn't
        // running yet mustn't have a null written over its tag.
        Assert.Empty(TagWrites(agent));
    }

    [Fact]
    public async Task RepublishingKeepsMirroringLaterUpstreamChanges()
    {
        var (agent, client, runtime) = await StartAsync(Upstream(("level", 1.0)));
        await using var ownedAgent = agent;
        using var ownedClient = client;

        var remote = new RemoteTag<double>(runtime, UpstreamKey, "level");
        await remote.RepublishLocallyAsync("upstream_level");
        await runtime.CommitTagsAsync();

        PublishTagValues(agent, Upstream(("level", 2.0)));

        // The mirror write happens on a background task, so wait for it to land
        // rather than assuming a delivery order.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await runtime.CommitTagsAsync();
            if (JsonUtil.AsDouble(
                    JsonUtil.GetPath(agent.State.Aggregate(TagsRuntime.TagChannelName),
                        AppKey, "upstream_level")) == 2.0)
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("the upstream change was never mirrored locally");
    }

    [Fact]
    public async Task ToStringNamesTheUpstreamTargetForLogs()
    {
        var (agent, client, runtime) = await StartAsync();
        await using var ownedAgent = agent;
        using var ownedClient = client;

        Assert.Equal(
            "RemoteTag<Double>('sensor_app.level')",
            new RemoteTag<double>(runtime, UpstreamKey, "level").ToString());
    }
}
