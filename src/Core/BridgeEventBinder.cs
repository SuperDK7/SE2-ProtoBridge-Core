namespace SE2ProtoBridgeCore;

using System;
using System.Collections.Generic;
using System.Reflection;

/// <summary>
/// Binds a plain <see cref="Action"/> to a .NET event whose delegate type is not known at compile time
/// (<c>Action</c>, <c>Action&lt;T&gt;</c>, <c>Action&lt;T1,T2&gt;</c>, <c>EventHandler&lt;T&gt;</c>, custom <c>void</c> delegates with 0-2 parameters).
/// </summary>
/// <remarks>
/// Both production companions subscribe to <c>DefinitionManager.DefinitionSetPushed</c> / <c>BeforeDefinitionSetPopped</c>
/// this way so a signature change in a future SE2 update cannot break plugin loading. Every skipped path is
/// <b>logged</b> (a silent no-op would leave caches stale), and the returned subscription removes the handler from the
/// <b>same target instance</b> it was added to.
/// </remarks>
internal static class BridgeEventBinder
{
    private const BindingFlags DeclaredInstanceFlags =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    public static IDisposable? TryBind(
        object target,
        string eventName,
        Action handler,
        string logCategory = "BridgeEvents",
        IBridgeLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentNullException.ThrowIfNull(handler);

        var log = logger ?? StaticBridgeLoggerAdapter.Instance;
        try
        {
            var type = target.GetType();
            EventInfo? evt = null;
            for (var cur = type; cur is not null; cur = cur.BaseType)
            {
                evt = cur.GetEvent(eventName, DeclaredInstanceFlags);
                if (evt is not null)
                {
                    break;
                }
            }

            if (evt?.EventHandlerType is null)
            {
                log.Warn(logCategory, $"Event '{eventName}' was not found on {type.FullName}; subscription skipped.");
                return null;
            }

            var addMethod = evt.GetAddMethod(nonPublic: true);
            var removeMethod = evt.GetRemoveMethod(nonPublic: true);
            if (addMethod is null || removeMethod is null)
            {
                log.Warn(logCategory, $"Event '{eventName}' on {type.FullName} is missing an add or remove accessor; subscription skipped.");
                return null;
            }

            var del = CreateHandler(evt.EventHandlerType, handler);
            if (del is null)
            {
                log.Warn(
                    logCategory,
                    $"Event '{eventName}' on {type.FullName} has an unsupported handler signature ({evt.EventHandlerType}); subscription skipped.");
                return null;
            }

            addMethod.Invoke(target, [del]);
            return new BridgeSubscription(() => removeMethod.Invoke(target, [del]));
        }
        catch (Exception ex)
        {
            log.Warn(logCategory, $"Subscribing to event '{eventName}' failed.", ex);
            return null;
        }
    }

    internal static Delegate? CreateHandler(Type handlerType, Action handler)
    {
        if (handlerType == typeof(Action))
        {
            return handler;
        }

        var invoke = handlerType.GetMethod("Invoke");
        if (invoke is null || invoke.ReturnType != typeof(void))
        {
            return null;
        }

        var parameters = invoke.GetParameters();
        foreach (var p in parameters)
        {
            if (p.ParameterType.IsByRef || p.ParameterType.IsPointer || p.ParameterType.IsByRefLike)
            {
                return null;
            }
        }

        var forwarder = new Forwarder(handler);
        MethodInfo? method = parameters.Length switch
        {
            0 => typeof(Forwarder).GetMethod(nameof(Forwarder.Invoke0)),
            1 => typeof(Forwarder).GetMethod(nameof(Forwarder.Invoke1))!.MakeGenericMethod(parameters[0].ParameterType),
            2 => typeof(Forwarder).GetMethod(nameof(Forwarder.Invoke2))!.MakeGenericMethod(parameters[0].ParameterType, parameters[1].ParameterType),
            _ => null,
        };

        return method is null ? null : Delegate.CreateDelegate(handlerType, forwarder, method);
    }

    private sealed class Forwarder(Action handler)
    {
        public void Invoke0() => handler();

        public void Invoke1<T>(T _) => handler();

        public void Invoke2<T1, T2>(T1 _, T2 __) => handler();
    }
}
