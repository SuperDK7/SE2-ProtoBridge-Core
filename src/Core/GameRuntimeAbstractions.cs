namespace SE2ProtoBridgeCore;

using System;
using System.Collections.Generic;

/// <summary>
/// Abstraction over "run this on the game's update thread". The SE2 implementation wraps
/// <c>VRageCore.UpdateQueue</c> (<see cref="Se2GameRuntime"/>); tests use a deterministic fake.
/// </summary>
internal interface IGameThreadDispatcher
{
    /// <summary>Enqueues <paramref name="action"/> on the game thread. Returns <c>false</c> if the queue is unavailable.</summary>
    bool TryEnqueue(Action action);

    /// <summary>
    /// Enqueues a timed continuation. <paramref name="delay"/> MUST be positive: recursive zero-delay
    /// enqueues starve SE2's continuation queue.
    /// </summary>
    bool TryEnqueueDelayed(Action action, TimeSpan delay);
}

/// <summary>
/// Abstraction over the host application's lifecycle events (ready / exiting / definition-set push-pop).
/// </summary>
internal interface IGameLifecycleSource
{
    /// <summary>
    /// <c>false</c> during SE2's early bootstrapper pass (no <c>VRageCore</c> yet). The host must stay inert
    /// (no sockets, no files, no subscriptions) while this is <c>false</c>.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>True if the application already finished starting (late plugin load).</summary>
    bool IsApplicationAlreadyReady();

    /// <summary>Subscribes to ready/exiting. Disposing the result unsubscribes from the <b>same</b> source instance.</summary>
    IDisposable SubscribeApplicationEvents(Action onReady, Action onExiting);

    /// <summary>
    /// Subscribes to definition-set events. Returns <c>null</c> only when the source is not available <i>yet</i>
    /// (e.g. <c>DefinitionManager</c> not constructed) so the host may retry; a non-null result (even one that
    /// bound nothing) means "do not retry". Disposing unsubscribes from the instance that was subscribed to.
    /// </summary>
    IDisposable? SubscribeDefinitionSetEvents(Action? onPushed, Action? onBeforePopped);
}

/// <summary>Idempotent <see cref="IDisposable"/> that runs an action once; never throws from <c>Dispose</c>.</summary>
internal sealed class BridgeSubscription : IDisposable
{
    private Action? _onDispose;

    public BridgeSubscription(Action onDispose)
    {
        ArgumentNullException.ThrowIfNull(onDispose);
        _onDispose = onDispose;
    }

    public static IDisposable Combine(IReadOnlyList<IDisposable> parts) =>
        new BridgeSubscription(() =>
        {
            foreach (var part in parts)
            {
                try
                {
                    part.Dispose();
                }
                catch
                {
                    // Unsubscribing must never throw into SE2.
                }
            }
        });

    public void Dispose()
    {
        var action = System.Threading.Interlocked.Exchange(ref _onDispose, null);
        if (action is null)
        {
            return;
        }

        try
        {
            action();
        }
        catch (Exception ex)
        {
            BridgeDiagnosticsLogger.Warn("BridgeSubscription", "Unsubscribe action failed.", ex);
        }
    }
}
