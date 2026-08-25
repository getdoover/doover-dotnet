using Doover.Config;
using Doover.Tags;
using Doover.Ui;

namespace Doover.Docker;

/// <summary>
/// The untyped surface of an application, which is what
/// <see cref="DooverHost"/> drives. Applications derive from
/// <see cref="DooverApplication{TConfig, TTags, TUi}"/> rather than
/// implementing this directly.
/// </summary>
public interface IDooverApplication
{
    /// <summary>Loop period; pydoover's default is 1 s. Read once after setup.</summary>
    TimeSpan LoopTargetPeriod { get; }

    /// <summary>The app's UI, or <c>null</c> when it has none.</summary>
    UiTree? UiTree { get; }

    /// <summary>Runs once after the agent is healthy and the config is loaded.</summary>
    Task SetupAsync(DooverContext context, CancellationToken cancellationToken);

    /// <summary>Runs every <see cref="LoopTargetPeriod"/>.</summary>
    Task MainLoopAsync(DooverContext context, CancellationToken cancellationToken);

    /// <summary>A user issued a command on one of this app's UI interactions.</summary>
    Task OnUiCommandAsync(DooverContext context, UiCommand command, CancellationToken cancellationToken);

    /// <summary>An event arrived on a channel the app subscribed to.</summary>
    Task OnChannelEventAsync(DooverContext context, ChannelEvent channelEvent, CancellationToken cancellationToken);

    /// <summary>The deployment config changed and has been re-injected.</summary>
    Task OnConfigUpdateAsync(DooverContext context, CancellationToken cancellationToken);

    /// <summary>Called once on SIGINT/SIGTERM before the host returns.</summary>
    Task OnShutdownAsync(DooverContext context, CancellationToken cancellationToken);

    /// <summary>Bind the loaded config, attached tags and built UI. Called by the host.</summary>
    internal void Bind(object config, TagsCollection tags, UiTree ui);

    /// <summary>Re-bind a freshly parsed config after a deployment-config update.</summary>
    internal void RebindConfig(object config);
}

/// <summary>
/// A Doover device application.
/// <para>
/// The type parameters declare the app's typed deployment config, its declared
/// tags and its UI; the host loads the config, attaches the tags to the live
/// runtime, builds the UI from the tags, and hands all three back before
/// <see cref="SetupAsync"/> runs. Use <see cref="NoConfig"/>,
/// <see cref="NoTags"/> and <see cref="NoUi"/> for the parts an app doesn't
/// need.
/// </para>
/// <code>
/// public sealed class MyApp : DooverApplication&lt;MyConfig, MyTags, MyUi&gt;
/// {
///     protected override MyUi BuildUi(MyTags tags) => new(tags);
///
///     protected override async Task MainLoopAsync(DooverContext ctx, CancellationToken ct)
///     {
///         await Tags.Level.SetAsync(ReadSensor(), ct);
///     }
/// }
///
/// await DooverHost.RunAsync&lt;MyApp&gt;(args);
/// </code>
/// <para>
/// On a main-loop error the host marks the app unhealthy, waits, and exits — the
/// container restarts it, exactly like the Python harness.
/// </para>
/// </summary>
public abstract class DooverApplication<TConfig, TTags, TUi> : IDooverApplication
    where TConfig : class
    where TTags : TagsCollection, new()
    where TUi : UiTree
{
    private TConfig? _config;
    private TTags? _tags;
    private TUi? _ui;

    /// <summary>The loaded deployment config. Valid from <see cref="SetupAsync"/> onwards.</summary>
    protected TConfig Config => _config
        ?? throw new InvalidOperationException("the application has not been bound to its config yet");

    /// <summary>The attached tag handles. Valid from <see cref="SetupAsync"/> onwards.</summary>
    protected TTags Tags => _tags
        ?? throw new InvalidOperationException("the application has not been bound to its tags yet");

    /// <summary>The built UI. Valid from <see cref="SetupAsync"/> onwards.</summary>
    protected TUi Ui => _ui
        ?? throw new InvalidOperationException("the application has not been bound to its UI yet");

    /// <summary>
    /// Build the UI from the attached tags — the counterpart of a pydoover
    /// <c>ui.UI</c> class body referencing declared tags.
    /// <para>
    /// The default builds a <typeparamref name="TUi"/> through its parameterless
    /// or single-tags constructor, which covers both common shapes; override for
    /// anything else.
    /// </para>
    /// </summary>
    protected virtual TUi BuildUi(TTags tags)
    {
        var withTags = typeof(TUi).GetConstructor([typeof(TTags)]);
        if (withTags is not null)
        {
            return (TUi)withTags.Invoke([tags]);
        }

        var parameterless = typeof(TUi).GetConstructor(Type.EmptyTypes)
            ?? throw new InvalidOperationException(
                $"{typeof(TUi).Name} needs a parameterless or {typeof(TTags).Name} constructor, or "
                + $"{GetType().Name} must override BuildUi");
        return (TUi)parameterless.Invoke(null);
    }

    /// <inheritdoc/>
    public virtual TimeSpan LoopTargetPeriod => TimeSpan.FromSeconds(1);

    UiTree? IDooverApplication.UiTree => _ui is NoUi ? null : _ui;

    /// <summary>Runs once after the agent is healthy and the config is loaded.</summary>
    protected virtual Task SetupAsync(DooverContext context, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>Runs every <see cref="LoopTargetPeriod"/>.</summary>
    protected abstract Task MainLoopAsync(DooverContext context, CancellationToken cancellationToken);

    /// <summary>
    /// A user issued a command on one of this app's UI interactions.
    /// <para>
    /// After this returns, the host writes the value back into the
    /// <c>ui_cmds</c> aggregate (plus a log message) and marks the command
    /// message successful — pydoover's default <c>Interaction.handler</c> plus
    /// response flow. Throwing sends an error status instead and skips the
    /// write-back.
    /// </para>
    /// </summary>
    protected virtual Task OnUiCommandAsync(
        DooverContext context,
        UiCommand command,
        CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>A message was created on a channel subscribed via <c>DooverContext.Subscribe</c>.</summary>
    protected virtual Task OnMessageCreateAsync(
        DooverContext context,
        ChannelEvent channelEvent,
        CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>A message was updated on a subscribed channel.</summary>
    protected virtual Task OnMessageUpdateAsync(
        DooverContext context,
        ChannelEvent channelEvent,
        CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>A subscribed channel's aggregate changed.</summary>
    protected virtual Task OnAggregateUpdateAsync(
        DooverContext context,
        ChannelEvent channelEvent,
        CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>A one-shot (non-persisted) message arrived on a subscribed channel.</summary>
    protected virtual Task OnOneShotMessageAsync(
        DooverContext context,
        ChannelEvent channelEvent,
        CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// A subscribed channel completed its initial sync; the event carries the
    /// boot-time aggregate.
    /// </summary>
    protected virtual Task OnChannelSyncAsync(
        DooverContext context,
        ChannelEvent channelEvent,
        CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// The deployment config changed and has been re-injected:
    /// <see cref="Config"/> now holds the freshly parsed values.
    /// </summary>
    protected virtual Task OnConfigUpdateAsync(DooverContext context, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>Called once on SIGINT/SIGTERM before the host returns.</summary>
    protected virtual Task OnShutdownAsync(DooverContext context, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    void IDooverApplication.Bind(object config, TagsCollection tags, UiTree ui)
    {
        _config = (TConfig)config;
        _tags = (TTags)tags;
        _ui = (TUi)ui;
    }

    void IDooverApplication.RebindConfig(object config) => _config = (TConfig)config;

    Task IDooverApplication.SetupAsync(DooverContext context, CancellationToken cancellationToken) =>
        SetupAsync(context, cancellationToken);

    Task IDooverApplication.MainLoopAsync(DooverContext context, CancellationToken cancellationToken) =>
        MainLoopAsync(context, cancellationToken);

    Task IDooverApplication.OnUiCommandAsync(
        DooverContext context,
        UiCommand command,
        CancellationToken cancellationToken) => OnUiCommandAsync(context, command, cancellationToken);

    Task IDooverApplication.OnConfigUpdateAsync(DooverContext context, CancellationToken cancellationToken) =>
        OnConfigUpdateAsync(context, cancellationToken);

    Task IDooverApplication.OnShutdownAsync(DooverContext context, CancellationToken cancellationToken) =>
        OnShutdownAsync(context, cancellationToken);

    Task IDooverApplication.OnChannelEventAsync(
        DooverContext context,
        ChannelEvent channelEvent,
        CancellationToken cancellationToken)
    {
        if (channelEvent.IsMessageCreate)
        {
            return OnMessageCreateAsync(context, channelEvent, cancellationToken);
        }

        if (channelEvent.IsMessageUpdate)
        {
            return OnMessageUpdateAsync(context, channelEvent, cancellationToken);
        }

        if (channelEvent.IsAggregateUpdate)
        {
            return OnAggregateUpdateAsync(context, channelEvent, cancellationToken);
        }

        if (channelEvent.IsOneShot)
        {
            return OnOneShotMessageAsync(context, channelEvent, cancellationToken);
        }

        if (channelEvent.IsChannelSync)
        {
            return OnChannelSyncAsync(context, channelEvent, cancellationToken);
        }

        return Task.CompletedTask;
    }

    /// <summary>The application's declared types, for the host and the exporter.</summary>
    internal static (Type Config, Type Tags, Type Ui) DeclaredTypes =>
        (typeof(TConfig), typeof(TTags), typeof(TUi));
}
