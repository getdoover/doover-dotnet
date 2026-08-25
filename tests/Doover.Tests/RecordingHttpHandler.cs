using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>One request the client made, as the far end saw it.</summary>
internal sealed record RecordedHttpRequest(
    HttpMethod Method,
    Uri Uri,
    string? Authorization,
    string? Organisation,
    string? ContentEncoding,
    byte[]? Body)
{
    /// <summary>The path, without the query string.</summary>
    internal string Path => Uri.AbsolutePath;

    /// <summary>The query as an ordered list, so repeated keys stay visible.</summary>
    internal IReadOnlyList<(string Key, string Value)> Query =>
        Uri.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair =>
            {
                var at = pair.IndexOf('=');
                return at < 0
                    ? (WebUtility.UrlDecode(pair), string.Empty)
                    : (WebUtility.UrlDecode(pair[..at]), WebUtility.UrlDecode(pair[(at + 1)..]));
            })
            .ToList();

    /// <summary>The request body as JSON, decompressing it first when gzipped.</summary>
    internal JsonNode? Json()
    {
        if (Body is null)
        {
            return null;
        }

        var bytes = Body;
        if (ContentEncoding == "gzip")
        {
            using var input = new MemoryStream(Body);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            gzip.CopyTo(output);
            bytes = output.ToArray();
        }

        return JsonUtil.Parse(Encoding.UTF8.GetString(bytes));
    }
}

/// <summary>
/// A scripted <see cref="HttpMessageHandler"/> standing in for data.doover.com.
/// <para>
/// The cloud client's behaviour lives entirely in how it builds a request and
/// reads a response — query encoding, gzip, auth headers, retry, status mapping —
/// so intercepting at the handler is both simpler than a real server and a
/// sharper assertion: the test sees the exact bytes and headers that would have
/// gone out.
/// </para>
/// </summary>
internal sealed class RecordingHttpHandler : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<RecordedHttpRequest> _requests = [];
    private readonly Queue<(HttpStatusCode Status, string Body)> _scripted = new();

    /// <summary>The response used once the scripted queue is empty.</summary>
    internal (HttpStatusCode Status, string Body) Default { get; set; } =
        (HttpStatusCode.OK, "{}");

    /// <summary>Throw a transport error on the next this-many sends.</summary>
    internal int TransportFailures { get; set; }

    internal IReadOnlyList<RecordedHttpRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    internal RecordedHttpRequest Single()
    {
        var requests = Requests;
        Assert.Single(requests);
        return requests[0];
    }

    /// <summary>Queue one response; they are used in order before the default.</summary>
    internal RecordingHttpHandler Respond(HttpStatusCode status, string body = "{}")
    {
        lock (_gate)
        {
            _scripted.Enqueue((status, body));
        }

        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        byte[]? body = null;
        if (request.Content is { } content)
        {
            body = await content.ReadAsByteArrayAsync(cancellationToken);
        }

        lock (_gate)
        {
            _requests.Add(new RecordedHttpRequest(
                request.Method,
                request.RequestUri!,
                request.Headers.TryGetValues("Authorization", out var authorization)
                    ? authorization.FirstOrDefault()
                    : null,
                request.Headers.TryGetValues("X-Doover-Organisation", out var organisation)
                    ? organisation.FirstOrDefault()
                    : null,
                request.Content?.Headers.ContentEncoding.FirstOrDefault(),
                body));

            if (TransportFailures > 0)
            {
                TransportFailures--;
                throw new HttpRequestException("simulated connection reset");
            }

            var (status, responseBody) = _scripted.Count > 0 ? _scripted.Dequeue() : Default;
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
            };
        }
    }
}
