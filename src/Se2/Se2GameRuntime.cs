namespace SE2ProtoBridgeCore;

using System;
using System.Collections.Generic;
using System.Reflection;
using Keen.VRage.Core;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Utils;

/// <summary>
/// The only class that binds <see cref="BridgeHostCore"/> to Keen's engine: <c>VRageCore</c> lifecycle events,
/// <c>DefinitionManager</c> events and <c>VRageCore.UpdateQueue</c>. Everything else lives in pure, tested code.
/// </summary>
internal sealed class Se2GameRuntime : IGameThreadDispatcher, IGameLifecycleSource
{
    public bool IsAvailable
    {
        get
        {
            try
            {
                return Singleton<VRageCore>.Instance is not null;
            }
            catch (Exception ex)
            {
                BridgeDiagnosticsLogger.Warn("Se2GameRuntime", "Reading Singleton<VRageCore>.Instance failed.", ex);
                return false;
            }
        }
    }

    public bool IsApplicationAlreadyReady()
    {
        var core = Singleton<VRageCore>.Instance;
        if (core is null)
        {
            return false;
        }

        try
        {
            var prop = BridgeReflectionHelpers.FindPropertyInHierarchy(core.GetType(), "IsApplicationShown");
            if (prop?.GetValue(core) is bool shown && shown)
            {
                return true;
            }
        }
        catch (Exception ex)
        {
            BridgeDiagnosticsLogger.Warn("Se2GameRuntime", "Reading VRageCore.IsApplicationShown failed.", ex);
        }

        try
        {
            return Singleton<DefinitionManager>.Instance is not null;
        }
        catch
        {
            return false;
        }
    }

    public IDisposable SubscribeApplicationEvents(Action onReady, Action onExiting)
    {
        ArgumentNullException.ThrowIfNull(onReady);
        ArgumentNullException.ThrowIfNull(onExiting);

        // Capture the instance: unsubscribe must target the exact core we subscribed to.
        var core = Singleton<VRageCore>.Instance
                   ?? throw new InvalidOperationException("VRageCore is not available.");
        core.OnApplicationReady += onReady;
        core.OnApplicationExiting += onExiting;
        return new BridgeSubscription(() =>
        {
            core.OnApplicationReady -= onReady;
            core.OnApplicationExiting -= onExiting;
        });
    }

    public IDisposable? SubscribeDefinitionSetEvents(Action? onPushed, Action? onBeforePopped)
    {
        var dm = Singleton<DefinitionManager>.Instance;
        if (dm is null)
        {
            return null; // not constructed yet: the host retries on a timer
        }

        // Reflection with 0/1/2-parameter handlers is deliberate: it survives signature changes in future SE2 updates.
        // BridgeEventBinder logs every skipped path and unsubscribes from this exact DefinitionManager instance.
        var parts = new List<IDisposable>(2);
        if (onPushed is not null && BridgeEventBinder.TryBind(dm, "DefinitionSetPushed", onPushed, "Se2GameRuntime") is { } pushed)
        {
            parts.Add(pushed);
        }

        if (onBeforePopped is not null && BridgeEventBinder.TryBind(dm, "BeforeDefinitionSetPopped", onBeforePopped, "Se2GameRuntime") is { } popped)
        {
            parts.Add(popped);
        }

        return BridgeSubscription.Combine(parts);
    }

    public bool TryEnqueue(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        try
        {
            var queue = Singleton<VRageCore>.Instance?.UpdateQueue;
            if (queue is null)
            {
                return false;
            }

            queue.Enqueue(action);
            return true;
        }
        catch (Exception ex)
        {
            BridgeDiagnosticsLogger.Warn("Se2GameRuntime", "Failed enqueuing action onto VRageCore.UpdateQueue.", ex);
            return false;
        }
    }

    /// <summary>
    /// Timed continuation. Recurring ticks MUST use a positive delay (33 ms / 500 ms): recursive zero-delay
    /// enqueues starve SE2's continuation queue.
    /// </summary>
    public bool TryEnqueueDelayed(Action action, TimeSpan delay)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (delay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delay), "Delayed UpdateQueue ticks must use a positive TimeSpan to prevent queue starvation.");
        }

        try
        {
            var queue = Singleton<VRageCore>.Instance?.UpdateQueue;
            if (queue is null)
            {
                return false;
            }

            queue.Enqueue(action, delay);
            return true;
        }
        catch (Exception ex)
        {
            BridgeDiagnosticsLogger.Warn("Se2GameRuntime", "Failed enqueuing delayed action onto VRageCore.UpdateQueue.", ex);
            return false;
        }
    }

    public static string? TryGetAppDataPath()
    {
        try
        {
            return Singleton<VRageCore>.Instance?.AppDataPath;
        }
        catch (Exception ex)
        {
            BridgeDiagnosticsLogger.Warn("Se2GameRuntime", "Failed reading VRageCore.AppDataPath.", ex);
            return null;
        }
    }
}
