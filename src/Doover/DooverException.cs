using Grpc.Core;

namespace Doover;

/// <summary>
/// Base of the Doover error taxonomy, ported from pydoover's
/// <c>GRPCInterface.process_response</c> (docker) and
/// <c>pydoover/models/data/exceptions.py</c> (cloud HTTP): a
/// <c>ResponseHeader</c> with <c>success == false</c>, or an HTTP 4xx/5xx, maps
/// to <see cref="NotFoundException"/> (code 404) or <see cref="HttpException"/>;
/// transport and decoding failures get their own types.
/// </summary>
public class DooverException : Exception
{
    public DooverException(string message) : base(message) { }

    public DooverException(string message, Exception inner) : base(message, inner) { }

    /// <summary>
    /// A short pydoover-exception-style name for the invocation summary's
    /// <c>error.type</c> field (<c>{"type": ..., "message": ...}</c>). Python
    /// publishes <c>type(e).__name__</c>; these are the closest stable analogues.
    /// </summary>
    public virtual string TypeName => "RuntimeError";

    /// <summary>
    /// The pydoover-style type name for any exception, so the processor's
    /// invocation summary can label failures that did not originate here.
    /// </summary>
    public static string TypeNameOf(Exception e) =>
        e is DooverException d ? d.TypeName : e.GetType().Name;
}

/// <summary>gRPC transport failure (connect, TLS, name resolution).</summary>
public sealed class TransportException : DooverException
{
    public TransportException(string message, Exception? inner = null)
        : base($"gRPC transport error: {message}", inner!) { }

    public override string TypeName => "TransportError";
}

/// <summary>A non-OK gRPC status returned by a sidecar.</summary>
public sealed class StatusException : DooverException
{
    public StatusException(RpcException inner)
        : base($"gRPC status: {inner.Status.StatusCode} {inner.Status.Detail}", inner)
    {
        StatusCode = inner.Status.StatusCode;
    }

    public StatusCode StatusCode { get; }

    public override string TypeName => "StatusError";
}

/// <summary>
/// The agent (or cloud API) returned a 404 — the channel / message / aggregate /
/// subscription does not exist (pydoover <c>NotFoundError</c>).
/// </summary>
public sealed class NotFoundException : DooverException
{
    public NotFoundException(string message) : base($"not found: {message}") { }

    public override string TypeName => "NotFoundError";
}

/// <summary>
/// Any other <c>success:false</c> response header or non-2xx HTTP status
/// (pydoover <c>HTTPError</c> / <c>BadRequestError</c> / <c>UnauthorizedError</c>
/// / <c>ForbiddenError</c> — the status code disambiguates).
/// </summary>
public sealed class HttpException : DooverException
{
    public HttpException(int code, string message) : base($"agent error {code}: {message}")
    {
        Code = code;
        ResponseMessage = message;
    }

    public int Code { get; }

    public string ResponseMessage { get; }

    public override string TypeName => "HTTPError";
}

/// <summary>
/// HTTP transport failure talking to the cloud data API (DNS, TLS, connect,
/// decode) — the analogue of <c>aiohttp.ClientError</c>.
/// </summary>
public sealed class RequestException : DooverException
{
    public RequestException(string message, Exception? inner = null)
        : base($"HTTP request error: {message}", inner!) { }

    public override string TypeName => "RequestError";
}

/// <summary>A payload could not be encoded or decoded as JSON.</summary>
public sealed class DooverJsonException : DooverException
{
    public DooverJsonException(string message, Exception? inner = null)
        : base($"JSON error: {message}", inner!) { }

    public override string TypeName => "JSONError";
}

/// <summary>
/// A payload rejected before it reached the wire — pydoover's
/// <c>validate_payload</c> and the eager notification checks.
/// </summary>
public sealed class InvalidPayloadException : DooverException
{
    public InvalidPayloadException(string message) : base($"invalid payload: {message}") { }

    public override string TypeName => "InvalidPayload";
}
