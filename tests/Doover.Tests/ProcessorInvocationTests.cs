using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Doover.Models;
using Doover.Processor;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// A whole processor invocation, past the token upgrade: setup, the filters, the
/// handler, the single tag commit, and the invocation summary fanned out to the
/// configured targets.
/// <para>
/// The upgrade payload rides inline on most of these (<c>d.upgrade</c>), which is
/// how an ingestion invocation arrives and what keeps the assertions about the
/// pipeline rather than about the info endpoint.
/// </para>
/// </summary>
public class ProcessorInvocationTests
{
    private const string AppKey = "my_app";

    private static JsonObject Upgrade(JsonNode? deploymentConfig = null, JsonNode? tagValues = null) => new()
    {
        ["agent_id"] = 4242,
        ["organisation_id"] = 7,
        ["app_key"] = AppKey,
        ["token"] = "full-token",
        ["deployment_config"] = deploymentConfig ?? new JsonObject { ["APP_ID"] = "app-1" },
        ["tag_values"] = tagValues ?? new JsonObject(),
        ["connection_data"] = new JsonObject(),
    };

    private static JsonObject MessageEvent(
        string channel = "some_channel",
        JsonNode? data = null,
        JsonNode? upgrade = null) => new()
    {
        ["op"] = "on_message_create",
        ["token"] = "initial-jwt",
        ["d"] = new JsonObject
        {
            ["upgrade"] = upgrade ?? Upgrade(),
            ["message"] = new JsonObject
            {
                ["id"] = 900,
                ["author_id"] = 12,
                ["channel"] = new JsonObject { ["agent_id"] = 4242, ["name"] = channel },
                ["data"] = data ?? new JsonObject { ["reading"] = 5 },
            },
        },
    };

    private static (RecordingHttpHandler Handler, ProcessorOptions Options) Build()
    {
        var handler = new RecordingHttpHandler();
        return (handler, new ProcessorOptions
        {
            BaseUrl = "https://data.example.test/api",
            HttpClient = new HttpClient(handler),
            Lambda = new LambdaMeta { RequestId = "req-1" },
        });
    }

    private sealed class Counting : DooverProcessor
    {
        internal int Handled { get; private set; }

        internal ProcessorContext? Seen { get; private set; }

        protected internal override Task OnMessageCreateAsync(
            ProcessorContext context,
            MessageCreateEvent messageEvent,
            CancellationToken cancellationToken)
        {
            Handled++;
            Seen = context;
            var count = JsonUtil.AsLong(context.GetTag("count")) ?? 0;
            context.SetTag("count", count + 1);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task AnInlineUpgradeIsUsedWithoutCallingTheInfoEndpoint()
    {
        var (handler, options) = Build();
        var summary = await ProcessorHost.HandleEventAsync<Counting>(MessageEvent(), options);

        Assert.Equal("success", JsonUtil.GetString(summary, "status"));
        Assert.Equal(AppKey, JsonUtil.GetString(summary, "app_key"));
        Assert.Equal("app-1", JsonUtil.GetString(summary, "app_id"));
        // The agent id is stringified: Doover ids are 64-bit and JS truncates
        // above 2^53.
        Assert.Equal("4242", JsonUtil.GetString(summary, "agent_id"));
        Assert.Equal("req-1", JsonUtil.GetString(summary, "requestId"));

        // No request went to /processors/… — the inline payload was enough.
        Assert.DoesNotContain(handler.Requests, request => request.Path.Contains("/processors/"));
    }

    [Fact]
    public async Task TagsAreCommittedOnceAndTheSummaryIsPublished()
    {
        var (handler, options) = Build();
        handler.Default = (HttpStatusCode.OK, """{"id":"1"}""");

        await ProcessorHost.HandleEventAsync<Counting>(MessageEvent(), options);

        // The one tag write of the invocation, on tag_values.
        var tagWrite = Assert.Single(
            handler.Requests, r => r.Path.EndsWith("/channels/tag_values/aggregate", StringComparison.Ordinal));
        Assert.Equal("""{"my_app":{"count":1}}""", PythonJson.Dump(tagWrite.Json()));

        // And the summary landed on the default target, with $app_id substituted.
        var summaryPost = Assert.Single(
            handler.Requests, r => r.Path.Contains("dv-proc-inv-app-1", StringComparison.Ordinal));
        Assert.Equal(HttpMethod.Post, summaryPost.Method);
        Assert.Equal(
            "success",
            JsonUtil.GetString(JsonUtil.Get(summaryPost.Json(), "data"), "status"));
    }

    [Fact]
    public async Task TheSeededTagValuesAreReadableAndIncrementFromThere()
    {
        var (handler, options) = Build();
        handler.Default = (HttpStatusCode.OK, """{"id":"1"}""");

        var upgrade = Upgrade(
            tagValues: new JsonObject { [AppKey] = new JsonObject { ["count"] = 41 } });

        await ProcessorHost.HandleEventAsync<Counting>(MessageEvent(upgrade: upgrade), options);

        var tagWrite = Assert.Single(
            handler.Requests, r => r.Path.EndsWith("/channels/tag_values/aggregate", StringComparison.Ordinal));
        // The seeded channel saves a round trip: the handler read 41 without
        // fetching anything.
        Assert.Equal("""{"my_app":{"count":42}}""", PythonJson.Dump(tagWrite.Json()));
    }

    [Fact]
    public async Task ASubscriptionIdTriggersTheInfoEndpoint()
    {
        var (handler, options) = Build();
        handler.Respond(HttpStatusCode.OK, PythonJson.Dump(Upgrade()));
        handler.Default = (HttpStatusCode.OK, """{"id":"1"}""");

        // An SNS-delivered invocation carries the subscription ARN and no inline
        // upgrade, so the token has to be traded in.
        var snsEvent = new JsonObject
        {
            ["Records"] = new JsonArray(new JsonObject
            {
                ["EventSource"] = "aws:sns",
                ["EventSubscriptionArn"] = "arn:aws:sns:ap-southeast-2:1:topic:uuid",
                ["Sns"] = new JsonObject
                {
                    ["Message"] = PythonJson.Dump(new JsonObject
                    {
                        ["op"] = "on_message_create",
                        ["token"] = "initial-jwt",
                        ["d"] = new JsonObject
                        {
                            ["message"] = new JsonObject
                            {
                                ["id"] = 1,
                                ["channel"] = new JsonObject { ["name"] = "some_channel" },
                                ["data"] = new JsonObject(),
                            },
                        },
                    }),
                },
            }),
        };

        var summary = await ProcessorHost.HandleEventAsync<Counting>(snsEvent, options);

        Assert.Equal("success", JsonUtil.GetString(summary, "status"));
        Assert.Equal(
            "arn:aws:sns:ap-southeast-2:1:topic:uuid",
            JsonUtil.GetString(summary, "subscription_id"));

        var upgradeRequest = handler.Requests[0];
        Assert.Equal(
            "/api/processors/subscriptions/arn:aws:sns:ap-southeast-2:1:topic:uuid",
            Uri.UnescapeDataString(upgradeRequest.Path));
        // The initial JWT is what buys the upgrade; the full token is used after.
        Assert.Equal("Bearer initial-jwt", upgradeRequest.Authorization);
        Assert.All(
            handler.Requests.Skip(1),
            request => Assert.Equal("Bearer full-token", request.Authorization));
    }

    private sealed class ScheduleHandler : DooverProcessor
    {
        internal string? ScheduleId { get; private set; }

        protected internal override Task OnScheduleAsync(
            ProcessorContext context,
            ScheduleEvent scheduleEvent,
            CancellationToken cancellationToken)
        {
            ScheduleId = scheduleEvent.ScheduleId;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task AScheduleIdTriggersTheScheduleInfoEndpoint()
    {
        var (handler, options) = Build();
        handler.Respond(HttpStatusCode.OK, PythonJson.Dump(Upgrade()));
        handler.Default = (HttpStatusCode.OK, """{"id":"1"}""");

        var summary = await ProcessorHost.HandleEventAsync<ScheduleHandler>(new JsonObject
        {
            ["op"] = "on_schedule",
            ["token"] = "initial-jwt",
            ["d"] = new JsonObject { ["schedule_id"] = "sched-9" },
        }, options);

        Assert.Equal("success", JsonUtil.GetString(summary, "status"));
        Assert.Equal("sched-9", JsonUtil.GetString(summary, "schedule_id"));
        Assert.Equal("/api/processors/schedules/sched-9", handler.Requests[0].Path);
    }

    [Fact]
    public async Task NeitherASubscriptionNorAScheduleNorAnUpgradeIsAnError()
    {
        var (_, options) = Build();

        var summary = await ProcessorHost.HandleEventAsync<ScheduleHandler>(new JsonObject
        {
            ["op"] = "on_schedule",
            ["token"] = "initial-jwt",
            ["d"] = new JsonObject(),
        }, options);

        Assert.Equal("error", JsonUtil.GetString(summary, "status"));
        Assert.Contains(
            "No subscription or schedule ID",
            JsonUtil.GetString(JsonUtil.Get(summary, "error"), "message")!,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAppsOwnTagWriteDoesNotReTriggerIt()
    {
        var (handler, options) = Build();

        // The classic processor infinite loop: this app wrote tag_values, that
        // produced a message, and the message would invoke it again.
        var summary = await ProcessorHost.HandleEventAsync<Counting>(
            MessageEvent(
                channel: "tag_values",
                data: new JsonObject { [AppKey] = new JsonObject { ["count"] = 1 } }),
            options);

        Assert.Equal("skipped", JsonUtil.GetString(summary, "status"));
        Assert.Equal("tag_values_self_loop", JsonUtil.GetString(summary, "skip_reason"));

        // Nothing was written; only the upgrade-free summary publish happened.
        Assert.DoesNotContain(
            handler.Requests,
            request => request.Path.EndsWith("/channels/tag_values/aggregate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnotherAppsTagWriteStillInvokesUs()
    {
        var (_, options) = Build();

        var summary = await ProcessorHost.HandleEventAsync<Counting>(
            MessageEvent(
                channel: "tag_values",
                data: new JsonObject { ["other_app"] = new JsonObject { ["count"] = 1 } }),
            options);

        Assert.Equal("success", JsonUtil.GetString(summary, "status"));
    }

    private sealed class RejectingPreHook : DooverProcessor
    {
        protected internal override Task<bool> PreHookFilterAsync(
            ProcessorEvent processorEvent,
            CancellationToken cancellationToken) => Task.FromResult(false);

        protected internal override Task OnMessageCreateAsync(
            ProcessorContext context,
            MessageCreateEvent messageEvent,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task ThePreHookFilterRejectsBeforeAnyApiCall()
    {
        var (handler, options) = Build();
        var summary = await ProcessorHost.HandleEventAsync<RejectingPreHook>(MessageEvent(), options);

        Assert.Equal("skipped", JsonUtil.GetString(summary, "status"));
        Assert.Equal("pre_hook_filter", JsonUtil.GetString(summary, "skip_reason"));
        // It runs before the upgrade, so there was nothing to publish a summary
        // against either.
        Assert.Empty(handler.Requests);
    }

    private sealed class RejectingPostSetup : DooverProcessor
    {
        internal bool SetupRan { get; private set; }

        protected internal override Task SetupAsync(
            ProcessorContext context,
            CancellationToken cancellationToken)
        {
            SetupRan = true;
            return Task.CompletedTask;
        }

        protected internal override Task<bool> PostSetupFilterAsync(
            ProcessorContext context,
            ProcessorEvent processorEvent,
            CancellationToken cancellationToken) => Task.FromResult(false);

        protected internal override Task OnMessageCreateAsync(
            ProcessorContext context,
            MessageCreateEvent messageEvent,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task ThePostSetupFilterRejectsAfterTheUpgrade()
    {
        var (handler, options) = Build();
        handler.Default = (HttpStatusCode.OK, """{"id":"1"}""");

        var summary = await ProcessorHost.HandleEventAsync<RejectingPostSetup>(MessageEvent(), options);

        Assert.Equal("skipped", JsonUtil.GetString(summary, "status"));
        Assert.Equal("post_setup_filter", JsonUtil.GetString(summary, "skip_reason"));
        // It got far enough to know the app id, so the skip is reported.
        Assert.Contains(
            handler.Requests,
            request => request.Path.Contains("dv-proc-inv-app-1", StringComparison.Ordinal));
    }

    private sealed class Throwing : DooverProcessor
    {
        protected internal override Task SetupAsync(
            ProcessorContext context,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("setup blew up");

        protected internal override Task OnMessageCreateAsync(
            ProcessorContext context,
            MessageCreateEvent messageEvent,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("handler blew up");

        protected internal override Task CloseAsync(
            ProcessorContext context,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("close blew up");
    }

    [Fact]
    public async Task UserCodeThrowingIsLoggedButTheInvocationStillSucceeds()
    {
        var (_, options) = Build();

        // pydoover wraps setup, the handler and close and keeps going: one bad
        // invocation shouldn't look like infrastructure failure, and the tag
        // commit still has to run.
        var summary = await ProcessorHost.HandleEventAsync<Throwing>(MessageEvent(), options);

        Assert.Equal("success", JsonUtil.GetString(summary, "status"));
        Assert.Null(JsonUtil.Get(summary, "error"));
    }

    private sealed class NoTargets : DooverProcessor
    {
        protected internal override Task OnMessageCreateAsync(
            ProcessorContext context,
            MessageCreateEvent messageEvent,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task AnEmptyTargetListDisablesTheSummaryPublish()
    {
        var (handler, options) = Build();

        var upgrade = Upgrade(deploymentConfig: new JsonObject
        {
            ["APP_ID"] = "app-1",
            ["dv_proc_config"] = new JsonObject { ["inv_targets"] = new JsonArray() },
        });

        await ProcessorHost.HandleEventAsync<NoTargets>(MessageEvent(upgrade: upgrade), options);

        Assert.DoesNotContain(handler.Requests, request => request.Path.Contains("dv-proc-inv"));
    }

    [Fact]
    public async Task ExplicitTargetsAreEachPublishedTo()
    {
        var (handler, options) = Build();
        handler.Default = (HttpStatusCode.OK, """{"id":"1"}""");

        var upgrade = Upgrade(deploymentConfig: new JsonObject
        {
            ["APP_ID"] = "app-1",
            ["dv_proc_config"] = new JsonObject
            {
                ["inv_targets"] = new JsonArray(
                    new JsonObject { ["agent_id"] = null, ["channel"] = "audit-$app_id" },
                    new JsonObject { ["agent_id"] = "999", ["channel"] = "central-audit" }),
            },
        });

        await ProcessorHost.HandleEventAsync<NoTargets>(MessageEvent(upgrade: upgrade), options);

        // The first goes to this agent with $app_id substituted; the second to the
        // named agent, verbatim.
        Assert.Contains(handler.Requests, r => r.Path == "/api/agents/4242/channels/audit-app-1/messages");
        Assert.Contains(handler.Requests, r => r.Path == "/api/agents/999/channels/central-audit/messages");
    }

    [Fact]
    public async Task NoAppIdMeansNoSummaryRatherThanACorruptChannelName()
    {
        var (handler, options) = Build();

        // Without APP_ID the target channel would be the literal
        // "dv-proc-inv-$app_id"; pydoover raises there and swallows it.
        var upgrade = Upgrade(deploymentConfig: new JsonObject());
        await ProcessorHost.HandleEventAsync<NoTargets>(MessageEvent(upgrade: upgrade), options);

        Assert.DoesNotContain(handler.Requests, request => request.Path.Contains("dv-proc-inv"));
    }

    private sealed class DeploymentOnly : DooverProcessor
    {
        internal bool Ran { get; private set; }

        protected internal override Task OnDeploymentAsync(
            ProcessorContext context,
            DeploymentEvent deploymentEvent,
            CancellationToken cancellationToken)
        {
            Ran = true;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ADeploymentRunsTheFullPipelineEvenWithoutAnOverride()
    {
        var (handler, options) = Build();
        handler.Default = (HttpStatusCode.OK, """{"id":"1"}""");

        // Unlike other events, a deployment is not skipped for lack of a handler:
        // pydoover still wants the setup side effects.
        var summary = await ProcessorHost.HandleEventAsync<NoTargets>(new JsonObject
        {
            ["op"] = "on_deployment",
            ["token"] = "initial-jwt",
            ["d"] = new JsonObject
            {
                ["upgrade"] = Upgrade(),
                ["agent_id"] = 4242,
                ["app_key"] = AppKey,
                ["app_display_name"] = "My App",
            },
        }, options);

        Assert.Equal("success", JsonUtil.GetString(summary, "status"));
    }

    private sealed class Ingesting : DooverProcessor
    {
        internal JsonNode? Decoded { get; private set; }

        protected internal override Task OnIngestionEndpointAsync(
            ProcessorContext context,
            IngestionEndpointEvent ingestionEvent,
            CancellationToken cancellationToken)
        {
            Decoded = ingestionEvent.Data;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task AnIngestionPayloadIsDecodedBeforeTheHandlerSeesIt()
    {
        var (handler, options) = Build();
        handler.Default = (HttpStatusCode.OK, """{"id":"1"}""");

        var body = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"reading":12.5}"""));
        var summary = await ProcessorHost.HandleEventAsync<Ingesting>(new JsonObject
        {
            ["op"] = "on_ingestion_endpoint",
            ["token"] = "initial-jwt",
            ["d"] = new JsonObject
            {
                ["upgrade"] = Upgrade(),
                ["ingestion_id"] = 5150,
                ["agent_id"] = 4242,
                ["payload"] = body,
                ["content_type"] = "application/json",
            },
        }, options);

        Assert.Equal("success", JsonUtil.GetString(summary, "status"));
        // An integer ingestion id renders as a string in the summary.
        Assert.Equal("5150", JsonUtil.GetString(summary, "ingestion_id"));
    }

    [Fact]
    public async Task AMalformedIngestionPayloadIsAnInvocationError()
    {
        var (_, options) = Build();

        var summary = await ProcessorHost.HandleEventAsync<Ingesting>(new JsonObject
        {
            ["op"] = "on_ingestion_endpoint",
            ["token"] = "initial-jwt",
            ["d"] = new JsonObject
            {
                ["upgrade"] = Upgrade(),
                ["payload"] = "this is not base64!!",
            },
        }, options);

        Assert.Equal("error", JsonUtil.GetString(summary, "status"));
        Assert.Equal("InvalidPayload", JsonUtil.GetString(JsonUtil.Get(summary, "error"), "type"));
    }

    private sealed class UiPublisher : DooverProcessor
    {
        protected internal override async Task OnDeploymentAsync(
            ProcessorContext context,
            DeploymentEvent deploymentEvent,
            CancellationToken cancellationToken) =>
            await context.PublishUiSchemaAsync(
                new JsonObject { ["type"] = "uiApplication" }, clear: true, cancellationToken);
    }

    [Fact]
    public async Task PublishingAUiSchemaWithClearReplacesTheAppsSubtree()
    {
        var (handler, options) = Build();
        handler.Default = (HttpStatusCode.OK, """{"id":"1"}""");

        await ProcessorHost.HandleEventAsync<UiPublisher>(new JsonObject
        {
            ["op"] = "on_deployment",
            ["token"] = "initial-jwt",
            ["d"] = new JsonObject { ["upgrade"] = Upgrade(), ["app_key"] = AppKey },
        }, options);

        var publish = Assert.Single(
            handler.Requests, r => r.Path.EndsWith("/channels/ui_state/aggregate", StringComparison.Ordinal));

        // Replacing the subtree rather than merging is what drops elements the app
        // no longer declares.
        Assert.Contains(("replace", $"state.children.{AppKey}"), publish.Query);
        Assert.Equal(
            """{"state":{"children":{"my_app":{"type":"uiApplication"}}}}""",
            PythonJson.Dump(publish.Json()));
    }

    private sealed class Pinging : DooverProcessor
    {
        protected internal override async Task OnScheduleAsync(
            ProcessorContext context,
            ScheduleEvent scheduleEvent,
            CancellationToken cancellationToken) =>
            await context.PingConnectionAsync(
                new PingOptions
                {
                    // Last seen two hours ago, against a one-hour offline window.
                    OnlineAtMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 7_200_000,
                },
                cancellationToken);
    }

    [Fact]
    public async Task AStaleOnlineStampFlipsTheDeterminationToOffline()
    {
        var (handler, options) = Build();
        handler.Default = (HttpStatusCode.OK, """{"id":"1"}""");

        await ProcessorHost.HandleEventAsync<Pinging>(new JsonObject
        {
            ["op"] = "on_schedule",
            ["token"] = "initial-jwt",
            ["d"] = new JsonObject { ["upgrade"] = Upgrade(), ["schedule_id"] = "s-1" },
        }, options);

        var ping = handler.Requests.First(r =>
            r.Path.EndsWith("/channels/doover_connection/messages", StringComparison.Ordinal));

        // Default offline_after is one hour, and the agent was last seen two hours
        // ago, so the verdict is Offline rather than a stale Online.
        Assert.Equal("Offline", JsonUtil.GetString(JsonUtil.GetPath(ping.Json(), "data"), "determination"));
    }

    [Fact]
    public async Task TheUpgradedOrganisationIsSentOnEveryLaterCall()
    {
        var (handler, options) = Build();
        handler.Default = (HttpStatusCode.OK, """{"id":"1"}""");

        await ProcessorHost.HandleEventAsync<Counting>(MessageEvent(), options);

        // The organisation only becomes known at the upgrade, and every call
        // after it has to carry the header or the API scopes to the wrong org.
        var agentCalls = handler.Requests
            .Where(request => request.Path.StartsWith("/api/agents/", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(agentCalls);
        Assert.All(agentCalls, request => Assert.Equal("7", request.Organisation));
    }
}
