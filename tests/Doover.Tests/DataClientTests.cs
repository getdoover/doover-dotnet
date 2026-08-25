using System.Net;
using System.Text.Json.Nodes;
using Doover.Api;
using Doover.Models;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The cloud HTTP client: endpoint shapes, query encoding, gzip, auth headers,
/// retry, status mapping, and the anti-recursion guard that stops a processor
/// re-triggering itself.
/// </summary>
public class DataClientTests
{
    private const string BaseUrl = "https://data.example.test/api";

    private static (RecordingHttpHandler Handler, DataClient Client) Build(ulong agentId = 42)
    {
        var handler = new RecordingHttpHandler();
        var client = new DataClient(BaseUrl, new HttpClient(handler))
        {
            AgentId = agentId,
            // Keep the retry tests instant; the backoff itself is asserted by
            // counting attempts, not by timing them.
            RetryDelay = TimeSpan.FromMilliseconds(1),
        };
        client.Token = "test-token";
        return (handler, client);
    }

    [Fact]
    public async Task ChannelReadsHitTheAgentScopedEndpoint()
    {
        var (handler, client) = Build();
        using var _client = client;
        handler.Default = (HttpStatusCode.OK, """{"name":"state","owner_id":"42","is_private":false,"aggregate":{"data":{"level":1}}}""");

        var channel = await client.FetchChannelAsync("state");

        var request = handler.Single();
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/api/agents/42/channels/state", request.Path);
        Assert.Equal([("include_aggregate", "true")], request.Query);

        Assert.Equal("state", channel.Name);
        Assert.Equal(42ul, channel.OwnerId);
        Assert.Equal(1, JsonUtil.AsLong(JsonUtil.Get(channel.AggregateData, "level")));
    }

    [Fact]
    public async Task TheAuthAndOrganisationHeadersAreSent()
    {
        var (handler, client) = Build();
        using var _client = client;
        client.OrganisationId = "9001";

        await client.FetchChannelAggregateRawAsync("state");

        var request = handler.Single();
        Assert.Equal("Bearer test-token", request.Authorization);
        Assert.Equal("9001", request.Organisation);
    }

    [Fact]
    public async Task AMissingAgentIdIsARefusalRatherThanARequestToAgentZero()
    {
        using var client = new DataClient(BaseUrl, new HttpClient(new RecordingHttpHandler()));
        var error = await Assert.ThrowsAsync<DooverException>(
            () => client.FetchChannelAggregateRawAsync("state"));
        Assert.Contains("agent_id", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AggregateWritesEncodeTheirOptionsAsQueryParameters()
    {
        var (handler, client) = Build();
        using var _client = client;

        var options = new AggregateOptions
        {
            SaveLog = true,
            ClearAttachments = true,
            SuppressResponse = true,
        };
        options.ReplaceKeys.Add("state.children.my_app");
        options.ReplaceKeys.Add("state.children.other");

        var result = await client.UpdateChannelAggregateHttpAsync(
            "ui_state", new JsonObject { ["a"] = 1 }, options);

        var request = handler.Single();
        Assert.Equal(HttpMethod.Patch, request.Method);
        Assert.Equal("/api/agents/42/channels/ui_state/aggregate", request.Path);

        // pydoover filters falsy params out entirely, renders bools lowercased,
        // and repeats a key for a list parameter.
        Assert.Equal(
            [
                ("suppress_response", "true"),
                ("clear_attachments", "true"),
                ("log_update", "true"),
                ("replace", "state.children.my_app"),
                ("replace", "state.children.other"),
            ],
            request.Query);

        // The suppressed path returns nothing without inspecting the body: the
        // server sent no aggregate to parse.
        Assert.Null(result);
    }

    [Fact]
    public async Task DefaultAggregateWritesSendNoQueryAtAll()
    {
        var (handler, client) = Build();
        using var _client = client;

        await client.UpdateChannelAggregateHttpAsync(
            "state", new JsonObject { ["a"] = 1 }, new AggregateOptions());

        Assert.Empty(handler.Single().Query);
    }

    [Fact]
    public async Task ReplacingTheWholeAggregateUsesPut()
    {
        var (handler, client) = Build();
        using var _client = client;

        await client.UpdateChannelAggregateHttpAsync(
            "state", new JsonObject { ["a"] = 1 }, new AggregateOptions { ReplaceData = true });

        Assert.Equal(HttpMethod.Put, handler.Single().Method);
    }

    [Fact]
    public async Task ASmallBodyIsSentPlainAndALargerOneGzipped()
    {
        var (handler, client) = Build();
        using var _client = client;

        // pydoover's MIN_COMPRESS_SIZE is 50 bytes of JSON.
        var small = new JsonObject { ["a"] = 1 };
        await client.UpdateChannelAggregateHttpAsync("state", small, new AggregateOptions());
        Assert.Null(handler.Requests[0].ContentEncoding);
        Assert.Equal("""{"a":1}""", PythonJson.Dump(handler.Requests[0].Json()));

        var large = new JsonObject();
        for (var i = 0; i < 20; i++)
        {
            large[$"key_{i}"] = i;
        }

        await client.UpdateChannelAggregateHttpAsync("state", large, new AggregateOptions());
        Assert.Equal("gzip", handler.Requests[1].ContentEncoding);
        // And it round-trips: the payload is intact under the compression.
        Assert.Equal(20, ((JsonObject)handler.Requests[1].Json()!).Count);
    }

    [Fact]
    public async Task AMessageCarriesItsPayloadUnderDataAndAnOptionalStamp()
    {
        var (handler, client) = Build();
        using var _client = client;
        handler.Default = (HttpStatusCode.OK, """{"id":"1440132634058931000"}""");

        await client.CreateMessageHttpAsync(
            "log", new JsonObject { ["level"] = 1 }, timestampMs: 1_700_000_000_000);

        var request = handler.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/agents/42/channels/log/messages", request.Path);
        Assert.Equal(
            """{"data":{"level":1},"ts":1700000000000}""",
            PythonJson.Dump(request.Json()));
    }

    [Fact]
    public async Task AStringifiedMessageIdIsCoercedBackToANumber()
    {
        var (handler, client) = Build();
        using var _client = client;
        // The cloud stringifies 64-bit ids so JS clients don't truncate them.
        handler.Default = (HttpStatusCode.OK, """{"id":"1440132634058931000"}""");

        var id = await ((IChannelBackend)client).CreateMessageAsync("log", new JsonObject());
        Assert.Equal(1440132634058931000ul, id);
    }

    [Fact]
    public async Task ListingMessagesEncodesItsBoundsAndRepeatedFieldFilters()
    {
        var (handler, client) = Build();
        using var _client = client;
        handler.Default = (HttpStatusCode.OK, "[]");

        var query = new ListMessagesQuery { Before = 200, After = 100, Limit = 10 };
        query.FieldNames.Add("level");
        query.FieldNames.Add("state");

        Assert.Empty(await client.ListMessagesAsync("log", query));

        Assert.Equal(
            [
                ("before", "200"), ("after", "100"), ("limit", "10"),
                ("field_name", "level"), ("field_name", "state"),
            ],
            handler.Single().Query);
    }

    [Fact]
    public async Task StatusCodesMapToTypedExceptions()
    {
        var (handler, client) = Build();
        using var _client = client;

        handler.Respond(HttpStatusCode.NotFound, "no such channel");
        var notFound = await Assert.ThrowsAsync<NotFoundException>(
            () => client.FetchChannelAggregateRawAsync("nope"));
        Assert.Contains("no such channel", notFound.Message, StringComparison.Ordinal);

        handler.Respond(HttpStatusCode.Forbidden, "no grant");
        var forbidden = await Assert.ThrowsAsync<HttpException>(
            () => client.FetchChannelAggregateRawAsync("state"));
        Assert.Equal(403, forbidden.Code);
    }

    [Fact]
    public async Task A4xxIsNotRetriedButA5xxIs()
    {
        var (handler, client) = Build();
        using var _client = client;

        // A client error is the caller's fault; retrying it just wastes time.
        handler.Respond(HttpStatusCode.BadRequest, "bad payload");
        await Assert.ThrowsAsync<HttpException>(() => client.FetchChannelAggregateRawAsync("state"));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A5xxIsRetriedUpToMaxRetriesThenSurfaces()
    {
        var (handler, client) = Build();
        using var _client = client;
        client.MaxRetries = 3;

        handler.Default = (HttpStatusCode.BadGateway, "upstream down");
        var error = await Assert.ThrowsAsync<HttpException>(
            () => client.FetchChannelAggregateRawAsync("state"));

        Assert.Equal(502, error.Code);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task ATransientFailureSucceedsOnARetry()
    {
        var (handler, client) = Build();
        using var _client = client;

        handler.Respond(HttpStatusCode.ServiceUnavailable, "restarting");
        handler.Default = (HttpStatusCode.OK, """{"data":{"level":5}}""");

        var aggregate = await client.FetchChannelAggregateRawAsync("state");

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(5, JsonUtil.AsLong(JsonUtil.GetPath(aggregate, "data", "level")));
    }

    [Fact]
    public async Task ATransportErrorIsRetriedAndThenReportedAsOne()
    {
        var (handler, client) = Build();
        using var _client = client;
        client.MaxRetries = 2;

        handler.TransportFailures = 2;
        await Assert.ThrowsAsync<RequestException>(
            () => client.FetchChannelAggregateRawAsync("state"));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task TheBodyIsCompressedOnceNotPerRetry()
    {
        var (handler, client) = Build();
        using var _client = client;
        client.MaxRetries = 3;
        handler.Default = (HttpStatusCode.BadGateway, "down");

        var large = new JsonObject();
        for (var i = 0; i < 20; i++)
        {
            large[$"key_{i}"] = i;
        }

        await Assert.ThrowsAsync<HttpException>(
            () => client.UpdateChannelAggregateHttpAsync("state", large, new AggregateOptions()));

        // Every attempt sent the identical compressed bytes: the encode happens
        // before the retry loop, as it does in pydoover.
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.Equal("gzip", request.ContentEncoding));
        Assert.All(handler.Requests, request =>
            Assert.Equal(handler.Requests[0].Body, request.Body));
    }

    // -- the anti-recursion guard ------------------------------------------

    [Fact]
    public async Task WritingBackToTheInvokingChannelIsRefused()
    {
        var (handler, client) = Build();
        using var _client = client;
        client.AppKey = "my_app";
        client.InvokingChannel = "some_channel";

        // The classic processor infinite loop: handle an event, publish to the
        // channel that triggered it, get invoked again.
        var error = await Assert.ThrowsAsync<DooverException>(
            () => client.UpdateChannelAggregateHttpAsync(
                "some_channel", new JsonObject { ["a"] = 1 }, new AggregateOptions()));

        Assert.Contains("Cannot publish to the invoking channel", error.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task WritingToAnotherChannelIsFine()
    {
        var (handler, client) = Build();
        using var _client = client;
        client.AppKey = "my_app";
        client.InvokingChannel = "some_channel";

        await client.UpdateChannelAggregateHttpAsync(
            "another_channel", new JsonObject { ["a"] = 1 }, new AggregateOptions());

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task TagValuesIsTheOneExceptionAndOnlyWithinTheAppsOwnScope()
    {
        var (handler, client) = Build();
        using var _client = client;
        client.AppKey = "my_app";
        client.InvokingChannel = "tag_values";

        // Writing this app's own tags is how a processor does its job, so it's
        // allowed even when a tag_values event is what invoked it.
        await client.UpdateChannelAggregateHttpAsync(
            "tag_values",
            new JsonObject { ["my_app"] = new JsonObject { ["level"] = 1 } },
            new AggregateOptions());
        Assert.Single(handler.Requests);

        // Writing another app's tags from that same invocation would re-trigger
        // whatever is watching them.
        var error = await Assert.ThrowsAsync<DooverException>(
            () => client.UpdateChannelAggregateHttpAsync(
                "tag_values",
                new JsonObject { ["other_app"] = new JsonObject { ["level"] = 1 } },
                new AggregateOptions()));

        Assert.Contains("outside the scope of this app", error.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task TheGuardCoversMessagesToo()
    {
        var (handler, client) = Build();
        using var _client = client;
        client.InvokingChannel = "log";

        await Assert.ThrowsAsync<DooverException>(
            () => client.CreateMessageHttpAsync("log", new JsonObject { ["a"] = 1 }));
        Assert.Empty(handler.Requests);
    }

    // -- connection pings ---------------------------------------------------

    [Fact]
    public async Task AConnectionPingWritesBothAMessageAndAnAggregate()
    {
        var (handler, client) = Build();
        using var _client = client;

        await client.PingConnectionAtAsync(new PingConnectionArgs
        {
            OnlineAtMs = 1_700_000_000_000,
            PingAtMs = 1_700_000_001_000,
            ConnectionStatus = ConnectionStatus.PeriodicUnknown,
            Determination = ConnectionDetermination.Online,
        });

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("/api/agents/42/channels/doover_connection/messages", handler.Requests[0].Path);
        Assert.Equal("/api/agents/42/channels/doover_connection/aggregate", handler.Requests[1].Path);

        // Both carry the identical payload, in pydoover's shape.
        var payload = handler.Requests[1].Json();
        Assert.Equal("PeriodicUnknown", JsonUtil.GetString(JsonUtil.Get(payload, "status"), "status"));
        Assert.Equal("Online", JsonUtil.GetString(payload, "determination"));
        Assert.Equal(
            1_700_000_000_000,
            JsonUtil.AsLong(JsonUtil.GetPath(payload, "status", "last_online")));
        Assert.Equal(
            1_700_000_001_000,
            JsonUtil.AsLong(JsonUtil.GetPath(payload, "status", "last_ping")));
        // The IP is deliberately null rather than resolved by an outbound call.
        Assert.Null(JsonUtil.GetPath(payload, "status", "ip"));
    }

    [Fact]
    public async Task ANotificationIsValidatedBeforeTheWrite()
    {
        var (handler, client) = Build();
        using var _client = client;

        // The server would silently replace an unusable payload with one whose
        // message is the raw JSON, so this has to fail here.
        await Assert.ThrowsAsync<InvalidPayloadException>(
            () => client.SendNotificationAsync(new Notification("  ")));
        Assert.Empty(handler.Requests);

        handler.Default = (HttpStatusCode.OK, """{"id":"1"}""");
        await client.SendNotificationAsync(
            new Notification("tank low").WithSeverity(NotificationSeverity.Warn));

        var request = handler.Single();
        Assert.Equal("/api/agents/42/channels/notifications/messages", request.Path);
        Assert.Equal(
            """{"data":{"message":"tank low","severity":6}}""",
            PythonJson.Dump(request.Json()));
    }

    // -- the IChannelBackend view ------------------------------------------

    [Fact]
    public async Task AsAChannelBackendItReadsTheDataSubtreeAndTreats404AsAbsent()
    {
        var (handler, client) = Build();
        using var _client = client;
        IChannelBackend backend = client;

        handler.Respond(HttpStatusCode.OK, """{"data":{"level":3},"last_updated":1}""");
        Assert.Equal(3, JsonUtil.AsLong(JsonUtil.Get(await backend.FetchChannelDataAsync("state"), "level")));

        handler.Respond(HttpStatusCode.NotFound, "gone");
        Assert.Null(await backend.FetchChannelDataAsync("state"));

        // No persistent connection, which is what gates the subscription-dependent
        // behaviour in the shared managers.
        Assert.False(backend.HasPersistentConnection);
    }

    [Fact]
    public async Task TheChannelBackendWriteSuppressesTheEchoItWouldDiscard()
    {
        var (handler, client) = Build();
        using var _client = client;
        IChannelBackend backend = client;

        await backend.UpdateChannelAggregateAsync(
            "tag_values", new JsonObject { ["a"] = 1 }, new AggregateOptions { SaveLog = true });

        // The interface method returns nothing, so asking the server to build and
        // send the aggregate back is pure waste.
        Assert.Equal(
            [("suppress_response", "true"), ("log_update", "true")],
            handler.Single().Query);
    }

    [Fact]
    public async Task ProcessorInfoEndpointsParseTheUpgradePayload()
    {
        var (handler, client) = Build();
        using var _client = client;
        handler.Default = (HttpStatusCode.OK, """
            {"agent_id":"4242","organisation_id":7,"app_key":"my_app","token":"full-token",
             "deployment_config":{"APP_ID":"app-1"},"tag_values":{"my_app":{"level":1}},
             "connection_data":{"config":{"offline_after":120},"status":{}}}
            """);

        var info = await client.FetchSubscriptionInfoAsync("sub-1");

        Assert.Equal("/api/processors/subscriptions/sub-1", handler.Single().Path);
        // The ids arrive as a string or a number depending on the endpoint.
        Assert.Equal(4242ul, info.AgentId);
        Assert.Equal(7ul, info.OrganisationId);
        Assert.Equal("my_app", info.AppKey);
        Assert.Equal("full-token", info.Token);
        Assert.Equal("app-1", JsonUtil.GetString(info.DeploymentConfig, "APP_ID"));
        Assert.Equal(1, JsonUtil.AsLong(JsonUtil.GetPath(info.TagValues, "my_app", "level")));
    }

    [Fact]
    public async Task ScheduleInfoUsesItsOwnEndpoint()
    {
        var (handler, client) = Build();
        using var _client = client;
        handler.Default = (HttpStatusCode.OK,
            """{"agent_id":1,"app_key":"a","token":"t"}""");

        await client.FetchScheduleInfoAsync("sched-9");
        Assert.Equal("/api/processors/schedules/sched-9", handler.Single().Path);
    }

    [Fact]
    public void AnUpgradePayloadMissingItsEssentialsIsRejected()
    {
        // Half a token upgrade is worse than none: the processor would run with an
        // agent id of zero and write to the wrong place.
        Assert.Throws<InvalidPayloadException>(
            () => SubscriptionInfo.FromJson(new JsonObject { ["app_key"] = "a", ["token"] = "t" }));
        Assert.Throws<InvalidPayloadException>(
            () => SubscriptionInfo.FromJson(new JsonObject { ["agent_id"] = 1, ["token"] = "t" }));
        Assert.Throws<InvalidPayloadException>(
            () => SubscriptionInfo.FromJson(new JsonObject { ["agent_id"] = 1, ["app_key"] = "a" }));
    }

    [Fact]
    public void TheEndpointDefaultsToTheProductionApiOrTheEnvironmentOverride()
    {
        using var production = new DataClient();
        Assert.Equal("https://data.doover.com/api", production.BaseUrl);

        // A trailing slash would otherwise double up in every path.
        using var trimmed = new DataClient("https://data.example.test/api/");
        Assert.Equal("https://data.example.test/api", trimmed.BaseUrl);
    }
}
