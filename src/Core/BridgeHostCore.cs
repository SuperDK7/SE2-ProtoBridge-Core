namespace SE2ProtoBridgeCore;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Engine-agnostic plugin host: owns authentication resolution, the loopback server, token-file cleanup,
/// ready/exit/definition-set event handling and game-thread dispatch. Depends only on
/// <see cref="IGameLifecycleSource"/> and <see cref="IGameThreadDispatcher"/> so every rule below is
/// unit-tested without Space Engineers 2 installed; <c>Se2GameRuntime</c> supplies the Keen-backed implementations.
/// </summary>
/// <remarks>
/// Guarantees:
/// <list type="bullet">
///   <item>Nothing starts in the constructor. Call <see cref="Start"/> after the owning plugin's fields are assigned.</item>
///   <item>Inert while <see cref="IGameLifecycleSource.IsAvailable"/> is false (SE2 bootstrapper pass).</item>
///   <item>"Application ready" work runs exactly once, only while the host is alive.</item>
///   <item>A failed <see cref="Start"/> leaves the host disposed and all partial state cleaned up.</item>
///   <item><see cref="Dispose"/> is idempotent, thread-safe, never throws and never blocks on in-flight requests.</item>
/// </list>
/// </remarks>
internal sealed class BridgeHostCore : IDisposable
{
    internal const int MaxReadyEnqueueAttempts = 20;
    internal static readonly TimeSpan ReadyEnqueueRetryDelay = TimeSpan.FromMilliseconds(500);
    internal const int MaxDefinitionSubscribeAttempts = 20;
    internal static readonly TimeSpan DefinitionSubscribeRetryDelay = TimeSpan.FromMilliseconds(500);

    private readonly BridgeCoreOptions _options;
    private readonly Func<BridgeHttpRequest, CancellationToken, Task<BridgeHttpResponse>> _routeHandler;
    private readonly IGameLifecycleSource _lifecycle;
    private readonly IGameThreadDispatcher _dispatcher;
    private readonly IBridgeLogger _logger;
    private readonly bool _configureGlobalLogger;
    private readonly IBridgeTokenStore _tokenStore;
    private readonly Func<BridgeCoreOptions, BridgeResolvedLaunchAuth> _resolveAuth;
    private readonly Action? _onGameReadyOnGameThread;
    private readonly Action? _onDefinitionSetPushed;
    private readonly Action? _onBeforeDefinitionSetPopped;
    private readonly Action? _onApplicationExiting;
    private readonly Lock _sync = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private BridgeLoopbackServer? _server;
    private IDisposable? _applicationSubscription;
    private IDisposable? _definitionSubscription;
    private string? _ownedTokenFilePath;
    private string? _ownedTokenValue;
    private bool _started;
    private volatile bool _isStarted;
    private volatile bool _gameReady;
    private int _readyHandled;
    private int _disposed;

    public BridgeHostCore(
        BridgeCoreOptions options,
        Func<BridgeHttpRequest, CancellationToken, Task<BridgeHttpResponse>> routeHandler,
        IGameLifecycleSource lifecycle,
        IGameThreadDispatcher dispatcher,
        Action? onGameReadyOnGameThread = null,
        Action? onDefinitionSetPushed = null,
        Action? onBeforeDefinitionSetPopped = null,
        Action? onApplicationExiting = null,
        Func<BridgeCoreOptions, BridgeResolvedLaunchAuth>? authResolver = null,
        IBridgeLogger? logger = null,
        IBridgeTokenStore? tokenStore = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _routeHandler = routeHandler ?? throw new ArgumentNullException(nameof(routeHandler));
        _lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _configureGlobalLogger = logger is null;
        _logger = logger ?? StaticBridgeLoggerAdapter.Instance;
        _tokenStore = tokenStore ?? (logger is null ? DefaultBridgeTokenStore.Instance : new DefaultBridgeTokenStore(_logger));
        _resolveAuth = authResolver ?? (o => _tokenStore.ResolveLaunchAuth(o));
        _onGameReadyOnGameThread = onGameReadyOnGameThread;
        _onDefinitionSetPushed = onDefinitionSetPushed;
        _onBeforeDefinitionSetPopped = onBeforeDefinitionSetPopped;
        _onApplicationExiting = onApplicationExiting;
    }

    public bool IsStarted => _isStarted;

    public bool IsGameReady => _gameReady;

    public int BoundPort { get; private set; }

    public BridgeAuthSource AuthSource { get; private set; }

    /// <summary>
    /// Starts the bridge. Returns <c>true</c> when the server is listening; <c>false</c> when the host stayed
    /// inert (bootstrapper pass — a later call may succeed), was already disposed, or failed (then it is disposed).
    /// </summary>
    public bool Start()
    {
        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            if (_started)
            {
                return _isStarted;
            }

            try
            {
                _options.Validate();
            }
            catch (ArgumentException ex)
            {
                _logger.Error("BridgeHost", "Invalid bridge options; the host will not start.", ex);
                DisposeCore();
                return false;
            }

            if (_configureGlobalLogger)
            {
                BridgeDiagnosticsLogger.Configure(_options);
            }

            if (!_lifecycle.IsAvailable)
            {
                _logger.Info("BridgeHost", "Host runtime not available yet (bootstrapper pass); staying inert.");
                return false;
            }

            _started = true;
            try
            {
                var auth = _resolveAuth(_options);
                _ownedTokenFilePath = auth.OwnedSessionTokenFilePath;
                _ownedTokenValue = auth.OwnedSessionTokenValue;
                AuthSource = auth.AuthSource;

                var server = new BridgeLoopbackServer(
                    routeHandler: _routeHandler,
                    port: auth.Port,
                    bearerToken: auth.BearerToken,
                    allowUnauthenticated: auth.AllowUnauthenticated,
                    maxBodyBytes: _options.MaxBodyBytes,
                    maxConcurrentClients: _options.MaxConcurrentClients,
                    requestTimeoutSeconds: _options.RequestTimeoutSeconds,
                    logger: _logger);
                server.Start();
                _server = server;
                BoundPort = server.BoundPort;
                _isStarted = true;

                _logger.Info(
                    "BridgeHost",
                    $"Loopback bridge listening on 127.0.0.1:{BoundPort} (BearerAuth={!auth.AllowUnauthenticated}, AuthSource={auth.AuthSource}).");

                // Subscribe only after the server is up: a bind failure must never leave engine callbacks registered.
                _applicationSubscription = _lifecycle.SubscribeApplicationEvents(HandleApplicationReady, HandleApplicationExiting);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    // An exit event re-entered Dispose while we were subscribing; do not leak the late subscription.
                    SafeDispose(_applicationSubscription);
                    _applicationSubscription = null;
                    return false;
                }
            }
            catch (Exception ex)
            {
                _logger.Error("BridgeHost", "Failed to start the bridge host; it is now disposed.", ex);
                DisposeCore();
                return false;
            }
        }

        // Late load: the application may already be ready. Evaluated after subscribing so no event can be missed;
        // the idempotency guard in HandleApplicationReady absorbs the case where both paths fire.
        try
        {
            if (_lifecycle.IsApplicationAlreadyReady())
            {
                HandleApplicationReady();
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("BridgeHost", "Late-load readiness check failed.", ex);
        }

        return true;
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the game thread and returns its result, or <paramref name="onError"/>'s result when
    /// the runtime is not ready, the queue is unavailable, the work throws, the caller cancels, or it times out.
    /// Work that has not started when the request ends (timeout / cancel / dispose) is <b>skipped</b>, never run late.
    /// </summary>
    public Task<T> RunOnGameThreadAsync<T>(
        Func<T> work,
        Func<string, T> onError,
        CancellationToken ct,
        int timeoutSeconds = 10)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(onError);

        return RunOnGameThreadCoreAsync(
            (tcs, _) => tcs.TrySetResult(work()),
            onError,
            timeoutSeconds,
            ct);
    }

    /// <summary>
    /// Runs an asynchronous delegate initiated on the game thread (for example bridging Keen's
    /// <c>Task&lt;T&gt;</c> via <c>Se2VRageTaskHelpers</c>) and awaits its completion within
    /// <paramref name="timeoutSeconds"/>. Work that has not started when the request ends is skipped.
    /// </summary>
    public Task<T> RunOnGameThreadAsync<T>(
        Func<CancellationToken, Task<T>> work,
        Func<string, T> onError,
        CancellationToken ct,
        int timeoutSeconds = 10)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(onError);

        return RunOnGameThreadCoreAsync(
            (tcs, workToken) =>
            {
                var workTask = work(workToken);
                if (workTask is null)
                {
                    tcs.TrySetResult(onError("InvalidOperationException: Async game-thread delegate returned null."));
                    return;
                }

                _ = workTask.ContinueWith(
                    completed =>
                    {
                        if (completed.IsCanceled)
                        {
                            tcs.TrySetCanceled(workToken.IsCancellationRequested ? workToken : CancellationToken.None);
                        }
                        else if (completed.IsFaulted)
                        {
                            var ex = completed.Exception!.InnerException ?? completed.Exception;
                            if (ex is OperationCanceledException && workToken.IsCancellationRequested)
                            {
                                tcs.TrySetCanceled(workToken);
                            }
                            else
                            {
                                tcs.TrySetResult(onError($"{ex.GetType().Name}: {ex.Message}"));
                            }
                        }
                        else
                        {
                            tcs.TrySetResult(completed.Result);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            },
            onError,
            timeoutSeconds,
            ct);
    }

    private async Task<T> RunOnGameThreadCoreAsync<T>(
        Action<TaskCompletionSource<T>, CancellationToken> invokeOnGameThread,
        Func<string, T> onError,
        int timeoutSeconds,
        CancellationToken ct)
    {
        if (!_gameReady || Volatile.Read(ref _disposed) != 0)
        {
            return onError("SE2 runtime is not ready yet.");
        }

        if (ct.IsCancellationRequested)
        {
            return onError("Request was canceled before the SE2 game thread ran it.");
        }

        CancellationTokenSource timeoutCts;
        try
        {
            timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return onError("SE2 runtime is not ready yet.");
        }

        using (timeoutCts)
        {
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 120)));
            var workToken = timeoutCts.Token;
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

            var enqueued = _dispatcher.TryEnqueue(() =>
            {
                if (tcs.Task.IsCompleted || workToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    return; // the request already ended; do not touch the engine for a dead request
                }

                try
                {
                    invokeOnGameThread(tcs, workToken);
                }
                catch (OperationCanceledException) when (workToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(workToken);
                }
                catch (Exception ex)
                {
                    tcs.TrySetResult(onError($"{ex.GetType().Name}: {ex.Message}"));
                }
            });

            if (!enqueued)
            {
                return onError("VRageCore.UpdateQueue unavailable.");
            }

            using var reg = workToken.Register(() => tcs.TrySetCanceled(workToken));
            try
            {
                return await tcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                {
                    return onError("Request was canceled before the SE2 game thread ran it.");
                }

                return onError(Volatile.Read(ref _disposed) != 0
                    ? "SE2 runtime is not ready yet."
                    : "Timed out waiting for SE2 game-thread execution.");
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            DisposeCore();
        }
    }

    private void HandleApplicationReady()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _readyHandled, 1) != 0)
        {
            return;
        }

        TryEnqueueReady(attempt: 1);
    }

    private void TryEnqueueReady(int attempt)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_dispatcher.TryEnqueue(RunReadyOnGameThread))
        {
            return;
        }

        if (attempt >= MaxReadyEnqueueAttempts)
        {
            _logger.Error(
                "BridgeHost",
                $"Could not enqueue application-ready work on the game thread after {attempt} attempts; host will remain not ready.");
            return;
        }

        if (attempt == 1)
        {
            _logger.Warn("BridgeHost", "Could not enqueue application-ready work on the game thread; retrying.");
        }

        var scheduledDelayed = _dispatcher.TryEnqueueDelayed(
            () =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    TryEnqueueReady(attempt + 1);
                }
            },
            ReadyEnqueueRetryDelay);

        if (!scheduledDelayed)
        {
            _ = RetryReadyEnqueueAfterDelayAsync(attempt + 1);
        }
    }

    private async Task RetryReadyEnqueueAfterDelayAsync(int nextAttempt)
    {
        try
        {
            await Task.Delay(ReadyEnqueueRetryDelay, _disposeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            TryEnqueueReady(nextAttempt);
        }
    }

    private void RunReadyOnGameThread()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            TrySubscribeDefinitionSets(attempt: 1);
            lock (_sync)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                _gameReady = true;
            }

            _onGameReadyOnGameThread?.Invoke();
            _logger.Info("BridgeHost", "SE2 application ready.");
        }
        catch (Exception ex)
        {
            _logger.Error("BridgeHost", "Application-ready startup work failed.", ex);
        }
    }

    private void TrySubscribeDefinitionSets(int attempt)
    {
        if (_onDefinitionSetPushed is null && _onBeforeDefinitionSetPopped is null)
        {
            return;
        }

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0 || _definitionSubscription is not null)
            {
                return;
            }

            var subscription = _lifecycle.SubscribeDefinitionSetEvents(
                _onDefinitionSetPushed is null ? null : () => SafeInvoke(_onDefinitionSetPushed, "DefinitionSetPushed"),
                _onBeforeDefinitionSetPopped is null ? null : () => SafeInvoke(_onBeforeDefinitionSetPopped, "BeforeDefinitionSetPopped"));
            if (subscription is not null)
            {
                _definitionSubscription = subscription;
                return;
            }
        }

        if (attempt >= MaxDefinitionSubscribeAttempts)
        {
            _logger.Warn(
                "BridgeHost",
                $"Definition-set events are still unavailable after {attempt} attempts; giving up (definition caches will not be invalidated).");
            return;
        }

        if (attempt == 1)
        {
            _logger.Warn("BridgeHost", "Definition-set events are not available yet; retrying on a timer.");
        }

        _dispatcher.TryEnqueueDelayed(
            () =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    TrySubscribeDefinitionSets(attempt + 1);
                }
            },
            DefinitionSubscribeRetryDelay);
    }

    private void HandleApplicationExiting()
    {
        _gameReady = false;
        SafeInvoke(_onApplicationExiting, "OnApplicationExiting");
        Dispose();
    }

    private void SafeInvoke(Action? callback, string name)
    {
        if (callback is null)
        {
            return;
        }

        try
        {
            callback();
        }
        catch (Exception ex)
        {
            _logger.Warn("BridgeHost", $"{name} callback threw an exception.", ex);
        }
    }

    /// <summary>Must be called with <see cref="_sync"/> held.</summary>
    private void DisposeCore()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _gameReady = false;
        _isStarted = false;

        try { _disposeCts.Cancel(); } catch { }
        try { _disposeCts.Dispose(); } catch { }

        var definitions = _definitionSubscription;
        var application = _applicationSubscription;
        var server = _server;
        var tokenPath = _ownedTokenFilePath;
        var tokenValue = _ownedTokenValue;
        _definitionSubscription = null;
        _applicationSubscription = null;
        _server = null;
        _ownedTokenFilePath = null;
        _ownedTokenValue = null;

        SafeDispose(definitions);
        SafeDispose(application);
        SafeDispose(server);
        try
        {
            _tokenStore.CleanupOwnedTokenFile(tokenPath, tokenValue);
        }
        catch (Exception ex)
        {
            _logger.Warn("BridgeHost", "Owned token cleanup failed during host disposal.", ex);
        }
    }

    private static void SafeDispose(IDisposable? disposable)
    {
        try
        {
            disposable?.Dispose();
        }
        catch
        {
            // Teardown must never throw into SE2.
        }
    }
}
