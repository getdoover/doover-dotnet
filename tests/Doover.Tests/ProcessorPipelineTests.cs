using System.Text.Json.Nodes;
using Doover.Processor;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The invocation pipeline's shape: event unwrapping, decoding, the skip
/// reasons, and the invocation-summary body.
/// <para>
/// The pipeline's later stages talk to the data API, so these tests cover what
/// happens before the token upgrade — which is where every skip decision and the
/// whole summary format live.
/// </para>
/// </summary>
public class ProcessorPipelineTests
{
    private sealed class NoHandlers : DooverProcessor;

    private sealed class MessageHandler : DooverProcessor
    {
        internal List<string> Seen { get; } = [];

        protected internal override Task OnMessageCreateAsync(
            ProcessorContext context,
            MessageCreateEvent messageEvent,
            CancellationToken cancellationToken)
        {
            Seen.Add(messageEvent.Channel.Name);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void SnsRecordsUnwrapToTheInnerInvocation()
    {
        var inner = new JsonObject { ["op"] = "on_schedule", ["token"] = "t", ["d"] = new JsonObject() };
        var rawEvent = new JsonObject
        {
            ["Records"] = new JsonArray(new JsonObject
            {
                ["EventSource"] = "aws:sns",
                ["EventSubscriptionArn"] = "arn:aws:sns:ap-southeast-2:1:topic:uuid",
                ["Sns"] = new JsonObject { ["Message"] = PythonJson.Dump(inner) },
            }),
        };

        var (data, subscriptionId) = ProcessorHost.UnwrapEvent(rawEvent);

        Assert.Equal(PythonJson.Dump(inner), PythonJson.Dump(data));
        Assert.Equal("arn:aws:sns:ap-southeast-2:1:topic:uuid", subscriptionId);
    }

    [Fact]
    public void RawEventsPassThrough()
    {
        var rawEvent = new JsonObject
        {
            ["op"] = "on_schedule",
            ["token"] = "t",
            ["d"] = new JsonObject { ["schedule_id"] = "s-1" },
        };

        var (data, subscriptionId) = ProcessorHost.UnwrapEvent(rawEvent);

        Assert.Equal(PythonJson.Dump(rawEvent), PythonJson.Dump(data));
        Assert.Null(subscriptionId);
    }

    [Fact]
    public void AnUnknownRecordSourceIsRejected()
    {
        var rawEvent = new JsonObject
        {
            ["Records"] = new JsonArray(new JsonObject { ["EventSource"] = "aws:s3" }),
        };

        Assert.Throws<DooverException>(() => ProcessorHost.UnwrapEvent(rawEvent));
    }

    [Fact]
    public async Task AnUnknownOpIsSkippedAsNoHandler()
    {
        var summary = await ProcessorHost.HandleEventAsync<NoHandlers>(new JsonObject
        {
            ["op"] = "on_something_else",
            ["token"] = "t",
            ["d"] = new JsonObject(),
        });

        Assert.Equal("skipped", JsonUtil.GetString(summary, "status"));
        Assert.Equal("no_handler", JsonUtil.GetString(summary, "skip_reason"));
        Assert.Equal("on_something_else", JsonUtil.GetString(summary, "event_type"));
    }

    /// <summary>
    /// An event the processor did not override is skipped <em>before</em> the
    /// token upgrade, which is why this test needs no API at all. pydoover
    /// compares method identity to reach the same conclusion at the same point;
    /// doover-rs, lacking reflection over overrides, has to upgrade the token
    /// first and skip afterwards.
    /// </summary>
    [Fact]
    public async Task AnEventWithNoOverriddenHandlerIsSkippedBeforeAnyApiCall()
    {
        var summary = await ProcessorHost.HandleEventAsync<NoHandlers>(new JsonObject
        {
            ["op"] = "on_message_create",
            ["token"] = "t",
            ["d"] = new JsonObject
            {
                ["message"] = new JsonObject
                {
                    ["id"] = 1,
                    ["author_id"] = 2,
                    ["channel"] = new JsonObject { ["agent_id"] = 3, ["name"] = "some_channel" },
                    ["data"] = new JsonObject(),
                },
            },
        });

        Assert.Equal("skipped", JsonUtil.GetString(summary, "status"));
        Assert.Equal("no_handler", JsonUtil.GetString(summary, "skip_reason"));
    }

    [Fact]
    public async Task AMissingTokenIsAnInvocationError()
    {
        var summary = await ProcessorHost.HandleEventAsync<MessageHandler>(new JsonObject
        {
            ["op"] = "on_message_create",
            ["d"] = new JsonObject(),
        });

        Assert.Equal("error", JsonUtil.GetString(summary, "status"));
        Assert.Equal("RuntimeError", JsonUtil.GetString(JsonUtil.Get(summary, "error"), "type"));
    }

    [Fact]
    public async Task TheSummaryCarriesPydooversFieldsAndOrder()
    {
        var summary = await ProcessorHost.HandleEventAsync<NoHandlers>(
            new JsonObject { ["op"] = "on_unknown", ["token"] = "t" },
            new ProcessorOptions
            {
                Lambda = new LambdaMeta
                {
                    RequestId = "req-1",
                    FunctionName = "fn",
                    FunctionVersion = "$LATEST",
                },
            });

        Assert.Equal(
            [
                "app_key", "app_id", "agent_id", "event_type", "subscription_id", "schedule_id",
                "ingestion_id", "started_at", "duration_ms", "status", "skip_reason", "error",
                "requestId", "function_name", "function_version",
            ],
            ((JsonObject)summary).Select(p => p.Key).ToArray());

        // The one camelCase key is pydoover's, not a slip.
        Assert.Equal("req-1", JsonUtil.GetString(summary, "requestId"));
        Assert.Equal("fn", JsonUtil.GetString(summary, "function_name"));
    }

    [Fact]
    public void IngestionPayloadsAreBase64DecodedThenParsed()
    {
        var processor = new NoHandlers();
        var encoded = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("""{"reading": 12.5}"""));

        var parsed = processor.ParseIngestionPayload(encoded);

        Assert.Equal(12.5, JsonUtil.AsDouble(JsonUtil.Get(parsed, "reading")));
        Assert.Throws<InvalidPayloadException>(() => processor.ParseIngestionPayload("not base64!"));
    }

    [Fact]
    public void ProcConfigDefaultsMatchPydoover()
    {
        var config = ProcConfig.FromJson(null);

        Assert.Equal("INFO", config.LogLevel);
        var target = Assert.Single(config.InvocationTargets);
        Assert.Null(target.AgentId);
        Assert.Equal("dv-proc-inv-$app_id", target.Channel);
        Assert.False(config.LiveLogs);
    }

    [Fact]
    public void AnEmptyTargetListDisablesSummaries()
    {
        var config = ProcConfig.FromJson(new JsonObject { ["inv_targets"] = new JsonArray() });
        Assert.Empty(config.InvocationTargets);
    }

    [Fact]
    public void ATargetsAgentIdCoercesFromAString()
    {
        var config = ProcConfig.FromJson(new JsonObject
        {
            ["inv_targets"] = new JsonArray(new JsonObject
            {
                ["agent_id"] = "12345678901234567",
                ["channel"] = "audit",
            }),
            ["log_level"] = "DEBUG",
        });

        var target = Assert.Single(config.InvocationTargets);
        Assert.Equal(12345678901234567ul, target.AgentId);
        Assert.Equal("audit", target.Channel);
        Assert.Equal("DEBUG", config.LogLevel);
    }
}
