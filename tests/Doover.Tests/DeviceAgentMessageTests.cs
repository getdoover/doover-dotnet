using System.Text.Json.Nodes;
using Doover.Docker;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The message-read half of the device agent client: <c>get_message</c>,
/// <c>get_messages</c> and <c>get_turn_credential</c> over real gRPC.
/// <para>
/// What these are really checking is field presence — an absent bound must be
/// omitted, not sent as zero, because <c>before = 0</c> on the real agent means
/// "nothing before the epoch" and returns an empty page.
/// </para>
/// </summary>
public class DeviceAgentMessageTests
{
    [Fact]
    public async Task AMessageCreatedThroughTheClientReadsBackById()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);

        var messageId = await client.CreateMessageAsync("log", new JsonObject { ["level"] = 42 });
        var message = await client.FetchMessageAsync("log", messageId);

        Assert.Equal(messageId, message.MessageId);
        Assert.Equal("log", message.ChannelName);
        Assert.Equal("""{"level":42}""", PythonJson.Dump(message.Data));
    }

    [Fact]
    public async Task AMissingMessageThrowsRatherThanReadingAsEmpty()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);

        // Unlike a missing channel (which reads as null), a missing message was
        // asked for by id, so it is an error.
        await Assert.ThrowsAsync<NotFoundException>(() => client.FetchMessageAsync("log", 12345));
    }

    [Fact]
    public async Task ListingWithNoBoundsOmitsThemOnTheWire()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);

        agent.State.SeedMessage("log", 10, new JsonObject { ["a"] = 1 });
        agent.State.SeedMessage("log", 20, new JsonObject { ["a"] = 2 });

        var messages = await client.ListMessagesAsync("log");

        Assert.Equal([10UL, 20UL], messages.Select(message => message.MessageId));

        var query = Assert.Single(agent.State.MessageQueries);
        Assert.Null(query.Before);
        Assert.Null(query.After);
        Assert.Null(query.Limit);
        Assert.Empty(query.FieldNames);
        Assert.Null(query.AgentId);
    }

    [Fact]
    public async Task BoundsAndFieldNamesReachTheAgentAndAreApplied()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);

        agent.State.SeedMessage("log", 10, new JsonObject { ["a"] = 1, ["b"] = 1 });
        agent.State.SeedMessage("log", 20, new JsonObject { ["a"] = 2, ["b"] = 2 });
        agent.State.SeedMessage("log", 30, new JsonObject { ["a"] = 3, ["b"] = 3 });

        var options = new ListMessagesOptions { After = 10, Before = 30, Limit = 5 };
        options.FieldNames.Add("a");

        var messages = await client.ListMessagesAsync("log", options);

        var message = Assert.Single(messages);
        Assert.Equal(20UL, message.MessageId);
        Assert.Equal("""{"a":2}""", PythonJson.Dump(message.Data));

        var query = Assert.Single(agent.State.MessageQueries);
        Assert.Equal(30UL, query.Before);
        Assert.Equal(10UL, query.After);
        Assert.Equal(5U, query.Limit);
        Assert.Equal(["a"], query.FieldNames);
    }

    [Fact]
    public async Task ListingAnotherAgentsChannelSendsTheAgentId()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);

        agent.State.SeedMessage("log", 7, new JsonObject { ["remote"] = true }, agentId: 999);

        var messages = await client.ListMessagesAsync(ChannelRef.OnAgent("log", 999));

        Assert.Equal(7UL, Assert.Single(messages).MessageId);
        Assert.Equal(999UL, Assert.Single(agent.State.MessageQueries).AgentId);
    }

    [Fact]
    public async Task AnEmptyPageIsAnEmptyListNotAnError()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);

        Assert.Empty(await client.ListMessagesAsync("never_written"));
    }

    [Fact]
    public async Task TurnCredentialsComeBackWithEveryUri()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);

        var credential = await client.FetchTurnTokenAsync("front_gate");

        Assert.Equal("turn-user", credential.Username);
        Assert.Equal("turn-secret", credential.Credential);
        Assert.Equal(3600UL, credential.Ttl);
        Assert.Equal(1700000000UL, credential.ExpiresAt);
        Assert.Equal(
            ["turn:turn.doover.com:3478", "turns:turn.doover.com:5349"],
            credential.Uris);
    }

    [Fact]
    public async Task AnUnknownCameraIsANotFound()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        using var client = DeviceAgentClient.Connect(agent.Uri);

        await Assert.ThrowsAsync<NotFoundException>(() => client.FetchTurnTokenAsync("nope"));
    }
}
