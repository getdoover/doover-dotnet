using System.Text.Json.Nodes;
using Doover.Processor;
using Doover.Tags;
using Doover.Testing;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The processor tag buffer: what one invocation's single commit writes to the
/// live aggregate versus to logged history, across the whole
/// <see cref="LogMode"/> matrix.
/// </summary>
public class ProcessorTagsTests
{
    private const string AppKey = "my_app";

    private static (ProcessorTags Tags, MockChannelBackend Backend) Build(
        JsonNode? seeded = null,
        bool recordTagUpdate = false)
    {
        var backend = new MockChannelBackend();
        var tags = new ProcessorTags(AppKey, backend, 42, seeded, recordTagUpdate);
        return (tags, backend);
    }

    [Fact]
    public async Task NothingIsWrittenWhenNoTagWasSet()
    {
        var (tags, backend) = Build();
        await tags.CommitTagsAsync();

        Assert.Empty(backend.AggregateWrites);
        Assert.Empty(backend.Messages);
    }

    [Fact]
    public async Task ASingleCommitPublishesTheFullCurrentStateUnderTheAppKey()
    {
        var (tags, backend) = Build(new JsonObject
        {
            [AppKey] = new JsonObject { ["existing"] = 1 },
        });

        tags.SetTag("level", JsonUtil.Number(42.5));
        tags.SetTag("state", "running");
        await tags.CommitTagsAsync();

        var write = Assert.Single(backend.AggregateWrites);
        Assert.Equal(TagsRuntime.TagChannelName, write.Channel);

        // Merge semantics: the aggregate carries the whole app subtree, seeded
        // values included, not just what moved.
        Assert.Equal(
            """{"my_app":{"existing":1,"level":42.5,"state":"running"}}""",
            PythonJson.Dump(write.Data));
    }

    [Fact]
    public async Task ReSettingTheSameValueWritesNothing()
    {
        var (tags, backend) = Build(new JsonObject
        {
            [AppKey] = new JsonObject { ["level"] = 1 },
        });

        // Python compares `current == value`, and 1 == 1.0, so this is unchanged.
        tags.SetTag("level", JsonUtil.Number(1.0));
        await tags.CommitTagsAsync();

        Assert.Empty(backend.AggregateWrites);
        Assert.Empty(backend.Messages);
    }

    [Fact]
    public async Task LogModeAlwaysLogsTheWholeAppSubtree()
    {
        var (tags, backend) = Build(recordTagUpdate: true);
        tags.LogMode = LogMode.Always;

        tags.SetTag("a", JsonUtil.Number(1));
        tags.SetTag("b", JsonUtil.Number(2));
        await tags.CommitTagsAsync();

        var message = Assert.Single(backend.Messages);
        Assert.Equal("""{"my_app":{"a":1,"b":2}}""", PythonJson.Dump(message.Data));
    }

    [Fact]
    public async Task LogModeNeverSuppressesEvenAnExplicitlyRequestedLog()
    {
        var (tags, backend) = Build();
        tags.LogMode = LogMode.Never;

        tags.SetTag("a", JsonUtil.Number(1), new SetProcessorTagOptions { Log = true });
        await tags.CommitTagsAsync(recordLog: true);

        // The live aggregate still updates; only history is suppressed.
        Assert.Single(backend.AggregateWrites);
        Assert.Empty(backend.Messages);
    }

    [Fact]
    public async Task LogModeOnlyChangedLogsJustTheMovedTags()
    {
        var (tags, backend) = Build(
            new JsonObject { [AppKey] = new JsonObject { ["a"] = 1 } },
            recordTagUpdate: true);
        tags.LogMode = LogMode.OnlyChanged;

        // `a` is re-set to its existing value; only `b` moved.
        tags.SetTag("a", JsonUtil.Number(1));
        tags.SetTag("b", JsonUtil.Number(2));
        await tags.CommitTagsAsync();

        var message = Assert.Single(backend.Messages);
        Assert.Equal("""{"my_app":{"b":2}}""", PythonJson.Dump(message.Data));
    }

    [Fact]
    public async Task LogModeOnlySetLogsEveryAssertedTag()
    {
        var (tags, backend) = Build(
            new JsonObject { [AppKey] = new JsonObject { ["a"] = 1 } },
            recordTagUpdate: true);
        tags.LogMode = LogMode.OnlySet;

        tags.SetTag("a", JsonUtil.Number(1));
        tags.SetTag("b", JsonUtil.Number(2));
        await tags.CommitTagsAsync();

        // `a` did not change, but the app asserted it, so it is logged.
        var message = Assert.Single(backend.Messages);
        Assert.Equal("""{"my_app":{"a":1,"b":2}}""", PythonJson.Dump(message.Data));
    }

    [Fact]
    public async Task WritingAnotherAppsTagWidensThePublishedScope()
    {
        var (tags, backend) = Build(recordTagUpdate: true);

        tags.SetTag("mine", JsonUtil.Number(1));
        tags.SetTag("theirs", JsonUtil.Number(2), new SetProcessorTagOptions { AppKey = "other_app" });
        await tags.CommitTagsAsync();

        var write = Assert.Single(backend.AggregateWrites);
        Assert.Equal(
            """{"my_app":{"mine":1},"other_app":{"theirs":2}}""",
            PythonJson.Dump(write.Data));
    }

    [Fact]
    public void ReadsSeeTheBufferedWritesImmediately()
    {
        var (tags, _) = Build(new JsonObject
        {
            [AppKey] = new JsonObject { ["level"] = 1 },
            ["other_app"] = new JsonObject { ["level"] = 9 },
        });

        Assert.Equal(1, JsonUtil.AsLong(tags.GetTag("level")));
        tags.SetTag("level", JsonUtil.Number(7));
        Assert.Equal(7, JsonUtil.AsLong(tags.GetTag("level")));

        // And another app's namespace is readable but separate.
        Assert.Equal(9, JsonUtil.AsLong(tags.GetTag("other_app", "level")));
    }

    [Fact]
    public async Task CommitIsIdempotentWithinOneInvocation()
    {
        var (tags, backend) = Build();

        tags.SetTag("a", JsonUtil.Number(1));
        await tags.CommitTagsAsync();
        await tags.CommitTagsAsync();

        Assert.Single(backend.AggregateWrites);
    }
}
