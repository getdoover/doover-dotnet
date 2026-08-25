using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Doover.Config;
using Doover.Rpc;
using Doover.Tags;
using Doover.Ui;
using Doover.Utils;
using Microsoft.Extensions.Logging;

namespace Doover.Docker;

/// <summary>
/// The entry point for an application binary — the C# equivalent of pydoover's
/// <c>run_app</c>.
/// <para>
/// It handles the built-in <c>export</c> subcommand (before touching the
/// network), otherwise connects to the device agent, loads the config, attaches
/// tags, builds and publishes the UI, and drives the app's loop until
/// SIGINT/SIGTERM.
/// </para>
/// <code>
/// await DooverHost.RunAsync&lt;MyApp&gt;(args);
/// </code>
/// </summary>
public static class DooverHost
{
    /// <summary>
    /// Run an application, handling <c>export</c> and resolving options from the
    /// environment and <paramref name="args"/>.
    /// <para>
    /// <c>export [path] [--app-name NAME]</c> writes the config and UI JSON
    /// schemas into <c>path</c> (default <c>./doover_config.json</c>,
    /// read-merge-write preserving other keys) without connecting to an agent.
    /// <c>NAME</c> defaults to the <c>APP_KEY</c> environment variable, then the
    /// entry assembly's name.
    /// </para>
    /// </summary>
    public static async Task<int> RunAsync<TApp>(
        string[]? args = null,
        CancellationToken cancellationToken = default)
        where TApp : IDooverApplication, new()
    {
        args ??= [];

        if (args.Length > 0 && args[0] == "export")
        {
            return RunExport<TApp>(args[1..]);
        }

        var options = RunOptions.FromEnvironment(args);
        ConfigureDefaultLogging(options.Debug);
        await RunAsync<TApp>(options, cancellationToken);
        return 0;
    }

    /// <summary>
    /// Connect and drive the app loop until cancellation, with explicit options.
    /// </summary>
    public static async Task RunAsync<TApp>(
        RunOptions options,
        CancellationToken cancellationToken = default)
        where TApp : IDooverApplication, new()
    {
        var logger = DooverLog.For(typeof(TApp).Name);

        // The healthcheck comes up first so the container's HEALTHCHECK has an
        // endpoint during startup — unhealthy until the first good loop.
        var health = new HealthState();
        await using var healthcheck = new HealthcheckServer(health, DooverLog.For<HealthcheckServer>());
        healthcheck.Start(options.HealthcheckPort);

        logger.LogInformation("connecting to device agent at {Uri}", options.DdaUri);
        using var rawClient = DeviceAgentClient.Connect(options.DdaUri, logger);
        await ConnectWithRetryAsync(rawClient, logger, cancellationToken);
        var client = rawClient.WithAppId(options.AppKey);

        await using var hub = new SubscriptionHub(client, DooverLog.For<SubscriptionHub>());

        // A bounded-but-generous queue: runner events are drained between loop
        // ticks, and an app that falls far enough behind to fill this has bigger
        // problems than a dropped event.
        var events = Channel.CreateUnbounded<RunnerEvent>(
            new UnboundedChannelOptions { SingleReader = true });

        var tagsRuntime = new TagsRuntime(client, options.AppKey, DooverLog.For<TagsRuntime>());
        var rpc = new RpcManager(
            client,
            options.AppKey.Length == 0 ? null : options.AppKey,
            DooverLog.For<RpcManager>());
        var uiRuntime = new UiRuntime(client, options.AppKey);

        var context = new DooverContext(
            client,
            hub,
            options.AppKey,
            tagsRuntime,
            rpc,
            uiRuntime,
            channelEvent => events.Writer.TryWrite(RunnerEvent.App(channelEvent)),
            logger);

        WireRpc(rpc, hub);

        await LoadConfigAsync(context, hub, options, events, logger, cancellationToken);

        var app = new TApp();
        var (configType, tagsType, uiType) = DeclaredTypesOf<TApp>();

        // A missing required key is a hard startup error naming the key
        // (pydoover raises the same from `_inject_deployment_config`).
        object typedConfig;
        try
        {
            typedConfig = ConfigReflection.Load(configType, context.Config.Root);
        }
        catch (Exception e)
        {
            logger.LogError("failed to load application config: {Error}", e.Message);
            throw;
        }

        // Tag plumbing: subscribe tag_values + dv-ui-sub and wait for their
        // initial sync (pydoover `TagsManagerDocker.setup`), then register the
        // app's declared live-mode tags.
        await tagsRuntime.SetupAsync(hub, cancellationToken);

        var tags = (TagsCollection)Activator.CreateInstance(tagsType)!;
        tags.Attach(tagsRuntime);
        tagsRuntime.SetLiveTags(
            tags.LiveTagNames.Select(name => KeyPath.Scoped(options.AppKey, name)));

        var ui = BuildUi(app, tagsType, uiType, tags);
        app.Bind(typedConfig, tags, ui);

        // UI command plumbing (pydoover `_setup`:
        // `ui_manager.subscribe("ui_cmds")` + `_set_interactions`).
        app.UiTree?.AssignPositions();
        uiRuntime.SetInteractions(app.UiTree?.InteractionNames() ?? []);
        WireUiCommands(uiRuntime, hub, events);

        try
        {
            await app.SetupAsync(context, cancellationToken);
        }
        catch (Exception e)
        {
            logger.LogError("error in setup function: {Error}", e.Message);
            logger.LogWarning("waiting {Wait} before restarting app", options.ErrorWait);
            await Task.Delay(options.ErrorWait, cancellationToken);
            throw;
        }

        // Publish the runtime-resolved UI schema (pydoover's double publish in
        // `_setup`, after the UI's own setup mutations).
        uiRuntime.SetInteractions(app.UiTree?.InteractionNames() ?? []);
        await PublishUiAsync(app, context, logger, cancellationToken);
        logger.LogInformation("setup complete; entering main loop");

        await RunLoopAsync(app, context, options, health, events, logger, cancellationToken);
    }

    private static async Task RunLoopAsync(
        IDooverApplication app,
        DooverContext context,
        RunOptions options,
        HealthState health,
        Channel<RunnerEvent> events,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var period = app.LoopTargetPeriod;
        using var ticker = new PeriodicTimer(period);

        while (true)
        {
            // Drain everything queued since the last tick, then run the loop
            // body — the app sees its callbacks between iterations, never
            // concurrently with `MainLoopAsync`.
            while (events.Reader.TryRead(out var runnerEvent))
            {
                await HandleRunnerEventAsync(app, context, runnerEvent, logger, cancellationToken);
            }

            try
            {
                if (!await ticker.WaitForNextTickAsync(cancellationToken))
                {
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                logger.LogInformation("stop signal received; exiting main loop");
                await SafeShutdownAsync(app, context, logger);
                return;
            }

            var started = Stopwatch.GetTimestamp();
            try
            {
                // pydoover runs main_loop + commit_tags in one try block: an
                // unhandled error from either marks the app unhealthy, waits, and
                // exits so the container restarts it.
                await app.MainLoopAsync(context, cancellationToken);
                await context.Tags.CommitTagsAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                logger.LogInformation("stop signal received; exiting main loop");
                await SafeShutdownAsync(app, context, logger);
                return;
            }
            catch (Exception e)
            {
                logger.LogError("error in loop function: {Error}", e.Message);
                logger.LogWarning("waiting {Wait} before restarting app", options.ErrorWait);
                health.SetHealthy(false);
                await Task.Delay(options.ErrorWait, CancellationToken.None);
                throw;
            }

            // Re-publish ui_state when the app mutated its UI this loop
            // (compare-and-publish; a no-op when nothing changed).
            await PublishUiAsync(app, context, logger, cancellationToken);
            health.SetHealthy(true);

            var elapsed = Stopwatch.GetElapsedTime(started);
            if (elapsed > period * 1.2)
            {
                logger.LogWarning(
                    "main loop took {Elapsed}, exceeding target period {Period}", elapsed, period);
            }
        }
    }

    private static async Task SafeShutdownAsync(
        IDooverApplication app,
        DooverContext context,
        ILogger logger)
    {
        try
        {
            await app.OnShutdownAsync(context, CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogError("error in shutdown handler: {Error}", e.Message);
        }
    }

    // -----------------------------------------------------------------------
    // Startup pieces
    // -----------------------------------------------------------------------

    /// <summary>
    /// Config bootstrap: a file path in development, the live
    /// <c>deployment_config</c> channel in production (kept subscribed so
    /// updates re-inject, pydoover <c>_run</c>).
    /// </summary>
    private static async Task LoadConfigAsync(
        DooverContext context,
        SubscriptionHub hub,
        RunOptions options,
        Channel<RunnerEvent> events,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (options.ConfigFilePath is { } path)
        {
            logger.LogInformation("loading config from {Path}", path);
            context.SetConfig(DeploymentConfig.FromFile(path));
            return;
        }

        if (options.AppKey.Length == 0)
        {
            return;
        }

        hub.Subscribe(
            DooverChannels.DeploymentConfig,
            EventSubscriptions.AggregateUpdate,
            channelEvent => events.Writer.TryWrite(RunnerEvent.ConfigUpdate(channelEvent)));

        await hub.WaitForChannelsSyncAsync(
            [DooverChannels.DeploymentConfig], TimeSpan.FromSeconds(5), cancellationToken);

        var aggregate = await hub.FetchChannelDataAsync(DooverChannels.DeploymentConfig, cancellationToken);
        if (aggregate is not null)
        {
            context.ApplyDeploymentConfig(aggregate);
        }
        else
        {
            logger.LogWarning("no initial deployment config available from the device agent");
        }
    }

    /// <summary>
    /// Route the RPC manager's channel subscriptions through the subscription
    /// hub: every channel the manager needs gets a hub subscription whose events
    /// are dispatched back into the manager.
    /// </summary>
    public static void WireRpc(RpcManager rpc, SubscriptionHub hub) =>
        rpc.SetSubscriber(channel => hub.Subscribe(
            channel,
            EventSubscriptions.MessageCreate
            | EventSubscriptions.MessageUpdate
            | EventSubscriptions.OneShotMessage,
            channelEvent => _ = Task.Run(
                () => rpc.HandleEventAsync(channelEvent), CancellationToken.None)));

    /// <summary>
    /// Subscribe the UI runtime to <c>ui_cmds</c> (pydoover
    /// <c>UICommandsManager.subscribe</c>): aggregate events refresh the cached
    /// values, message events that parse as commands are queued to the runner.
    /// </summary>
    private static void WireUiCommands(
        UiRuntime ui,
        SubscriptionHub hub,
        Channel<RunnerEvent> events) =>
        hub.Subscribe(
            DooverChannels.UiCmds,
            EventSubscriptions.MessageCreate
            | EventSubscriptions.OneShotMessage
            | EventSubscriptions.AggregateUpdate
            | EventSubscriptions.ChannelSync,
            channelEvent =>
            {
                if (ui.HandleEvent(channelEvent) is { } command)
                {
                    events.Writer.TryWrite(RunnerEvent.UiCommand(command));
                }
            });

    private static async Task HandleRunnerEventAsync(
        IDooverApplication app,
        DooverContext context,
        RunnerEvent runnerEvent,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        switch (runnerEvent.Kind)
        {
            case RunnerEventKind.ConfigUpdate:
            {
                if (runnerEvent.ChannelEvent?.AggregateData is not { } data)
                {
                    return;
                }

                context.ApplyDeploymentConfig(data);
                try
                {
                    var (configType, _, _) = DeclaredTypesOf(app.GetType());
                    app.RebindConfig(ConfigReflection.Load(configType, context.Config.Root));
                }
                catch (Exception e)
                {
                    logger.LogError("updated deployment config failed to load: {Error}", e.Message);
                    return;
                }

                try
                {
                    await app.OnConfigUpdateAsync(context, cancellationToken);
                }
                catch (Exception e)
                {
                    logger.LogError("error in config-update handler: {Error}", e.Message);
                }

                return;
            }

            case RunnerEventKind.UiCommand:
            {
                var command = runnerEvent.Command!;
                logger.LogDebug("ui command '{Name}' = {Value}", command.Name, PythonJson.Dump(command.Value));
                try
                {
                    await app.OnUiCommandAsync(context, command, cancellationToken);
                }
                catch (Exception e)
                {
                    logger.LogError(
                        "error in ui-command handler for '{Name}': {Error}", command.Name, e.Message);
                    try
                    {
                        await context.Ui.RespondErrorAsync(
                            command, "INTERNAL_ERROR", e.Message, cancellationToken);
                    }
                    catch (Exception responseError)
                    {
                        logger.LogError(
                            "failed to send ui command error: {Error}", responseError.Message);
                    }

                    return;
                }

                // pydoover's default Interaction.handler: write the value back
                // into ui_cmds (plus a log message), then mark the request
                // message successful.
                try
                {
                    await context.Ui.SetValueAsync(
                        command.Name, command.Value, logUpdate: true, cancellationToken);
                    await context.Ui.RespondSuccessAsync(command, cancellationToken);
                }
                catch (Exception e)
                {
                    logger.LogError(
                        "failed to write back ui command '{Name}': {Error}", command.Name, e.Message);
                }

                return;
            }

            default:
            {
                var channelEvent = runnerEvent.ChannelEvent!;
                try
                {
                    await app.OnChannelEventAsync(context, channelEvent, cancellationToken);
                }
                catch (Exception e)
                {
                    logger.LogError(
                        "error in {EventName} handler for channel '{Channel}': {Error}",
                        channelEvent.EventName,
                        channelEvent.Channel,
                        e.Message);
                }

                return;
            }
        }
    }

    /// <summary>
    /// Serialize the UI (config references resolved against the live deployment
    /// config) and publish it to <c>ui_state</c> when it changed. Apps without UI
    /// elements publish nothing. Publish errors are logged, not fatal — matching
    /// pydoover's tolerance of transient agent errors outside the loop body.
    /// </summary>
    private static async Task PublishUiAsync(
        IDooverApplication app,
        DooverContext context,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (app.UiTree is not { } ui)
        {
            return;
        }

        ui.AssignPositions();
        if (ui.Children.Count == 0)
        {
            return;
        }

        var schema = ui.ToSchema();
        var resolved = UiRuntime.ResolveConfigRefs(schema, context.Config.Root);
        try
        {
            if (await context.Ui.PublishSchemaAsync(resolved, cancellationToken))
            {
                logger.LogInformation("updated ui_state with runtime-generated schema");
            }
        }
        catch (Exception e)
        {
            logger.LogError("failed to publish ui_state schema: {Error}", e.Message);
        }
    }

    private static async Task ConnectWithRetryAsync(
        DeviceAgentClient client,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(300);
        var attempt = 0;
        while (true)
        {
            try
            {
                // One echo to confirm the service is actually answering.
                await client.TestCommsAsync("hello from doover-dotnet", cancellationToken);
                return;
            }
            catch (Exception e) when (e is DooverException)
            {
                logger.LogDebug("agent not answering yet: {Error}", e.Message);
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new DooverException("device agent did not become healthy within 300s");
            }

            attempt++;
            var backoff = TimeSpan.FromMilliseconds(200 * Math.Pow(2, Math.Min(attempt, 5)));
            await Task.Delay(backoff > TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : backoff,
                cancellationToken);
        }
    }

    // -----------------------------------------------------------------------
    // Export
    // -----------------------------------------------------------------------

    private static int RunExport<TApp>(string[] args)
        where TApp : IDooverApplication, new()
    {
        var path = "./doover_config.json";
        string? appName = null;

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--app-name" && i + 1 < args.Length)
            {
                appName = args[++i];
            }
            else if (!args[i].StartsWith("--", StringComparison.Ordinal))
            {
                path = args[i];
            }
        }

        appName ??= Environment.GetEnvironmentVariable("APP_KEY") is { Length: > 0 } key
            ? key
            : Assembly.GetEntryAssembly()?.GetName().Name ?? "app";

        var wroteUi = WriteExport<TApp>(path, appName);
        Console.WriteLine(
            $"wrote config_schema{(wroteUi ? " + ui_schema" : string.Empty)} for '{appName}' to {path}");
        return 0;
    }

    /// <summary>
    /// Write the app's config schema — and its UI schema, when the UI has
    /// elements — into a <c>doover_config.json</c> via the pydoover-compatible
    /// read-merge-write.
    /// <para>
    /// Config references in the UI schema stay unresolved
    /// (<c>$config.app()…</c>), exactly like pydoover's <c>UI.export()</c>.
    /// Returns whether a <c>ui_schema</c> was written.
    /// </para>
    /// </summary>
    public static bool WriteExport<TApp>(string path, string appName)
        where TApp : IDooverApplication, new()
    {
        var (configType, tagsType, uiType) = DeclaredTypesOf<TApp>();
        ConfigExport.WriteConfigSchema(path, appName, ConfigReflection.BuildSchema(configType).ToJson());

        // The tags are declaration-only here: detached handles read their
        // declared defaults, which is all a UI reference needs.
        var tags = (TagsCollection)Activator.CreateInstance(tagsType)!;
        var ui = BuildUi(new TApp(), tagsType, uiType, tags);
        ui.AssignPositions();
        if (ui.Children.Count == 0)
        {
            return false;
        }

        ConfigExport.WriteUiSchema(path, appName, ui.ToSchema());
        return true;
    }

    // -----------------------------------------------------------------------
    // Reflection helpers
    // -----------------------------------------------------------------------

    private static (Type Config, Type Tags, Type Ui) DeclaredTypesOf<TApp>() =>
        DeclaredTypesOf(typeof(TApp));

    private static (Type Config, Type Tags, Type Ui) DeclaredTypesOf(Type appType)
    {
        for (var type = appType; type is not null; type = type.BaseType)
        {
            if (type.IsGenericType
                && type.GetGenericTypeDefinition() == typeof(DooverApplication<,,>))
            {
                var arguments = type.GetGenericArguments();
                return (arguments[0], arguments[1], arguments[2]);
            }
        }

        throw new InvalidOperationException(
            $"{appType.Name} must derive from DooverApplication<TConfig, TTags, TUi>");
    }

    private static UiTree BuildUi(
        IDooverApplication app,
        Type tagsType,
        Type uiType,
        TagsCollection tags)
    {
        var build = app.GetType().GetMethod(
            "BuildUi",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.FlattenHierarchy,
            [tagsType])
            ?? throw new InvalidOperationException(
                $"{app.GetType().Name} has no BuildUi({tagsType.Name}) method");

        try
        {
            return (UiTree)build.Invoke(app, [tags])!;
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            throw e.InnerException;
        }
    }

    private static void ConfigureDefaultLogging(bool debug)
    {
        if (!ReferenceEquals(
                DooverLog.Factory,
                Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance))
        {
            // The host already installed its own logging; leave it alone.
            return;
        }

        DooverLog.Factory = new ConsoleLoggerFactory(debug ? LogLevel.Debug : LogLevel.Information);
    }
}

internal enum RunnerEventKind
{
    App,
    ConfigUpdate,
    UiCommand,
}

/// <summary>
/// An event routed into the run loop so it can be delivered to the app between
/// iterations.
/// </summary>
internal sealed class RunnerEvent
{
    private RunnerEvent(RunnerEventKind kind)
    {
        Kind = kind;
    }

    internal RunnerEventKind Kind { get; }

    internal ChannelEvent? ChannelEvent { get; private init; }

    internal UiCommand? Command { get; private init; }

    /// <summary>From a channel the app subscribed to.</summary>
    internal static RunnerEvent App(ChannelEvent channelEvent) =>
        new(RunnerEventKind.App) { ChannelEvent = channelEvent };

    /// <summary>From the runner's internal <c>deployment_config</c> subscription.</summary>
    internal static RunnerEvent ConfigUpdate(ChannelEvent channelEvent) =>
        new(RunnerEventKind.ConfigUpdate) { ChannelEvent = channelEvent };

    /// <summary>A user command for one of this app's UI interactions.</summary>
    internal static RunnerEvent UiCommand(UiCommand command) =>
        new(RunnerEventKind.UiCommand) { Command = command };
}
