using System.Text.Json.Nodes;
using Doover.Docker;
using Doover.Tags;
using Doover.Ui;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The small value types the rest of the library is built on. Each has one rule
/// that would be easy to get subtly wrong and hard to notice.
/// </summary>
public class PrimitiveTests
{
    [Fact]
    public void AnOwnChannelKeepsItsBareNameAndAnotherAgentsIsPrefixed()
    {
        // The cache key scheme has to match the agent's, or two agents with a
        // same-named channel collide in every cache the client keeps.
        Assert.Equal("state", ChannelRef.Own("state").CacheKey);
        Assert.Equal("77:state", ChannelRef.OnAgent("state", 77).CacheKey);

        // A bare string is this device's own channel — the pre-cross-agent
        // meaning, unchanged.
        ChannelRef implicitly = "state";
        Assert.Null(implicitly.AgentId);
        Assert.Equal("state", implicitly.CacheKey);
    }

    [Fact]
    public void TheDefaultQosIsOmittedFromTheWire()
    {
        // Absent must mean 1. A proto3 enum's zero value would reclassify every
        // existing client's writes as fire-and-forget, which is why the field has
        // explicit presence and the default omits it.
        Assert.Null(Qos.Standard.Wire());
        Assert.Equal(0u, Qos.AtMostOnce.Wire());

        Assert.Equal(1u, Qos.Standard.Value());
        Assert.Equal(0u, Qos.AtMostOnce.Value());

        Assert.Equal(Qos.Standard, QosExtensions.FromValue(1));
        Assert.Equal(Qos.AtMostOnce, QosExtensions.FromValue(0));

        // An unknown level is rejected rather than guessed at.
        Assert.Throws<InvalidPayloadException>(() => QosExtensions.FromValue(7));
    }

    [Fact]
    public void AKeyPathNestsAndResolves()
    {
        var path = KeyPath.Scoped("my_app", "level");

        Assert.Equal("my_app.level", path.QualifiedName);
        Assert.Equal("""{"my_app":{"level":5}}""", PythonJson.Dump(path.Construct(JsonUtil.Number(5))));

        var root = new JsonObject
        {
            ["my_app"] = new JsonObject { ["level"] = 7, ["other"] = null },
        };
        Assert.Equal(7, JsonUtil.AsLong(path.Lookup(root)));
        Assert.True(path.ExistsIn(root));
    }

    [Fact]
    public void APresentButNullLeafIsDistinguishableFromAMissingOne()
    {
        // The tags runtime relies on this: clearing a tag is a null leaf, not an
        // absent key, and the two mean different things on the wire.
        var root = new JsonObject
        {
            ["my_app"] = new JsonObject { ["other"] = null },
        };

        var present = KeyPath.Scoped("my_app", "other");
        Assert.True(present.TryLookup(root, out var value));
        Assert.Null(value);
        Assert.True(present.ExistsIn(root));

        var missing = KeyPath.Scoped("my_app", "nope");
        Assert.False(missing.TryLookup(root, out _));
        Assert.False(missing.ExistsIn(root));
    }

    [Fact]
    public void AnEmptyAppKeyGivesAGlobalPath()
    {
        var path = KeyPath.Scoped(string.Empty, "shutdown_at");
        Assert.Equal("shutdown_at", path.QualifiedName);
        Assert.Equal("""{"shutdown_at":1}""", PythonJson.Dump(path.Construct(JsonUtil.Number(1))));
    }

    [Fact]
    public void KeyPathsCompareByValueSoSubscriptionsDeduplicate()
    {
        Assert.Equal(KeyPath.Scoped("app", "level"), KeyPath.Scoped("app", "level"));
        Assert.Equal(
            KeyPath.Scoped("app", "level").GetHashCode(),
            KeyPath.Scoped("app", "level").GetHashCode());
        Assert.NotEqual(KeyPath.Scoped("app", "level"), KeyPath.Scoped("other", "level"));
    }

    [Theory]
    // pydoover's _TAG_TYPE_MAP: an integer tag references as a number, because
    // the site has no separate integer variable type.
    [InlineData("integer", "number")]
    [InlineData("float", "number")]
    [InlineData("number", "number")]
    [InlineData("bool", "boolean")]
    [InlineData("boolean", "boolean")]
    [InlineData("string", "string")]
    [InlineData("list", "array")]
    [InlineData("dict", "object")]
    public void UiTagTypesFollowPydooversMap(string tagType, string expected) =>
        Assert.Equal(expected, TagTypes.ToUiTagType(tagType));

    [Fact]
    public void ATagReferenceSerializesLikePydooversLookup()
    {
        // A declared default=None becomes `:null`...
        Assert.Equal(
            "$tag.app().x:number:null",
            TagTypes.TagReference("x", "number", null, hasDefault: true));

        // ...whereas no declared default at all omits the suffix entirely.
        Assert.Equal(
            "$tag.app().x:number",
            TagTypes.TagReference("x", "number", null, hasDefault: false));

        // A type-less reference with a default gets `:string` injected first.
        Assert.Equal(
            "$tag.app().x:string:5",
            TagTypes.TagReference("x", null, JsonUtil.Number(5), hasDefault: true));

        // And an object default is compact JSON, as Python's separators produce.
        Assert.Equal(
            """$tag.app().x:object:{"a":1,"b":[1,2]}""",
            TagTypes.TagReference(
                "x",
                "object",
                JsonUtil.Parse("""{"a": 1, "b": [1, 2]}"""),
                hasDefault: true));
    }

    [Fact]
    public void ADetachedTagReadsOnlyItsDeclaredDefault()
    {
        var declared = new Tag<double>("speed", live: false, JsonUtil.Number(2.5), hasDefault: true);
        Assert.True(declared.TryGet(out var value));
        Assert.Equal(2.5, value);
        Assert.Equal("$tag.app().speed:number:2.5", declared.UiReference);

        // A declared default of null reads as unset, not as zero.
        var nullDefault = new Tag<double>("level", live: true, null, hasDefault: true);
        Assert.False(nullDefault.TryGet(out _));
        Assert.Equal(0.0, nullDefault.GetOr(0.0));
        Assert.True(nullDefault.IsLive);
    }

    [Fact]
    public async Task ADetachedTagRefusesWrites()
    {
        var tag = new Tag<double>("level", live: false, null, hasDefault: false);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => tag.SetAsync(1.0));
        Assert.Contains("not attached", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnsupportedTagTypeIsRejectedAtDeclaration()
    {
        // Tag<T> is only meaningful for the types a tag slot can hold; anything
        // else should fail loudly rather than silently serialize as null.
        var error = Assert.Throws<TypeInitializationException>(() => TagValue<DateTime>.TagType);
        Assert.IsType<NotSupportedException>(error.InnerException);
    }

    [Fact]
    public void AUiTreeFindsElementsThroughContainers()
    {
        var tree = new NestedUi();
        tree.AssignPositions();

        Assert.NotNull(tree.Find("deep_button"));
        Assert.NotNull(tree.Find("outer"));
        Assert.Null(tree.Find("nonexistent"));

        // Interactions are collected recursively, which is what gates command
        // dispatch — an interaction the runtime can't see is a dead button.
        Assert.Equal(["deep_button", "top_switch"], tree.InteractionNames());
    }

    [Fact]
    public void RemovingAChildRecursesIntoNestedContainers()
    {
        var tree = new NestedUi();
        tree.Container.RemoveNestedChild("deep_button");

        Assert.Null(tree.Find("deep_button"));
        Assert.Equal(["top_switch"], tree.InteractionNames());
    }

    private sealed class NestedUi : UiTree
    {
        public NestedUi()
        {
            Container = new Container("Outer")
                .WithChild(new Container("Inner").WithChild(new Button("Deep Button")));
            Toggle = new Switch("Top Switch");
        }

        public Container Container { get; }

        public Switch Toggle { get; }
    }
}
