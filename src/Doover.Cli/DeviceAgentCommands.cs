using System.Text.Json.Nodes;
using Doover;
using Doover.Docker;
using Doover.Utils;

namespace Doover.Cli;

/// <summary>
/// <c>doover device_agent &lt;command&gt;</c> — the device-agent half of
/// pydoover's CLI.
/// </summary>
internal static class DeviceAgentCommands
{
    internal static IReadOnlyList<string> Names =>
    [
        "test_comms", "get_is_dda_available", "get_is_dda_online", "get_has_dda_been_online",
        "list_channels", "fetch_channel_aggregate", "update_channel_aggregate", "create_message",
        "send_oneshot_message", "fetch_message", "list_messages", "update_message",
        "fetch_turn_token", "listen_channel",
    ];

    internal static async Task<JsonNode?> RunAsync(
        string uri,
        string appKey,
        string command,
        CommandLine args,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        using var raw = DeviceAgentClient.Connect(uri);
        var client = raw.WithAppId(appKey);

        // A channel may live on another agent; the option is accepted on every
        // channel-scoped command, as it is on the wire.
        //
        // Resolve the ref where the channel name is read, before the command
        // calls RejectUnknownOptions() — reading --agent-id after that check
        // would have it reported as an unknown option.
        ChannelRef Channel(string name) =>
            args.GetUInt64("agent_id") is { } agentId
                ? ChannelRef.OnAgent(name, agentId)
                : ChannelRef.Own(name);

        Qos Qos() => args.GetInt64("qos") == 0 ? Doover.Qos.AtMostOnce : Doover.Qos.Standard;

        switch (command)
        {
            case "test_comms":
            {
                var message = args.Positionals.Count > 0
                    ? args.Positional(0, "message")
                    : "Hello from the doover CLI";
                args.RejectUnknownOptions();
                return JsonValue.Create(await client.TestCommsAsync(message, cancellationToken));
            }

            case "get_is_dda_available":
            case "get_is_dda_online":
            case "get_has_dda_been_online":
            {
                args.RejectUnknownOptions();
                // The flags are only meaningful after a request, so make one.
                await client.TestCommsAsync("cli status probe", cancellationToken);
                return JsonValue.Create(command switch
                {
                    "get_is_dda_available" => client.Status.IsAvailable,
                    "get_is_dda_online" => client.Status.IsOnline,
                    _ => client.Status.HasBeenOnline,
                });
            }

            case "list_channels":
            {
                var options = new ListChannelsOptions
                {
                    IncludeAggregate = args.HasFlag("include_aggregate"),
                    AgentId = args.GetUInt64("agent_id"),
                };
                args.RejectUnknownOptions();

                var listing = await client.ListChannelsAsync(options, cancellationToken);
                return new JsonObject
                {
                    ["from_cloud"] = listing.FromCloud,
                    ["channels"] = new JsonArray(listing.Channels.Select(channel => (JsonNode?)
                        new JsonObject
                        {
                            ["name"] = channel.Name,
                            ["aggregate"] = JsonUtil.Clone(channel.Aggregate),
                            ["agent_id"] = channel.AgentId,
                        }).ToArray()),
                };
            }

            case "fetch_channel_aggregate":
            {
                var channel = Channel(args.Positional(0, "channel name"));
                args.RejectUnknownOptions();
                var aggregate = await client.FetchChannelAggregateAsync(channel, cancellationToken);
                return aggregate?.ToJson();
            }

            case "update_channel_aggregate":
            {
                var channel = Channel(args.Positional(0, "channel name"));
                var data = args.PositionalJson(1, "aggregate payload");
                var options = new AggregateOptions
                {
                    ReplaceData = args.HasFlag("replace_data"),
                    ClearAttachments = args.HasFlag("clear_attachments"),
                    SaveLog = args.HasFlag("save_log"),
                    MaxAgeSecs = args.GetSingle("max_age_secs") ?? 0f,
                    SuppressResponse = args.HasFlag("suppress_response"),
                    Qos = Qos(),
                };

                foreach (var key in args.GetStringList("replace_keys") ?? [])
                {
                    options.ReplaceKeys.Add(key);
                }

                var quiet = args.HasFlag("no_print");
                args.RejectUnknownOptions();

                if (quiet)
                {
                    await client.UpdateChannelAggregateAsync(
                        channel, data, options, cancellationToken);
                    return null;
                }

                var updated = await client.UpdateChannelAggregateReturningAsync(
                    channel, data, options, cancellationToken);
                return updated?.ToJson();
            }

            case "create_message":
            {
                var channel = Channel(args.Positional(0, "channel name"));
                var data = args.PositionalJson(1, "message payload");
                var options = new MessageWriteOptions
                {
                    TimestampMs = args.GetTimestampMs("timestamp"),
                    Qos = Qos(),
                };
                args.RejectUnknownOptions();

                var messageId = await client.CreateMessageAsync(
                    channel, data, options, cancellationToken);
                return JsonValue.Create(messageId);
            }

            case "send_oneshot_message":
            {
                var channel = Channel(args.Positional(0, "channel name"));
                var data = args.PositionalJson(1, "message payload");
                var options = new MessageWriteOptions
                {
                    TimestampMs = args.GetTimestampMs("timestamp"),
                    Qos = Qos(),
                };
                args.RejectUnknownOptions();

                await client.SendOneShotMessageAsync(channel, data, options, cancellationToken);
                return JsonValue.Create(true);
            }

            case "fetch_message":
            {
                var channel = Channel(args.Positional(0, "channel name"));
                var messageId = ulong.Parse(args.Positional(1, "message id"));
                args.RejectUnknownOptions();

                var message = await client.FetchMessageAsync(channel, messageId, cancellationToken);
                return MessageJson(message);
            }

            case "list_messages":
            {
                var channel = Channel(args.Positional(0, "channel name"));
                // The bounds are snowflake ids on the wire. `--before`/`--after`
                // take a time (unix milliseconds or ISO-8601, as pydoover's
                // datetime-typed arguments did) and are converted; pass a
                // snowflake straight through with `--before-id`/`--after-id`.
                var options = new ListMessagesOptions
                {
                    Before = args.GetTimestampMs("before") is { } before
                        ? Snowflake.GenerateAt(before)
                        : args.GetUInt64("before_id"),
                    After = args.GetTimestampMs("after") is { } after
                        ? Snowflake.GenerateAt(after)
                        : args.GetUInt64("after_id"),
                    Limit = (uint?)args.GetInt64("limit"),
                };

                foreach (var field in args.GetStringList("field_names") ?? [])
                {
                    options.FieldNames.Add(field);
                }

                args.RejectUnknownOptions();

                var messages = await client.ListMessagesAsync(channel, options, cancellationToken);
                return new JsonArray(messages.Select(m => (JsonNode?)MessageJson(m)).ToArray());
            }

            case "update_message":
            {
                var channel = Channel(args.Positional(0, "channel name"));
                var messageId = ulong.Parse(args.Positional(1, "message id"));
                var data = args.PositionalJson(2, "message payload");
                var options = new UpdateMessageOptions
                {
                    ReplaceData = args.HasFlag("replace_data"),
                    ClearAttachments = args.HasFlag("clear_attachments"),
                    Qos = Qos(),
                };
                args.RejectUnknownOptions();

                var updated = await client.UpdateMessageAsync(
                    channel, messageId, data, options, cancellationToken);
                return MessageJson(updated);
            }

            case "fetch_turn_token":
            {
                var cameraName = args.Positional(0, "camera name");
                args.RejectUnknownOptions();

                var credential = await client.FetchTurnTokenAsync(cameraName, cancellationToken);
                return new JsonObject
                {
                    ["username"] = credential.Username,
                    ["credential"] = credential.Credential,
                    ["ttl"] = credential.Ttl,
                    ["expires_at"] = credential.ExpiresAt,
                    ["uris"] = new JsonArray(credential.Uris.Select(u => (JsonNode?)u).ToArray()),
                };
            }

            case "listen_channel":
            {
                var channel = Channel(args.Positional(0, "channel name"));
                var limit = args.GetInt64("limit");
                args.RejectUnknownOptions();

                // Streams until interrupted (or the event limit is reached),
                // printing one JSON object per event — pydoover's behaviour.
                var seen = 0L;
                await foreach (var channelEvent in
                               client.SubscribeEventsAsync(channel, null, cancellationToken))
                {
                    stdout.WriteLine(PythonJson.Dump(new JsonObject
                    {
                        ["event_name"] = channelEvent.EventName,
                        ["channel"] = channelEvent.Channel,
                        ["payload"] = JsonUtil.Clone(channelEvent.Payload),
                    }));

                    if (limit is { } max && ++seen >= max)
                    {
                        break;
                    }
                }

                return null;
            }

            default:
                throw new CommandLineException(
                    $"unknown device_agent command '{command}'. Available: {string.Join(", ", Names)}");
        }
    }

    private static JsonObject MessageJson(ChannelMessage message) => new()
    {
        ["message_id"] = message.MessageId,
        ["author_id"] = message.AuthorId,
        ["channel_name"] = message.ChannelName,
        ["data"] = JsonUtil.Clone(message.Data),
    };
}
