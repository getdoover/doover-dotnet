using System.Text.Json.Nodes;
using Doover.Cli;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The <c>doover</c> command line, run for real against an in-process device
/// agent: parse, dial, call, print. Only the Ctrl-C handler is left out.
/// <para>
/// These cover the seam the unit tests can't — that a flag a device script types
/// still reaches the wire as the field the agent expects, and that what comes
/// back prints as the JSON a caller pipes into <c>jq</c>.
/// </para>
/// </summary>
public class CliEndToEndTests
{
    private sealed record Run(int ExitCode, string Stdout, string Stderr)
    {
        /// <summary>Stdout parsed as the single JSON value the command printed.</summary>
        internal JsonNode? Json() => JsonUtil.Parse(Stdout.Trim());

        /// <summary>Stdout as one JSON value per line, for the streaming commands.</summary>
        internal List<JsonNode?> Lines() => Stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(JsonUtil.Parse)
            .ToList();
    }

    private static async Task<Run> RunCliAsync(
        string[] args,
        CancellationToken cancellationToken = default)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exitCode = await Program.RunAsync(args, stdout, stderr, cancellationToken);
        return new Run(exitCode, stdout.ToString(), stderr.ToString());
    }

    private static string[] Agent(FakeDeviceAgent agent, params string[] args) =>
        ["device_agent", .. args, "--dda-uri", agent.Uri];

    [Fact]
    public async Task TestCommsPrintsTheEchoAsJson()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        var run = await RunCliAsync(Agent(agent, "test_comms", "ping"));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("", run.Stderr);
        // A JSON string, quotes included — the output is meant to be piped.
        Assert.Equal("\"ping\"\n", run.Stdout.Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task FetchingAChannelPrintsItsAggregate()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        agent.State.SeedAggregate("ui_state", new JsonObject { ["level"] = 42 });

        var run = await RunCliAsync(Agent(agent, "fetch_channel_aggregate", "ui_state"));

        Assert.Equal(0, run.ExitCode);
        // The whole aggregate, not just its data — pydoover's CLI prints
        // `Aggregate.to_dict()`, which is this envelope.
        Assert.Equal(
            """{"data":{"level":42},"attachments":[],"last_updated":null}""",
            PythonJson.Dump(run.Json()));
    }

    [Fact]
    public async Task FetchingAMissingChannelPrintsNothingAndSucceeds()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        var run = await RunCliAsync(Agent(agent, "fetch_channel_aggregate", "nope"));

        // "no such channel" is an answer, not a failure — a script testing for
        // absence shouldn't have to catch a nonzero exit. Nothing is printed:
        // pydoover prints only `if result is not None`.
        Assert.Equal(0, run.ExitCode);
        Assert.Equal("", run.Stdout);
        Assert.Equal("", run.Stderr);
    }

    [Fact]
    public async Task UpdatingAnAggregateWritesAndPrintsTheMergedResult()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        agent.State.SeedAggregate("ui_state", new JsonObject { ["level"] = 1, ["keep"] = true });

        var run = await RunCliAsync(
            Agent(agent, "update_channel_aggregate", "ui_state", """{"level": 2}"""));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(
            """{"level":2,"keep":true}""",
            PythonJson.Dump(JsonUtil.Get(run.Json(), "data")));

        var write = Assert.Single(agent.State.AggregateWrites);
        Assert.Equal("ui_state", write.Channel);
        Assert.False(write.ReplaceData);
        // Printing the result is what asks the agent to send it back.
        Assert.True(write.ReturnAggregate);
    }

    [Fact]
    public async Task NoPrintWritesWithoutAskingForTheAggregateBack()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        var run = await RunCliAsync(
            Agent(agent, "update_channel_aggregate", "ui_state", """{"level": 2}""", "--no-print"));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("", run.Stdout);
        // The round trip is skipped, not just the printing.
        Assert.False(Assert.Single(agent.State.AggregateWrites).ReturnAggregate);
    }

    [Fact]
    public async Task KebabCaseFlagsReachTheWire()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        agent.State.SeedAggregate("ui_state", new JsonObject { ["gone"] = true });

        var run = await RunCliAsync(Agent(
            agent,
            "update_channel_aggregate",
            "ui_state",
            """{"level": 2}""",
            "--replace-data",
            "--save-log",
            "--max-age-secs",
            "30.5"));

        Assert.Equal(0, run.ExitCode);
        // replace_data means the old key is gone, not merged.
        Assert.Equal("""{"level":2}""", PythonJson.Dump(JsonUtil.Get(run.Json(), "data")));

        var write = Assert.Single(agent.State.AggregateWrites);
        Assert.True(write.ReplaceData);
        Assert.True(write.SaveLog);
        Assert.Equal(30.5f, write.MaxAgeSecs);
    }

    [Fact]
    public async Task ReplaceKeysAreSentAsAList()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        var run = await RunCliAsync(Agent(
            agent,
            "update_channel_aggregate",
            "ui_state",
            """{"a": 1}""",
            "--replace-keys",
            "state.children,other"));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(["state.children", "other"], Assert.Single(agent.State.AggregateWrites).ReplaceKeys);
    }

    [Fact]
    public async Task AnAgentIdRoutesTheWriteToThatAgent()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        var run = await RunCliAsync(Agent(
            agent, "update_channel_aggregate", "ui_state", """{"a": 1}""", "--agent-id", "999"));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(999UL, Assert.Single(agent.State.AggregateWrites).AgentId);
        // Keyed as the other agent's channel, not as this agent's.
        Assert.Null(agent.State.Aggregate("ui_state"));
        Assert.Equal("""{"a":1}""", PythonJson.Dump(agent.State.Aggregate("999:ui_state")));
    }

    [Fact]
    public async Task ADefaultWriteOmitsQosAndAgentId()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        await RunCliAsync(Agent(agent, "update_channel_aggregate", "ui_state", """{"a": 1}"""));

        // A CLI write has to stay byte-identical to a pre-qos client's, or an
        // agent that doesn't know the field rejects it.
        var write = Assert.Single(agent.State.AggregateWrites);
        Assert.Null(write.Qos);
        Assert.Null(write.AgentId);
    }

    [Fact]
    public async Task QosZeroIsSentAsAtMostOnce()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        await RunCliAsync(Agent(agent, "update_channel_aggregate", "ui_state", """{"a": 1}""", "--qos", "0"));

        Assert.Equal(0U, Assert.Single(agent.State.AggregateWrites).Qos);
    }

    [Fact]
    public async Task CreatingAMessagePrintsTheNewId()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        var run = await RunCliAsync(
            Agent(agent, "create_message", "log", """{"event": "boot"}""", "--timestamp", "1700000000000"));

        Assert.Equal(0, run.ExitCode);
        Assert.True(JsonUtil.AsId(run.Json()) > 0);

        var message = Assert.Single(agent.State.Messages);
        Assert.Equal("log", message.Channel);
        Assert.Equal(1700000000000UL, message.Timestamp);
        Assert.Equal("""{"event":"boot"}""", PythonJson.Dump(message.Data));
    }

    [Fact]
    public async Task AnIsoTimestampIsConvertedForTheWire()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        var run = await RunCliAsync(Agent(
            agent, "create_message", "log", """{"a":1}""", "--timestamp", "2023-11-14T22:13:20Z"));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(1700000000000UL, Assert.Single(agent.State.Messages).Timestamp);
    }

    [Fact]
    public async Task ListMessagesConvertsATimeBoundToASnowflake()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        var run = await RunCliAsync(Agent(
            agent, "list_messages", "log", "--before", "1767225600000", "--limit", "5"));

        Assert.Equal(0, run.ExitCode);

        // --before takes a time; the wire takes a snowflake id. Getting this
        // wrong (sending the raw millis) silently returns nothing, because a
        // snowflake for 1970 is below every real message id.
        var query = Assert.Single(agent.State.MessageQueries);
        Assert.Equal(1767225600000UL, Snowflake.UnixMillisFrom(query.Before!.Value));
        Assert.Equal(5U, query.Limit);
    }

    [Fact]
    public async Task ASnowflakeBoundIsPassedStraightThrough()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        var raw = Snowflake.GenerateAt(1767225600000UL);
        var run = await RunCliAsync(Agent(
            agent, "list_messages", "log", "--before-id", raw.ToString()));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(raw, Assert.Single(agent.State.MessageQueries).Before);
    }

    [Fact]
    public async Task ATimeBoundBeforeTheDooverEpochIsRejected()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        // 2023 predates the epoch, so there is no snowflake for it. Silently
        // wrapping would send a bound above every real message id.
        var run = await RunCliAsync(Agent(agent, "list_messages", "log", "--before", "1700000000000"));

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("doover epoch", run.Stderr, StringComparison.Ordinal);
        Assert.Empty(agent.State.MessageQueries);
    }

    [Fact]
    public async Task ListMessagesPrintsAJsonArray()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        agent.State.SeedMessage("log", 10, new JsonObject { ["a"] = 1 });
        agent.State.SeedMessage("log", 20, new JsonObject { ["a"] = 2 });

        var run = await RunCliAsync(Agent(agent, "list_messages", "log", "--field-names", "a"));

        Assert.Equal(0, run.ExitCode);
        var array = Assert.IsType<JsonArray>(run.Json());
        Assert.Equal(2, array.Count);
        Assert.Equal(10UL, JsonUtil.AsId(JsonUtil.Get(array[0], "message_id")));
    }

    [Fact]
    public async Task ListChannelsPrintsTheCloudSyncFlagWithTheChannels()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        agent.State.SeedAggregate("tag_values", new JsonObject());
        agent.State.SeedAggregate("ui_state", new JsonObject { ["a"] = 1 });

        var run = await RunCliAsync(Agent(agent, "list_channels", "--include-aggregate"));

        Assert.Equal(0, run.ExitCode);
        // from_cloud false would mean the agent answered from its own cache, so
        // the listing could be a subset — worth printing alongside the channels.
        Assert.True(JsonUtil.AsBool(JsonUtil.Get(run.Json(), "from_cloud")));

        var channels = Assert.IsType<JsonArray>(JsonUtil.Get(run.Json(), "channels"));
        Assert.Equal(2, channels.Count);
        Assert.Equal(
            ["tag_values", "ui_state"],
            channels.Select(channel => JsonUtil.AsString(JsonUtil.Get(channel, "name"))));
        Assert.Equal("""{"a":1}""", PythonJson.Dump(JsonUtil.GetPath(channels[1], "aggregate")));
    }

    [Fact]
    public async Task ListChannelsWithoutIncludeAggregateOmitsTheBodies()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        agent.State.SeedAggregate("ui_state", new JsonObject { ["a"] = 1 });

        var run = await RunCliAsync(Agent(agent, "list_channels"));

        Assert.Equal(0, run.ExitCode);
        var channels = Assert.IsType<JsonArray>(JsonUtil.Get(run.Json(), "channels"));
        // The names are the point of a bare listing; reading every aggregate to
        // answer it would be the expensive part.
        Assert.Null(JsonUtil.GetPath(Assert.Single(channels), "aggregate"));
    }

    [Fact]
    public async Task ListChannelsReportsAnUnsyncedAgentAsALocalAnswer()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();
        agent.State.CloudSynced = false;
        agent.State.SeedAggregate("ui_state", new JsonObject());

        var run = await RunCliAsync(Agent(agent, "list_channels"));

        Assert.Equal(0, run.ExitCode);
        Assert.False(JsonUtil.AsBool(JsonUtil.Get(run.Json(), "from_cloud")));
    }

    [Fact]
    public async Task TheStatusProbesMakeARequestBeforeReportingTheFlag()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        // The flags only mean anything after a round trip; the command makes one
        // rather than reporting the never-connected default.
        foreach (var command in
                 new[] { "get_is_dda_available", "get_is_dda_online", "get_has_dda_been_online" })
        {
            var run = await RunCliAsync(Agent(agent, command));
            Assert.Equal(0, run.ExitCode);
            Assert.Equal("true", run.Stdout.Trim());
        }
    }

    [Fact]
    public async Task FetchTurnTokenPrintsEveryUri()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        var run = await RunCliAsync(Agent(agent, "fetch_turn_token", "front_gate"));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("turn-user", JsonUtil.AsString(JsonUtil.Get(run.Json(), "username")));
        Assert.Equal(2, Assert.IsType<JsonArray>(JsonUtil.Get(run.Json(), "uris")).Count);
    }

    [Fact]
    public async Task ListenChannelPrintsOneObjectPerEventAndStopsAtTheLimit()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var cli = Program.RunAsync(
            Agent(agent, "listen_channel", "ui_cmds", "--limit", "2"), stdout, stderr, timeout.Token);

        // Wait until the CLI's subscription is registered, then drive it.
        while (agent.State.SubscriberCount("ui_cmds") == 0)
        {
            timeout.Token.ThrowIfCancellationRequested();
            await Task.Delay(20, timeout.Token);
        }

        agent.State.PublishEvent("ui_cmds", "CHANNEL_UPDATE", new JsonObject { ["n"] = 1 });
        agent.State.PublishEvent("ui_cmds", "CHANNEL_UPDATE", new JsonObject { ["n"] = 2 });
        // A third event must not be printed: --limit is a stop, not a filter.
        agent.State.PublishEvent("ui_cmds", "CHANNEL_UPDATE", new JsonObject { ["n"] = 3 });

        Assert.Equal(0, await cli);

        var run = new Run(0, stdout.ToString(), stderr.ToString());
        var events = run.Lines();
        Assert.Equal(2, events.Count);
        Assert.Equal("CHANNEL_UPDATE", JsonUtil.AsString(JsonUtil.Get(events[0], "event_name")));
        Assert.Equal(1L, JsonUtil.AsLong(JsonUtil.GetPath(events[0], "payload", "n")));
        Assert.Equal(2L, JsonUtil.AsLong(JsonUtil.GetPath(events[1], "payload", "n")));
    }

    [Fact]
    public async Task AnUnknownSectionListsTheOnesThatExist()
    {
        var run = await RunCliAsync(["telepathy", "test_comms"]);

        Assert.Equal(1, run.ExitCode);
        Assert.Equal("", run.Stdout);
        Assert.Contains("unknown section 'telepathy'", run.Stderr, StringComparison.Ordinal);
        Assert.Contains("device_agent, platform, modbus", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownCommandFailsWithoutDialling()
    {
        // No agent is running: reaching the sidecar before validating the command
        // would turn a typo into a connection error.
        var run = await RunCliAsync(["device_agent", "definitely_not_a_command"]);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("definitely_not_a_command", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMissingPositionalIsAUsageErrorNotAStackTrace()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        var run = await RunCliAsync(Agent(agent, "fetch_channel_aggregate"));

        Assert.Equal(1, run.ExitCode);
        Assert.Equal("Error: missing argument: channel name\n", run.Stderr.Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task BadJsonNamesTheArgumentItCameFrom()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        var run = await RunCliAsync(Agent(agent, "update_channel_aggregate", "ui_state", "{oops}"));

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("aggregate payload is not valid JSON", run.Stderr, StringComparison.Ordinal);
        Assert.Empty(agent.State.AggregateWrites);
    }

    [Fact]
    public async Task NoArgumentsPrintsUsageAndFails()
    {
        var run = await RunCliAsync([]);

        // Nonzero, so `doover` alone in a script doesn't look like success.
        Assert.Equal(1, run.ExitCode);
        Assert.Contains("Usage:", run.Stdout, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("help")]
    public async Task HelpSucceedsAndListsEverySection(string flag)
    {
        var run = await RunCliAsync([flag]);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("device_agent:", run.Stdout, StringComparison.Ordinal);
        Assert.Contains("platform:", run.Stdout, StringComparison.Ordinal);
        Assert.Contains("modbus:", run.Stdout, StringComparison.Ordinal);
        // Every command is discoverable from --help alone.
        Assert.Contains("fetch_channel_aggregate", run.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShellModeIsRejectedAsAUsageError()
    {
        var run = await RunCliAsync(["--shell", "device_agent", "test_comms"]);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("--shell is not supported", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEnvironmentVariableSuppliesTheUriWhenNoFlagDoes()
    {
        await using var agent = await FakeDeviceAgent.StartAsync();

        var previous = Environment.GetEnvironmentVariable("DDA_URI");
        Environment.SetEnvironmentVariable("DDA_URI", agent.Uri);
        try
        {
            var run = await RunCliAsync(["device_agent", "test_comms", "from-env"]);

            Assert.Equal(0, run.ExitCode);
            Assert.Equal("\"from-env\"", run.Stdout.Trim());
        }
        finally
        {
            Environment.SetEnvironmentVariable("DDA_URI", previous);
        }
    }
}
