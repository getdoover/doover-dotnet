using System.Text.Json;
using System.Text.Json.Nodes;
using Amazon.Lambda.Core;
using Amazon.Lambda.RuntimeSupport;
using Amazon.Lambda.Serialization.SystemTextJson;
using Doover.Processor;
using Doover.Utils;
using Microsoft.Extensions.Logging;

namespace Doover.Lambda;

/// <summary>
/// The AWS Lambda bootstrap for a Doover processor — the port of pydoover
/// <c>pydoover/processor/handler.py</c>'s entry point.
/// <para>
/// This is the only piece of the processor runtime that depends on AWS, which is
/// why it ships as its own package: a processor's logic, and
/// <see cref="ProcessorHost.HandleEventAsync{TProcessor}"/>, stay testable
/// without pulling the Lambda runtime in.
/// </para>
/// <code>
/// // Program.cs of a processor
/// await LambdaProcessorHost.RunAsync&lt;MyProcessor&gt;();
/// </code>
/// <para>
/// Python needs a module-level event-loop hack to survive Lambda recycling its
/// environment; .NET's runtime owns its own scheduling, so none of that is
/// needed. The <see cref="HttpClient"/> — and with it the connection pool — is
/// shared across warm invocations; processor state is fresh per invocation.
/// </para>
/// <para>
/// Publish for the <c>provided.al2023</c> runtime:
/// </para>
/// <code>
/// dotnet publish -c Release -r linux-arm64 --self-contained false \
///   -p:PublishReadyToRun=true
/// </code>
/// </summary>
public static class LambdaProcessorHost
{
    /// <summary>
    /// The <see cref="HttpClient"/> shared across warm Lambda invocations.
    /// <para>
    /// A Lambda container handles many invocations, and a fresh client per
    /// invocation would mean a fresh TLS handshake to data.doover.com every time.
    /// </para>
    /// </summary>
    private static readonly HttpClient SharedHttp = new();

    /// <summary>Run a processor as a Lambda function. Call it from <c>Main</c>.</summary>
    public static async Task RunAsync<TProcessor>()
        where TProcessor : DooverProcessor, new()
    {
        // Lambda gives every invocation a fresh CloudWatch log stream, so the
        // library's console logging is exactly what you want here.
        if (ReferenceEquals(
                DooverLog.Factory,
                Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance))
        {
            DooverLog.Factory = new ConsoleLoggerFactory();
        }

        using var bootstrap = LambdaBootstrapBuilder
            .Create<JsonElement, string>(
                (payload, context) => HandleAsync<TProcessor>(payload, context),
                new DefaultLambdaJsonSerializer())
            .Build();

        await bootstrap.RunAsync();
    }

    /// <summary>
    /// One invocation: hand the raw event to the shared pipeline and return the
    /// invocation-summary body as its result, which is what pydoover's handler
    /// returns too.
    /// </summary>
    private static async Task<string> HandleAsync<TProcessor>(
        JsonElement payload,
        ILambdaContext context)
        where TProcessor : DooverProcessor, new()
    {
        var options = new ProcessorOptions
        {
            HttpClient = SharedHttp,
            Lambda = new LambdaMeta
            {
                RequestId = NonEmpty(context.AwsRequestId),
                FunctionName = NonEmpty(context.FunctionName),
                FunctionVersion = NonEmpty(context.FunctionVersion),
            },
        };

        var summary = await ProcessorHost.HandleEventAsync<TProcessor>(
            JsonNode.Parse(payload.GetRawText()), options);
        return PythonJson.Dump(summary);
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
