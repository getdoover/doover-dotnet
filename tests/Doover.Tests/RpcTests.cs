using System.Text.Json.Nodes;
using Doover.Rpc;
using Doover.Testing;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The <c>dv-rpc</c> protocol: the exact request payloads pydoover builds, the
/// command-expiry rules, and the handler/response round trip over a mock
/// backend.
/// </summary>
public class RpcTests
{
    [Fact]
    public void TheCallRequestShapeMatchesPydoover()
    {
        var payload = new CallOptions().RequestPayload("get_di", new JsonObject { ["pin"] = 1 });

        Assert.Equal(
            """{"type":"rpc","method":"get_di","request":{"pin":1},"status":{"code":"sent"},"response":{}}""",
            PythonJson.Dump(payload));
    }

    [Fact]
    public void AuditMetadataKeyOrderMatchesPydoover()
    {
        var options = CallOptions.On("ui_cmds");
        options.AppKey = "pump_app";
        options.Actor = new JsonObject { ["id"] = 7, ["name"] = "Jarrod", ["email"] = "j@example.com" };
        options.Reason = "manual override";
        options.OldValue = JsonValue.Create(false);
        options.ExpiresAfter = TimeSpan.FromSeconds(90);
        options.RetryOf = "123456789";

        var payload = options.RequestPayload("pump", new JsonObject { ["on"] = true });

        Assert.Equal(
            [
                "type", "method", "request", "status", "response", "app_key", "actor", "reason",
                "old_value", "expires_after", "retry_of",
            ],
            payload.Select(p => p.Key).ToArray());

        // pydoover puts `expires_after` on the wire in milliseconds.
        Assert.Equal(90_000, JsonUtil.AsLong(JsonUtil.Get(payload, "expires_after")));
        Assert.Equal("123456789", JsonUtil.GetString(payload, "retry_of"));
    }

    [Fact]
    public void AnUnsetOldValueIsOmittedButAnExplicitNullIsSent()
    {
        // pydoover's NOT_GIVEN sentinel: None is a meaningful value, so only an
        // unset old_value drops the key.
        var bare = new CallOptions().RequestPayload("m", null);
        Assert.False(bare.ContainsKey("old_value"));

        var explicitNull = new CallOptions { OldValue = null };
        var payload = explicitNull.RequestPayload("m", null);
        Assert.True(payload.ContainsKey("old_value"));
        Assert.Null(payload["old_value"]);
    }

    [Fact]
    public void ExpiryIsTheMessageTimestampPlusTheLifetime()
    {
        // A snowflake minted ten minutes ago with a 60 s lifetime is expired; the
        // same id with an hour's lifetime is not.
        var tenMinutesAgo = Snowflake.GenerateAt(
            (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 600_000,
            SnowflakeType.Message);

        Assert.True(RpcProtocol.CommandIsExpired(
            tenMinutesAgo, new JsonObject { ["expires_after"] = 60_000 }));
        Assert.False(RpcProtocol.CommandIsExpired(
            tenMinutesAgo, new JsonObject { ["expires_after"] = 3_600_000 }));

        // No expires_after at all: never expires.
        Assert.False(RpcProtocol.CommandIsExpired(tenMinutesAgo, new JsonObject()));
        Assert.Null(RpcProtocol.CommandExpiresAt(tenMinutesAgo, new JsonObject()));

        Assert.Equal(
            (long)Snowflake.UnixMillisFrom(tenMinutesAgo) + 60_000,
            RpcProtocol.CommandExpiresAt(tenMinutesAgo, new JsonObject { ["expires_after"] = 60_000 }));
    }

    [Fact]
    public async Task AHandlerRepliesOnTheRequestMessage()
    {
        var backend = new MockChannelBackend { HasPersistentConnection = true };
        var rpc = new RpcManager(backend, "my_app");
        rpc.Register(RpcProtocol.RpcChannel, "double", (_, request) =>
            Task.FromResult<JsonNode?>(new JsonObject
            {
                ["result"] = JsonUtil.AsLong(JsonUtil.Get(request, "value"))!.Value * 2,
            }));

        await rpc.HandleEventAsync(Request(7, "double", new JsonObject { ["value"] = 21 }));

        var update = Assert.Single(backend.MessageUpdates);
        Assert.Equal(RpcProtocol.RpcChannel, update.Channel);
        Assert.Equal(7ul, update.MessageId);
        Assert.Equal(
            """{"status":{"code":"success","message":null},"response":{"result":42}}""",
            PythonJson.Dump(update.Data));
    }

    [Fact]
    public async Task AThrowingHandlerRepliesWithATypedError()
    {
        var backend = new MockChannelBackend { HasPersistentConnection = true };
        var rpc = new RpcManager(backend, "my_app");
        rpc.Register(RpcProtocol.RpcChannel, "boom", (_, _) =>
            throw new RpcFaultException("INTERNAL_ERROR", "boom"));

        await rpc.HandleEventAsync(Request(9, "boom", new JsonObject()));

        var update = Assert.Single(backend.MessageUpdates);
        Assert.Equal(
            """{"status":{"code":"error","message":{"code":"INTERNAL_ERROR","message":"boom"}},"response":{}}""",
            PythonJson.Dump(update.Data));
    }

    [Fact]
    public async Task ARequestStampedForAnotherAppIsIgnored()
    {
        var backend = new MockChannelBackend { HasPersistentConnection = true };
        var rpc = new RpcManager(backend, "my_app");
        var called = false;
        rpc.Register(null, "ping", (_, _) =>
        {
            called = true;
            return Task.FromResult<JsonNode?>(new JsonObject());
        });

        var request = Request(1, "ping", new JsonObject());
        ((JsonObject)request.MessageData!)["app_key"] = "someone_else";
        await rpc.HandleEventAsync(request);

        Assert.False(called);
        Assert.Empty(backend.MessageUpdates);
    }

    [Fact]
    public async Task AnExpiredCommandIsDroppedWithoutAReply()
    {
        var backend = new MockChannelBackend { HasPersistentConnection = true };
        var rpc = new RpcManager(backend, "my_app");
        var called = false;
        rpc.Register(null, "stale", (_, _) =>
        {
            called = true;
            return Task.FromResult<JsonNode?>(new JsonObject());
        });

        // A message minted ten minutes ago with a one-minute lifetime.
        var messageId = Snowflake.GenerateAt(
            (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 600_000,
            SnowflakeType.Message);
        var request = Request(messageId, "stale", new JsonObject());
        ((JsonObject)request.MessageData!)["expires_after"] = 60_000;

        await rpc.HandleEventAsync(request);

        Assert.False(called);
        Assert.Empty(backend.MessageUpdates);
    }

    [Fact]
    public async Task AOneShotRequestIsHandledButNotRepliedTo()
    {
        var backend = new MockChannelBackend { HasPersistentConnection = true };
        var rpc = new RpcManager(backend, "my_app");
        var called = false;
        rpc.Register(null, "fire", (context, _) =>
        {
            called = true;
            Assert.Null(context.MessageId);
            return Task.FromResult<JsonNode?>(new JsonObject());
        });

        var payload = new JsonObject
        {
            ["id"] = 5,
            ["data"] = new JsonObject
            {
                ["type"] = "rpc",
                ["method"] = "fire",
                ["request"] = new JsonObject(),
            },
        };
        await rpc.HandleEventAsync(
            new ChannelEvent(EventNames.OneShotMessage, RpcProtocol.RpcChannel, payload));

        Assert.True(called);
        Assert.Empty(backend.MessageUpdates);
    }

    [Fact]
    public static async Task FireAndForgetKeepsPydooversFieldOrder()
    {
        var backend = new MockChannelBackend();
        await RpcManager.FireAndForgetAsync(
            backend, RpcProtocol.RpcChannel, "go", new JsonObject { ["x"] = 1 });

        var message = Assert.Single(backend.Messages);

        // pydoover's fire_and_forget puts `request` before `method`, unlike call.
        Assert.Equal(
            ["type", "request", "method", "status", "response"],
            ((JsonObject)message.Data!).Select(p => p.Key).ToArray());
    }

    private static ChannelEvent Request(ulong messageId, string method, JsonNode? request) =>
        new(
            EventNames.MessageCreate,
            RpcProtocol.RpcChannel,
            new JsonObject
            {
                ["id"] = messageId,
                ["data"] = new JsonObject
                {
                    ["type"] = "rpc",
                    ["method"] = method,
                    ["request"] = request,
                    ["status"] = new JsonObject { ["code"] = "sent" },
                    ["response"] = new JsonObject(),
                },
            });
}
