namespace SE2ProtoBridgeCore;

using System;

/// <summary>
/// Non-blocking continuation adapters for Keen's custom <see cref="Keen.VRage.Library.Threading.Task"/>
/// and <see cref="Keen.VRage.Library.Threading.Task{T}"/> awaiters.
/// </summary>
internal static class Se2VRageTaskHelpers
{
    public static void ContinueVRageTask<T>(
        Keen.VRage.Library.Threading.Task<T> task,
        Action<T> onSuccess,
        Action<Exception> onError)
    {
        ArgumentNullException.ThrowIfNull(onSuccess);
        ArgumentNullException.ThrowIfNull(onError);

        var awaiter = task.GetAwaiter();
        if (awaiter.IsCompleted)
        {
            CompleteVRageAwaiter(awaiter, onSuccess, onError);
            return;
        }

        awaiter.OnCompleted(() => CompleteVRageAwaiter(awaiter, onSuccess, onError));
    }

    public static void ContinueVRageTask(
        Keen.VRage.Library.Threading.Task task,
        Action onSuccess,
        Action<Exception> onError)
    {
        ArgumentNullException.ThrowIfNull(onSuccess);
        ArgumentNullException.ThrowIfNull(onError);

        var awaiter = task.GetAwaiter();
        if (awaiter.IsCompleted)
        {
            CompleteVRageVoidAwaiter(awaiter, onSuccess, onError);
            return;
        }

        awaiter.OnCompleted(() => CompleteVRageVoidAwaiter(awaiter, onSuccess, onError));
    }

    private static void CompleteVRageAwaiter<T>(
        Keen.VRage.Library.Threading.TaskAwaiter<T> awaiter,
        Action<T> onSuccess,
        Action<Exception> onError)
    {
        T value;
        try
        {
            value = awaiter.GetResult();
        }
        catch (Exception ex)
        {
            InvokeError(onError, ex);
            return;
        }

        try
        {
            onSuccess(value);
        }
        catch (Exception ex)
        {
            InvokeError(onError, ex);
        }
    }

    private static void CompleteVRageVoidAwaiter(
        Keen.VRage.Library.Threading.TaskAwaiter awaiter,
        Action onSuccess,
        Action<Exception> onError)
    {
        try
        {
            awaiter.GetResult();
        }
        catch (Exception ex)
        {
            InvokeError(onError, ex);
            return;
        }

        try
        {
            onSuccess();
        }
        catch (Exception ex)
        {
            InvokeError(onError, ex);
        }
    }

    private static void InvokeError(Action<Exception> onError, Exception exception)
    {
        try
        {
            onError(exception);
        }
        catch (Exception handlerException)
        {
            // An error handler that throws would escape into Keen's awaiter scheduler; log and contain it.
            BridgeDiagnosticsLogger.Error("Se2VRageTask", "VRage task error handler threw an exception.", handlerException);
        }
    }
}