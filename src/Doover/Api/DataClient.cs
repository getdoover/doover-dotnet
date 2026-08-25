using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Doover.Models;
using Doover.Tags;
using Doover.Utils;
using Microsoft.Extensions.Logging;

namespace Doover.Api;

/// <summary>
/// A channel as returned by <c>GET /agents/{agent_id}/channels/{name}</c>
/// (pydoover <c>models/data/channel.py::Channel</c>), keeping the raw payload
/// for fields not modelled here.
/// </summary>
public sealed record CloudChannel(
    string Name,
    ulong OwnerId,
    bool IsPrivate,
    JsonNode? AggregateData,
    JsonNode? Raw)
{
    internal static CloudChannel FromJson(JsonNode? raw)
    {
        var name = JsonUtil.GetString(raw, "name")
            ?? throw new InvalidPayloadException("channel missing name");
        var aggregateData = JsonUtil.GetPath(raw, "aggregate", "data");
        return new CloudChannel(
            name,
            JsonUtil.AsId(JsonUtil.Get(raw, "owner_id")) ?? 0,
            JsonUtil.AsBool(JsonUtil.Get(raw, "is_private")) ?? false,
            JsonUtil.Clone(aggregateData),
            JsonUtil.Clone(raw));
    }
}

/// <summary>Pagination/filter query for <see cref="DataClient.ListMessagesAsync"/>.</summary>
public sealed class ListMessagesQuery
{
    /// <summary>Snowflake ID upper bound (exclusive).</summary>
    public ulong? Before { get; set; }

    /// <summary>Snowflake ID lower bound (exclusive).</summary>
    public ulong? After { get; set; }

    public uint? Limit { get; set; }

    /// <summary>Repeated <c>field_name=</c> filters.</summary>
    public IList<string> FieldNames { get; } = new List<string>();
}

/// <summary>
/// Arguments for <see cref="DataClient.PingConnectionAtAsync"/> (pydoover
/// <c>ProcessorDataClient.ping_connection_at</c>).
/// </summary>
public sealed class PingConnectionArgs
{
    /// <summary>Milliseconds since epoch the agent was last known online.</summary>
    public required ulong OnlineAtMs { get; init; }

    public ConnectionStatus ConnectionStatus { get; init; } = ConnectionStatus.PeriodicUnknown;

    public ConnectionDetermination Determination { get; init; } = ConnectionDetermination.Online;

    /// <summary>Defaults to now.</summary>
    public ulong? PingAtMs { get; init; }

    public string? UserAgent { get; init; }

    /// <summary>
    /// Divergence: pydoover looks the public IP up via checkip.amazonaws.com
    /// when unset; this client sends <c>null</c> instead rather than making an
    /// unrelated outbound call from a Lambda.
    /// </summary>
    public string? IpAddress { get; init; }

    public ulong? AgentId { get; init; }
}

/// <summary>
/// An async HTTP client for the Doover cloud data API.
/// <para>
/// It ports the processor-facing subset of pydoover's <c>AsyncDataClient</c>
/// (<c>pydoover/api/data/_async.py</c>) plus the <c>ProcessorDataClient</c>
/// overrides (<c>pydoover/processor/data_client.py</c>): channels, aggregates,
/// messages, the processor token-upgrade endpoints, connection pings, and
/// notifications. Faithfully reproduced behaviours:
/// </para>
/// <list type="bullet">
/// <item>endpoint paths and verbs, query encoding (bools lowercased, lists
/// repeated, unset values filtered — <c>BaseClient._build_query</c>);</item>
/// <item><c>Authorization: Bearer &lt;token&gt;</c> plus an optional
/// <c>X-Doover-Organisation</c>;</item>
/// <item>gzip <em>request</em> compression for JSON bodies ≥ 50 bytes
/// (<c>pydoover/api/_compress.py</c>), on by default;</item>
/// <item>retry with exponential backoff on 5xx and transport errors;</item>
/// <item>error mapping: 404 → <see cref="NotFoundException"/>, other non-2xx →
/// <see cref="HttpException"/>;</item>
/// <item>the anti-recursion invoking-channel guard
/// (<c>_check_invoking_channel</c>): while handling a
/// <c>MessageCreate</c>/<c>AggregateUpdate</c> invocation, writes to the
/// triggering channel are refused unless it is <c>tag_values</c> scoped to this
/// app's key.</item>
/// </list>
/// <para>
/// Cheap to share, and the underlying <see cref="HttpClient"/> pools
/// connections — reuse one across warm Lambda invocations.
/// </para>
/// </summary>
public sealed class DataClient : IChannelBackend, IDisposable
{
    /// <summary>pydoover <c>DEFAULT_DATA_ENDPOINT</c>.</summary>
    public const string DefaultDataEndpoint = "https://data.doover.com/api";

    /// <summary>Environment variable that overrides the base URL.</summary>
    public const string DataEndpointVariable = "DOOVER_DATA_ENDPOINT";

    /// <summary>pydoover <c>MIN_COMPRESS_SIZE</c> — JSON bodies below this are sent plain.</summary>
    private const int MinCompressSize = 50;

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly ILogger _logger;
    private readonly object _gate = new();

    private ulong? _agentId;
    private string? _organisationId;
    private string? _appKey;

    /// <summary>
    /// For message-create / aggregate-update invocations: the channel that
    /// triggered this invocation, so we don't publish back to it and recurse
    /// (pydoover <c>_invoking_channel_name</c>).
    /// </summary>
    private string? _invokingChannel;

    public DataClient(string? baseUrl = null, HttpClient? http = null, ILogger? logger = null)
    {
        baseUrl ??= Environment.GetEnvironmentVariable(DataEndpointVariable) is { Length: > 0 } fromEnv
            ? fromEnv
            : DefaultDataEndpoint;
        BaseUrl = baseUrl.TrimEnd('/');
        _ownsHttp = http is null;
        _http = http ?? new HttpClient();
        _logger = logger ?? DooverLog.For<DataClient>();
    }

    public string BaseUrl { get; }

    public BearerAuth Auth { get; } = new();

    /// <summary>Attempts per request (pydoover default 3).</summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>Base backoff delay (pydoover default 1 s; doubled per attempt).</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>gzip-compress JSON request bodies ≥ 50 bytes (pydoover default on).</summary>
    public bool Compress { get; set; } = true;

    public string? Token
    {
        get => Auth.Token;
        set => Auth.Token = value;
    }

    public ulong? AgentId
    {
        get
        {
            lock (_gate)
            {
                return _agentId;
            }
        }

        set
        {
            lock (_gate)
            {
                _agentId = value;
            }
        }
    }

    /// <summary>Sets the <c>X-Doover-Organisation</c> header for subsequent requests.</summary>
    public string? OrganisationId
    {
        get
        {
            lock (_gate)
            {
                return _organisationId;
            }
        }

        set
        {
            lock (_gate)
            {
                _organisationId = value;
            }
        }
    }

    public string? AppKey
    {
        get
        {
            lock (_gate)
            {
                return _appKey;
            }
        }

        set
        {
            lock (_gate)
            {
                _appKey = value;
            }
        }
    }

    /// <summary>Arm the anti-recursion guard for this invocation's trigger channel.</summary>
    public string? InvokingChannel
    {
        get
        {
            lock (_gate)
            {
                return _invokingChannel;
            }
        }

        set
        {
            lock (_gate)
            {
                _invokingChannel = value;
            }
        }
    }

    public bool HasPersistentConnection => false;

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    private ulong ResolveAgentId(ulong? agentId) =>
        agentId ?? AgentId
        ?? throw new DooverException(
            "agent_id must be provided either as a method argument or set on the client");

    /// <summary>pydoover <c>ProcessorDataClient._check_invoking_channel</c>.</summary>
    private void CheckInvokingChannel(string channel, JsonNode? data)
    {
        string? invoking;
        string? appKey;
        lock (_gate)
        {
            invoking = _invokingChannel;
            appKey = _appKey;
        }

        if (invoking != channel)
        {
            return;
        }

        if (channel != TagsRuntime.TagChannelName)
        {
            throw new DooverException("Cannot publish to the invoking channel.");
        }

        var outsideScope = data is JsonObject obj && obj.Any(entry => entry.Key != appKey);
        if (outsideScope)
        {
            throw new DooverException(
                "Cannot publish to tag_values outside the scope of this app without explicit enable.");
        }
    }

    // -- Core request -------------------------------------------------------

    /// <summary>
    /// One HTTP round trip with retries; <c>null</c> for an empty response body.
    /// Query pairs are appended as-is (repeat a key for a list parameter).
    /// </summary>
    private async Task<JsonNode?> RequestAsync(
        HttpMethod method,
        string path,
        JsonNode? body,
        IReadOnlyList<(string Key, string Value)> query,
        CancellationToken cancellationToken)
    {
        var url = BaseUrl + path + BuildQuery(query);

        // Compress the JSON body once, not per retry, like pydoover.
        byte[]? payload = null;
        var gzipped = false;
        if (body is not null)
        {
            payload = Encoding.UTF8.GetBytes(JsonUtil.Serialize(body));
            if (Compress && payload.Length >= MinCompressSize)
            {
                payload = GzipEncode(payload);
                gzipped = true;
            }
        }

        Exception? lastError = null;
        for (var attempt = 0; attempt < MaxRetries; attempt++)
        {
            using var request = new HttpRequestMessage(method, url);
            if (Auth.Authorization is { } authorization)
            {
                request.Headers.TryAddWithoutValidation("Authorization", authorization);
            }

            if (OrganisationId is { } organisation)
            {
                request.Headers.TryAddWithoutValidation("X-Doover-Organisation", organisation);
            }

            if (payload is not null)
            {
                request.Content = new ByteArrayContent(payload);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                if (gzipped)
                {
                    request.Content.Headers.ContentEncoding.Add("gzip");
                }
            }

            try
            {
                using var response = await _http.SendAsync(request, cancellationToken);
                var status = (int)response.StatusCode;

                if (status >= 500)
                {
                    var text = await response.Content.ReadAsStringAsync(cancellationToken);
                    _logger.LogInformation(
                        "server error {Status} on {Method} {Url}: {Body} attempt={Attempt}/{Max}",
                        status,
                        method,
                        url,
                        Truncate(text),
                        attempt + 1,
                        MaxRetries);
                    lastError = MapStatus(status, text);
                }
                else if (status >= 400)
                {
                    var text = await response.Content.ReadAsStringAsync(cancellationToken);
                    throw MapStatus(status, text);
                }
                else
                {
                    var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                    return bytes.Length == 0 ? null : JsonUtil.Parse(Encoding.UTF8.GetString(bytes));
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException
                                      && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation(
                    "client error on {Method} {Url}: {Error} attempt={Attempt}/{Max}",
                    method,
                    url,
                    e.Message,
                    attempt + 1,
                    MaxRetries);
                lastError = new RequestException(e.Message, e);
            }

            if (attempt + 1 < MaxRetries)
            {
                var delay = RetryDelay * Math.Pow(2, attempt);
                _logger.LogInformation("retrying {Method} {Url} in {Delay}...", method, url, delay);
                await Task.Delay(delay, cancellationToken);
            }
        }

        throw lastError ?? new DooverException($"request to {url} failed");
    }

    /// <summary>
    /// pydoover <c>_build_query</c>: bools render as <c>"true"</c>/<c>"false"</c>
    /// and a repeated key is a list parameter.
    /// </summary>
    private static string BuildQuery(IReadOnlyList<(string Key, string Value)> query)
    {
        if (query.Count == 0)
        {
            return string.Empty;
        }

        return "?" + string.Join(
            '&',
            query.Select(pair =>
                $"{WebUtility.UrlEncode(pair.Key)}={WebUtility.UrlEncode(pair.Value)}"));
    }

    private static byte[] GzipEncode(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(raw, 0, raw.Length);
        }

        return output.ToArray();
    }

    /// <summary>pydoover <c>_raise_for_status</c>.</summary>
    private static DooverException MapStatus(int status, string text) =>
        status == 404 ? new NotFoundException(text) : new HttpException(status, text);

    private static string Truncate(string text) =>
        text.Length <= 200 ? text : text[..200];

    private static string BoolParam(bool value) => value ? "true" : "false";

    // -- Channels -----------------------------------------------------------

    /// <summary><c>GET /agents/{agent_id}/channels/{name}</c>.</summary>
    public async Task<CloudChannel> FetchChannelAsync(
        string channelName,
        bool includeAggregate = true,
        ulong? agentId = null,
        CancellationToken cancellationToken = default)
    {
        var id = ResolveAgentId(agentId);
        var raw = await RequestAsync(
            HttpMethod.Get,
            $"/agents/{id}/channels/{channelName}",
            body: null,
            [("include_aggregate", BoolParam(includeAggregate))],
            cancellationToken)
            ?? throw new InvalidPayloadException("empty channel response");
        return CloudChannel.FromJson(raw);
    }

    // -- Aggregates ---------------------------------------------------------

    /// <summary>
    /// <c>GET /agents/{agent_id}/channels/{name}/aggregate</c> — the full
    /// aggregate payload (<c>{"data": …, "attachments": …, "last_updated": …}</c>).
    /// </summary>
    public async Task<JsonNode> FetchChannelAggregateRawAsync(
        string channelName,
        ulong? agentId = null,
        CancellationToken cancellationToken = default)
    {
        var id = ResolveAgentId(agentId);
        return await RequestAsync(
            HttpMethod.Get,
            $"/agents/{id}/channels/{channelName}/aggregate",
            body: null,
            [],
            cancellationToken)
            ?? throw new InvalidPayloadException("empty aggregate response");
    }

    /// <summary>
    /// <c>PATCH</c>/<c>PUT /agents/{agent_id}/channels/{name}/aggregate</c>.
    /// <para>
    /// <c>SaveLog</c> becomes <c>?log_update=true</c>, <c>ReplaceKeys</c> becomes
    /// repeated <c>?replace=&lt;key&gt;</c>, <c>SuppressResponse</c> becomes
    /// <c>?suppress_response=true</c> (and a <c>null</c> return, since the server
    /// sends no aggregate back), and <c>ReplaceData</c> selects <c>PUT</c>.
    /// <c>MaxAgeSecs</c> has no HTTP analogue — writes are immediate.
    /// </para>
    /// </summary>
    public async Task<JsonNode?> UpdateChannelAggregateHttpAsync(
        string channelName,
        JsonNode? data,
        AggregateOptions options,
        ulong? agentId = null,
        CancellationToken cancellationToken = default)
    {
        CheckInvokingChannel(channelName, data);
        var id = ResolveAgentId(agentId);
        var method = options.ReplaceData ? HttpMethod.Put : HttpMethod.Patch;

        // pydoover filters falsy params out entirely.
        var query = new List<(string, string)>();
        if (options.SuppressResponse)
        {
            query.Add(("suppress_response", BoolParam(true)));
        }

        if (options.ClearAttachments)
        {
            query.Add(("clear_attachments", BoolParam(true)));
        }

        if (options.SaveLog)
        {
            query.Add(("log_update", BoolParam(true)));
        }

        foreach (var key in options.ReplaceKeys)
        {
            query.Add(("replace", key));
        }

        var result = await RequestAsync(
            method,
            $"/agents/{id}/channels/{channelName}/aggregate",
            data,
            query,
            cancellationToken);

        // pydoover returns None on the suppressed path without inspecting the
        // body — the server sends no aggregate to parse.
        return options.SuppressResponse ? null : result;
    }

    // -- Messages -----------------------------------------------------------

    /// <summary>
    /// <c>POST /agents/{agent_id}/channels/{name}/messages</c> — returns the
    /// created message payload.
    /// </summary>
    public async Task<JsonNode> CreateMessageHttpAsync(
        string channelName,
        JsonNode? data,
        ulong? timestampMs = null,
        ulong? agentId = null,
        CancellationToken cancellationToken = default)
    {
        CheckInvokingChannel(channelName, data);
        var id = ResolveAgentId(agentId);

        var payload = new JsonObject { ["data"] = JsonUtil.Clone(data) };
        if (timestampMs is { } timestamp)
        {
            payload["ts"] = timestamp;
        }

        return await RequestAsync(
            HttpMethod.Post,
            $"/agents/{id}/channels/{channelName}/messages",
            payload,
            [],
            cancellationToken)
            ?? throw new InvalidPayloadException("empty create_message response");
    }

    /// <summary><c>GET /agents/{agent_id}/channels/{name}/messages/{id}</c>.</summary>
    public async Task<JsonNode> FetchMessageAsync(
        string channelName,
        ulong messageId,
        ulong? agentId = null,
        CancellationToken cancellationToken = default)
    {
        var id = ResolveAgentId(agentId);
        return await RequestAsync(
            HttpMethod.Get,
            $"/agents/{id}/channels/{channelName}/messages/{messageId}",
            body: null,
            [],
            cancellationToken)
            ?? throw new InvalidPayloadException("empty message response");
    }

    /// <summary><c>GET /agents/{agent_id}/channels/{name}/messages</c>.</summary>
    public async Task<IReadOnlyList<JsonNode?>> ListMessagesAsync(
        string channelName,
        ListMessagesQuery? query = null,
        ulong? agentId = null,
        CancellationToken cancellationToken = default)
    {
        query ??= new ListMessagesQuery();
        var id = ResolveAgentId(agentId);

        var parameters = new List<(string, string)>();
        if (query.Before is { } before)
        {
            parameters.Add(("before", before.ToString(CultureInfo.InvariantCulture)));
        }

        if (query.After is { } after)
        {
            parameters.Add(("after", after.ToString(CultureInfo.InvariantCulture)));
        }

        if (query.Limit is { } limit)
        {
            parameters.Add(("limit", limit.ToString(CultureInfo.InvariantCulture)));
        }

        foreach (var name in query.FieldNames)
        {
            parameters.Add(("field_name", name));
        }

        var data = await RequestAsync(
            HttpMethod.Get,
            $"/agents/{id}/channels/{channelName}/messages",
            body: null,
            parameters,
            cancellationToken);

        return data switch
        {
            null => [],
            JsonArray array => array.ToList(),
            _ => throw new InvalidPayloadException(
                $"expected message list, got: {PythonJson.Dump(data)}"),
        };
    }

    /// <summary><c>PATCH</c>/<c>PUT /agents/{agent_id}/channels/{name}/messages/{id}</c>.</summary>
    public Task<JsonNode?> UpdateMessageHttpAsync(
        string channelName,
        ulong messageId,
        JsonNode? data,
        UpdateMessageOptions options,
        ulong? agentId = null,
        CancellationToken cancellationToken = default)
    {
        var id = ResolveAgentId(agentId);
        var method = options.ReplaceData ? HttpMethod.Put : HttpMethod.Patch;
        var query = new List<(string, string)>();
        if (options.ClearAttachments)
        {
            query.Add(("clear_attachments", BoolParam(true)));
        }

        return RequestAsync(
            method,
            $"/agents/{id}/channels/{channelName}/messages/{messageId}",
            new JsonObject { ["data"] = JsonUtil.Clone(data) },
            query,
            cancellationToken);
    }

    // -- Processor token upgrade --------------------------------------------

    /// <summary>
    /// <c>GET /processors/subscriptions/{subscription_id}</c> — trade the initial
    /// event JWT for the full processor token plus seeded channels.
    /// </summary>
    public async Task<SubscriptionInfo> FetchSubscriptionInfoAsync(
        string subscriptionId,
        CancellationToken cancellationToken = default)
    {
        var data = await RequestAsync(
            HttpMethod.Get,
            $"/processors/subscriptions/{subscriptionId}",
            body: null,
            [],
            cancellationToken)
            ?? throw new InvalidPayloadException("empty subscription info");
        return SubscriptionInfo.FromJson(data);
    }

    /// <summary><c>GET /processors/schedules/{schedule_id}</c>.</summary>
    public async Task<SubscriptionInfo> FetchScheduleInfoAsync(
        string scheduleId,
        CancellationToken cancellationToken = default)
    {
        var data = await RequestAsync(
            HttpMethod.Get,
            $"/processors/schedules/{scheduleId}",
            body: null,
            [],
            cancellationToken)
            ?? throw new InvalidPayloadException("empty schedule info");
        return SubscriptionInfo.FromJson(data);
    }

    // -- Connection ---------------------------------------------------------

    /// <summary>
    /// Publish a connection ping: a <c>doover_connection</c> message
    /// <em>and</em> an aggregate write with the same payload (pydoover
    /// <c>ProcessorDataClient.ping_connection_at</c>).
    /// </summary>
    public async Task PingConnectionAtAsync(
        PingConnectionArgs args,
        CancellationToken cancellationToken = default)
    {
        var pingAt = args.PingAtMs ?? (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var payload = new JsonObject
        {
            ["status"] = new JsonObject
            {
                ["status"] = args.ConnectionStatus.Wire(),
                ["last_online"] = args.OnlineAtMs,
                ["last_ping"] = pingAt,
                ["user_agent"] = args.UserAgent ?? "doover-dotnet-processor",
                ["ip"] = args.IpAddress,
            },
            ["determination"] = args.Determination.Wire(),
        };

        await CreateMessageHttpAsync(
            "doover_connection", payload, null, args.AgentId, cancellationToken);
        await UpdateChannelAggregateHttpAsync(
            "doover_connection", payload, new AggregateOptions(), args.AgentId, cancellationToken);
    }

    /// <summary>
    /// Write a connection config (<c>{"config": …}</c>) as a
    /// <c>doover_connection</c> message plus aggregate (pydoover
    /// <c>update_connection_config</c>).
    /// </summary>
    public async Task UpdateConnectionConfigAsync(
        JsonNode? config,
        ulong? agentId = null,
        CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject { ["config"] = JsonUtil.Clone(config) };
        await CreateMessageHttpAsync("doover_connection", payload, null, agentId, cancellationToken);
        await UpdateChannelAggregateHttpAsync(
            "doover_connection", payload, new AggregateOptions(), agentId, cancellationToken);
    }

    // -- Notifications ------------------------------------------------------

    /// <summary>
    /// Publish a notification to the agent's <c>notifications</c> channel; the
    /// cloud fans it out to matching subscriptions.
    /// </summary>
    public Task<JsonNode> SendNotificationAsync(
        Notification notification,
        ulong? agentId = null,
        CancellationToken cancellationToken = default)
    {
        // Validate before the write: the server replaces a payload it cannot
        // deserialise with one whose message is the raw JSON, so a bad payload
        // surfaces as an unreadable phone notification rather than an error.
        notification.Validate();
        return CreateMessageHttpAsync(
            Notification.Channel, notification.ToJson(), null, agentId, cancellationToken);
    }

    // -- IChannelBackend ----------------------------------------------------

    async Task<JsonNode?> IChannelBackend.FetchChannelDataAsync(
        string channel,
        CancellationToken cancellationToken)
    {
        try
        {
            var payload = await FetchChannelAggregateRawAsync(channel, null, cancellationToken);
            return JsonUtil.Clone(JsonUtil.Get(payload, "data"));
        }
        catch (NotFoundException)
        {
            return null;
        }
    }

    async Task IChannelBackend.UpdateChannelAggregateAsync(
        string channel,
        JsonNode? data,
        AggregateOptions options,
        CancellationToken cancellationToken)
    {
        // MaxAgeSecs has no meaning over HTTP (there is no local agent buffer).
        //
        // Suppress the echoed aggregate: this method discards it, so asking the
        // server to build and send it is pure waste. pydoover reaches the same
        // place from the other direction — `TagsManagerProcessor` passes
        // `suppress_response=True` explicitly on its one commit per invocation.
        var suppressed = new AggregateOptions
        {
            SaveLog = options.SaveLog,
            ReplaceData = options.ReplaceData,
            ClearAttachments = options.ClearAttachments,
            SuppressResponse = true,
        };

        foreach (var key in options.ReplaceKeys)
        {
            suppressed.ReplaceKeys.Add(key);
        }

        await UpdateChannelAggregateHttpAsync(channel, data, suppressed, null, cancellationToken);
    }

    async Task<ulong> IChannelBackend.CreateMessageAsync(
        string channel,
        JsonNode? data,
        CancellationToken cancellationToken)
    {
        var created = await CreateMessageHttpAsync(channel, data, null, null, cancellationToken);
        return JsonUtil.AsId(JsonUtil.Get(created, "id")) ?? 0;
    }

    async Task IChannelBackend.UpdateMessageAsync(
        string channel,
        ulong messageId,
        JsonNode? data,
        UpdateMessageOptions options,
        CancellationToken cancellationToken) =>
        await UpdateMessageHttpAsync(channel, messageId, data, options, null, cancellationToken);
}
