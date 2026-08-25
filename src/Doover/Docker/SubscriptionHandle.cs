namespace Doover.Docker;

/// <summary>
/// A running background listener — a DI pulse listener, or a modbus register
/// subscription.
/// <para>
/// Dispose it to stop just this one; the owning client's <c>Close</c> stops all of
/// them. Both paths are idempotent and safe in either order, which is why this
/// exists rather than handing back the underlying
/// <see cref="CancellationTokenSource"/>: a caller who disposed that — the natural
/// thing to do with a <c>using</c> — would leave the client holding a disposed
/// source and make its own <c>Dispose</c> throw.
/// </para>
/// </summary>
public sealed class SubscriptionHandle : IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Action<SubscriptionHandle>? _release;
    private int _stopped;

    internal SubscriptionHandle(Action<SubscriptionHandle>? release = null)
    {
        _release = release;
    }

    /// <summary>
    /// The token the listener task runs under. Read it once, when starting the
    /// task: it is unavailable after the handle is stopped.
    /// </summary>
    internal CancellationToken Token => _cancellation.Token;

    /// <summary>Whether this listener has been stopped.</summary>
    public bool IsStopped => Volatile.Read(ref _stopped) != 0;

    /// <summary>Stop this listener. Safe to call more than once.</summary>
    public void Dispose()
    {
        if (!Stop())
        {
            return;
        }

        // Deregister so the owning client isn't left holding a stopped handle.
        _release?.Invoke(this);
    }

    /// <summary>
    /// Stop without deregistering — used by the owner, which is already removing
    /// the handle from its own list.
    /// </summary>
    internal void StopFromOwner() => Stop();

    private bool Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return false;
        }

        _cancellation.Cancel();
        _cancellation.Dispose();
        return true;
    }
}
