namespace SE2ProtoBridgeCore.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SE2ProtoBridgeCore;

internal sealed class FakeDispatcher : IGameThreadDispatcher
{
    private readonly Lock _lock = new();
    private readonly Queue<Action> _immediate = new();
    private readonly List<(Action Action, TimeSpan Delay)> _delayed = [];

    public bool ImmediateAvailable { get; set; } = true;

    public bool DelayedAvailable { get; set; } = true;

    public bool Available
    {
        get => ImmediateAvailable && DelayedAvailable;
        set
        {
            ImmediateAvailable = value;
            DelayedAvailable = value;
        }
    }

    public int ImmediateCount
    {
        get
        {
            lock (_lock)
            {
                return _immediate.Count;
            }
        }
    }

    public int DelayedCount
    {
        get
        {
            lock (_lock)
            {
                return _delayed.Count;
            }
        }
    }

    public bool TryEnqueue(Action action)
    {
        if (!ImmediateAvailable)
        {
            return false;
        }

        lock (_lock)
        {
            _immediate.Enqueue(action);
        }

        return true;
    }

    public bool TryEnqueueDelayed(Action action, TimeSpan delay)
    {
        Assert.True(delay > TimeSpan.Zero, "Delayed ticks must use a positive delay.");
        if (!DelayedAvailable)
        {
            return false;
        }

        lock (_lock)
        {
            _delayed.Add((action, delay));
        }

        return true;
    }

    /// <summary>Runs everything currently queued (not delayed continuations).</summary>
    public int RunImmediate()
    {
        var n = 0;
        while (true)
        {
            Action? next;
            lock (_lock)
            {
                if (!_immediate.TryDequeue(out next))
                {
                    break;
                }
            }

            next();
            n++;
        }

        return n;
    }

    /// <summary>Runs all pending delayed continuations once (they may schedule more).</summary>
    public int RunDelayed()
    {
        (Action Action, TimeSpan Delay)[] batch;
        lock (_lock)
        {
            batch = _delayed.ToArray();
            _delayed.Clear();
        }

        foreach (var (action, _) in batch)
        {
            action();
        }

        return batch.Length;
    }
}

internal sealed class FakeLifecycle : IGameLifecycleSource
{
    private Action? _ready;
    private Action? _exiting;

    public bool Available { get; set; } = true;

    public bool AlreadyReady { get; set; }

    public int DefinitionSubscribeAttempts { get; private set; }

    public int DefinitionSubscriptionsActive { get; private set; }

    public int ApplicationSubscriptionsActive { get; private set; }

    /// <summary>Number of initial definition-subscribe calls that should return <c>null</c> ("not ready yet").</summary>
    public int NullDefinitionResults { get; set; }

    public Action? Pushed { get; private set; }

    public Action? Popped { get; private set; }

    public bool IsAvailable => Available;

    public bool IsApplicationAlreadyReady() => AlreadyReady;

    public IDisposable SubscribeApplicationEvents(Action onReady, Action onExiting)
    {
        _ready = onReady;
        _exiting = onExiting;
        ApplicationSubscriptionsActive++;
        return new BridgeSubscription(() =>
        {
            ApplicationSubscriptionsActive--;
            _ready = null;
            _exiting = null;
        });
    }

    public IDisposable? SubscribeDefinitionSetEvents(Action? onPushed, Action? onBeforePopped)
    {
        DefinitionSubscribeAttempts++;
        if (DefinitionSubscribeAttempts <= NullDefinitionResults)
        {
            return null;
        }

        Pushed = onPushed;
        Popped = onBeforePopped;
        DefinitionSubscriptionsActive++;
        return new BridgeSubscription(() =>
        {
            DefinitionSubscriptionsActive--;
            Pushed = null;
            Popped = null;
        });
    }

    public void FireReady() => _ready?.Invoke();

    public void FireExiting() => _exiting?.Invoke();
}

internal sealed class RecordingBridgeLogger : IBridgeLogger
{
    private readonly Lock _lock = new();
    private readonly List<(string Level, string Category, string Message, Exception? Exception)> _entries = [];

    public IReadOnlyList<(string Level, string Category, string Message, Exception? Exception)> Entries
    {
        get
        {
            lock (_lock)
            {
                return _entries.ToArray();
            }
        }
    }

    public void Info(string category, string message)
    {
        lock (_lock)
        {
            _entries.Add(("INFO", category, message, null));
        }
    }

    public void Warn(string category, string message, Exception? exception = null)
    {
        lock (_lock)
        {
            _entries.Add(("WARN", category, message, exception));
        }
    }

    public void Error(string category, string message, Exception? exception = null)
    {
        lock (_lock)
        {
            _entries.Add(("ERROR", category, message, exception));
        }
    }
}

internal sealed class FakeBridgeTokenStore : IBridgeTokenStore
{
    public int ResolveCalls { get; private set; }

    public int CleanupCalls { get; private set; }

    public string? LastCleanupPath { get; private set; }

    public string? LastCleanupExpectedToken { get; private set; }

    public BridgeResolvedLaunchAuth NextAuth { get; set; } = new(
        Port: 0,
        BearerToken: RawHttp.Token,
        AllowUnauthenticated: false,
        AuthSource: BridgeAuthSource.SessionTokenFile,
        OwnedSessionTokenFilePath: @"C:\fake\bridge.token",
        OwnedSessionTokenValue: RawHttp.Token);

    public BridgeResolvedLaunchAuth ResolveLaunchAuth(BridgeCoreOptions options)
    {
        ResolveCalls++;
        return NextAuth;
    }

    public void CleanupOwnedTokenFile(string? tokenFilePath, string? expectedTokenValue)
    {
        CleanupCalls++;
        LastCleanupPath = tokenFilePath;
        LastCleanupExpectedToken = expectedTokenValue;
    }
}

public sealed class BridgeHostCoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SE2PB_host_" + Guid.NewGuid().ToString("N"));
    private readonly BridgeCoreOptions _options;
    private readonly FakeDispatcher _dispatcher = new();
    private readonly FakeLifecycle _lifecycle = new();
    private readonly RecordingBridgeLogger _logger = new();
    private readonly List<BridgeHostCore> _hosts = [];
    private int _authResolutions;

    public BridgeHostCoreTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new BridgeCoreOptions { BaseDirectoryOverride = _dir };
    }

    private BridgeResolvedLaunchAuth FakeAuth(BridgeCoreOptions _)
    {
        _authResolutions++;
        return new BridgeResolvedLaunchAuth(
            Port: 0,
            BearerToken: RawHttp.Token,
            AllowUnauthenticated: false,
            AuthSource: BridgeAuthSource.Env,
            OwnedSessionTokenFilePath: null,
            OwnedSessionTokenValue: null);
    }

    private BridgeHostCore Create(
        Action? ready = null,
        Action? pushed = null,
        Action? popped = null,
        Action? exiting = null,
        Func<BridgeCoreOptions, BridgeResolvedLaunchAuth>? auth = null,
        Func<BridgeHttpRequest, CancellationToken, Task<BridgeHttpResponse>>? route = null,
        IBridgeLogger? logger = null,
        IBridgeTokenStore? tokenStore = null)
    {
        var host = new BridgeHostCore(
            _options,
            route ?? RawHttp.Ok,
            _lifecycle,
            _dispatcher,
            ready,
            pushed,
            popped,
            exiting,
            auth ?? (tokenStore is not null ? null : FakeAuth),
            logger ?? _logger,
            tokenStore);
        _hosts.Add(host);
        return host;
    }

    // ------------------------------------------------------------------ start / inert / failure

    [Fact]
    public void Constructor_DoesNothing()
    {
        var host = Create();
        Assert.False(host.IsStarted);
        Assert.Equal(0, _authResolutions);
        Assert.Equal(0, _lifecycle.ApplicationSubscriptionsActive);
    }

    [Fact]
    public void Start_IsInert_WhenRuntimeNotAvailable()
    {
        _lifecycle.Available = false;
        var host = Create();

        Assert.False(host.Start());
        Assert.False(host.IsStarted);
        Assert.Equal(0, _authResolutions);
        Assert.Equal(0, _lifecycle.ApplicationSubscriptionsActive);
        Assert.False(File.Exists(_options.ResolveSessionTokenFilePath()));
    }

    [Fact]
    public void Start_CanSucceedLater_AfterAnInertAttempt()
    {
        _lifecycle.Available = false;
        var host = Create();
        Assert.False(host.Start());

        _lifecycle.Available = true;
        Assert.True(host.Start());
        Assert.True(host.IsStarted);
    }

    [Fact]
    public async Task Start_ServesRequestsThroughTheServer()
    {
        var host = Create();
        Assert.True(host.Start());
        Assert.True(host.BoundPort > 0);
        Assert.Equal(BridgeAuthSource.Env, host.AuthSource);

        var r = await RawHttp.SendAsync(host.BoundPort, RawHttp.Build(host.BoundPort, "GET /health HTTP/1.1"));
        Assert.StartsWith("HTTP/1.1 200 OK", r, StringComparison.Ordinal);
    }

    [Fact]
    public void Start_Twice_IsIdempotent()
    {
        var host = Create();
        Assert.True(host.Start());
        var port = host.BoundPort;
        Assert.True(host.Start());
        Assert.Equal(1, _authResolutions);
        Assert.Equal(1, _lifecycle.ApplicationSubscriptionsActive);
        Assert.Equal(port, host.BoundPort);
    }

    [Fact]
    public void Start_AfterDispose_ReturnsFalse()
    {
        var host = Create();
        host.Dispose();
        Assert.False(host.Start());
        Assert.Equal(0, _authResolutions);
    }

    [Fact]
    public void Start_Failure_LeavesNoPartialState_AndHostIsDisposed()
    {
        var tokenPath = _options.ResolveSessionTokenFilePath();
        File.WriteAllText(tokenPath, "TOKEN-A");
        var host = Create(auth: _ =>
        {
            _authResolutions++;
            // Occupy the port we ask for so server.Start() throws after the token file was "owned".
            return new BridgeResolvedLaunchAuth(Occupied.Port, "TOKEN-A", false, BridgeAuthSource.SessionTokenFile, tokenPath, "TOKEN-A");
        });

        Assert.False(host.Start());
        Assert.False(host.IsStarted);
        Assert.False(File.Exists(tokenPath));
        Assert.Equal(0, _lifecycle.ApplicationSubscriptionsActive);

        // The failed host is dead: events are ignored, a later Start stays false.
        _lifecycle.FireReady();
        Assert.Equal(0, _dispatcher.RunImmediate());
        Assert.False(host.Start());
    }

    [Fact]
    public void Start_WhenAuthResolutionThrows_FailsClosed()
    {
        var host = Create(auth: _ => throw new InvalidOperationException("bad env token"));
        Assert.False(host.Start());
        Assert.False(host.IsStarted);
        Assert.Equal(0, _lifecycle.ApplicationSubscriptionsActive);
    }

    // ------------------------------------------------------------------ ready handling

    [Fact]
    public void Ready_RunsCallbackExactlyOnce_EvenWhenSignalledTwice()
    {
        var ready = 0;
        var host = Create(ready: () => ready++);
        host.Start();

        _lifecycle.FireReady();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();

        Assert.Equal(1, ready);
        Assert.True(host.IsGameReady);
    }

    [Fact]
    public void LateLoad_AlreadyReady_RunsCallbackOnce_EvenIfEventAlsoFires()
    {
        _lifecycle.AlreadyReady = true;
        var ready = 0;
        var host = Create(ready: () => ready++);
        host.Start();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();

        Assert.Equal(1, ready);
        Assert.True(host.IsGameReady);
    }

    [Fact]
    public void QueuedReadyWork_IsDropped_WhenHostIsDisposedFirst()
    {
        var ready = 0;
        var host = Create(ready: () => ready++, pushed: () => { });
        host.Start();
        _lifecycle.FireReady();

        host.Dispose();
        _dispatcher.RunImmediate();

        Assert.Equal(0, ready);
        Assert.Equal(0, _lifecycle.DefinitionSubscriptionsActive);
    }

    [Fact]
    public void ReadyEvent_AfterDispose_IsIgnored()
    {
        var ready = 0;
        var host = Create(ready: () => ready++);
        host.Start();
        host.Dispose();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();
        Assert.Equal(0, ready);
    }

    [Fact]
    public void ReadyCallbackException_IsSwallowed_AndSubscriptionsStillHappen()
    {
        var host = Create(ready: () => throw new InvalidOperationException("boom"), pushed: () => { });
        host.Start();
        _lifecycle.FireReady();

        var ex = Record.Exception(() => _dispatcher.RunImmediate());
        Assert.Null(ex);
        Assert.Equal(1, _lifecycle.DefinitionSubscriptionsActive);
    }

    [Fact]
    public void Ready_SetsIsGameReadyOnlyAfterGameThreadRunsCallback()
    {
        var observedReadyInsideCallback = false;
        BridgeHostCore? host = null;
        host = Create(ready: () => observedReadyInsideCallback = host!.IsGameReady);
        Assert.True(host.Start());

        _lifecycle.FireReady();
        Assert.False(host.IsGameReady);

        Assert.Equal(1, _dispatcher.RunImmediate());
        Assert.True(observedReadyInsideCallback);
        Assert.True(host.IsGameReady);
    }

    [Fact]
    public void Ready_WhenImmediateEnqueueFails_RetriesDelayedUntilQueueAvailable()
    {
        _dispatcher.ImmediateAvailable = false;
        var readyRuns = 0;
        var host = Create(ready: () => readyRuns++);
        Assert.True(host.Start());

        _lifecycle.FireReady();
        Assert.False(host.IsGameReady);
        Assert.Equal(1, _dispatcher.DelayedCount);

        _dispatcher.RunDelayed();
        Assert.False(host.IsGameReady);
        Assert.Equal(1, _dispatcher.DelayedCount);

        _dispatcher.ImmediateAvailable = true;
        _dispatcher.RunDelayed();
        Assert.False(host.IsGameReady);
        Assert.Equal(0, _dispatcher.DelayedCount);

        _dispatcher.RunImmediate();
        Assert.True(host.IsGameReady);
        Assert.Equal(1, readyRuns);
    }

    [Fact]
    public async Task Ready_WhenEntireQueueUnavailable_RetriesUntilQueueRecovers()
    {
        _dispatcher.Available = false;
        var readyRuns = 0;
        var host = Create(ready: () => readyRuns++);
        Assert.True(host.Start());

        _lifecycle.FireReady();
        Assert.False(host.IsGameReady);

        _dispatcher.Available = true;
        var deadline = Environment.TickCount64 + 5000;
        while (_dispatcher.ImmediateCount == 0 && Environment.TickCount64 < deadline)
        {
            await Task.Delay(25);
        }

        Assert.True(_dispatcher.ImmediateCount > 0);
        _dispatcher.RunImmediate();
        Assert.True(host.IsGameReady);
        Assert.Equal(1, readyRuns);
    }

    [Fact]
    public void Ready_WhenEnqueueNeverRecovers_GivesUpAfterMaxAttempts()
    {
        _dispatcher.ImmediateAvailable = false;
        var host = Create();
        Assert.True(host.Start());

        _lifecycle.FireReady();
        Assert.Equal(1, _dispatcher.DelayedCount);

        var attempts = 1;
        while (_dispatcher.DelayedCount > 0 && attempts < 1000)
        {
            _dispatcher.RunDelayed();
            attempts++;
        }

        Assert.Equal(BridgeHostCore.MaxReadyEnqueueAttempts, attempts);
        Assert.Equal(0, _dispatcher.DelayedCount);
        Assert.False(host.IsGameReady);
        Assert.Contains(_logger.Entries, e => e.Level == "ERROR" && e.Category == "BridgeHost");
    }

    [Fact]
    public void ReadyRetry_StopsWhenHostIsDisposed()
    {
        _dispatcher.ImmediateAvailable = false;
        var host = Create();
        Assert.True(host.Start());

        _lifecycle.FireReady();
        Assert.Equal(1, _dispatcher.DelayedCount);

        host.Dispose();
        _dispatcher.ImmediateAvailable = true;
        _dispatcher.RunDelayed();

        Assert.Equal(0, _dispatcher.ImmediateCount);
        Assert.Equal(0, _dispatcher.DelayedCount);
        Assert.False(host.IsGameReady);
    }

    [Fact]
    public async Task Host_UsesInjectedLoggerAndTokenStore_WithoutMutatingGlobalStaticLogger()
    {
        var beforeLogPath = BridgeDiagnosticsLogger.CurrentLogPath;
        var tokenStore = new FakeBridgeTokenStore();
        var host = Create(
            route: (_, _) => Task.FromException<BridgeHttpResponse>(new InvalidOperationException("route boom")),
            tokenStore: tokenStore);

        Assert.True(host.Start());
        Assert.Equal(beforeLogPath, BridgeDiagnosticsLogger.CurrentLogPath);
        Assert.False(File.Exists(_options.ResolveLogFilePath()));
        Assert.Equal(1, tokenStore.ResolveCalls);

        var resp = await RawHttp.SendAsync(host.BoundPort, RawHttp.Build(host.BoundPort, "GET /health HTTP/1.1"));
        Assert.StartsWith("HTTP/1.1 500", resp, StringComparison.Ordinal);

        _lifecycle.FireReady();
        _dispatcher.RunImmediate();
        Assert.True(host.IsGameReady);

        host.Dispose();

        Assert.Equal(beforeLogPath, BridgeDiagnosticsLogger.CurrentLogPath);
        Assert.Equal(1, tokenStore.CleanupCalls);
        Assert.Equal(tokenStore.NextAuth.OwnedSessionTokenFilePath, tokenStore.LastCleanupPath);
        Assert.Equal(tokenStore.NextAuth.OwnedSessionTokenValue, tokenStore.LastCleanupExpectedToken);
        Assert.Contains(_logger.Entries, e => e.Level == "INFO" && e.Category == "BridgeHost");
        Assert.Contains(_logger.Entries, e => e.Level == "ERROR" && e.Category == "BridgeServer");
    }

    // ------------------------------------------------------------------ definition-set events

    [Fact]
    public void DefinitionSetEvents_AreSubscribedOnce_ForwardedSafely_AndUnsubscribedOnDispose()
    {
        var pushed = 0;
        var popped = 0;
        var host = Create(pushed: () => pushed++, popped: () => { popped++; throw new InvalidOperationException("handler bug"); });
        host.Start();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();

        Assert.Equal(1, _lifecycle.DefinitionSubscriptionsActive);

        _lifecycle.Pushed!();
        Assert.Null(Record.Exception(() => _lifecycle.Popped!()));
        Assert.Equal(1, pushed);
        Assert.Equal(1, popped);

        host.Dispose();
        Assert.Equal(0, _lifecycle.DefinitionSubscriptionsActive);
        Assert.Equal(0, _lifecycle.ApplicationSubscriptionsActive);
    }

    [Fact]
    public void DefinitionSetEvents_NotSubscribed_WhenNoCallbacksProvided()
    {
        var host = Create();
        host.Start();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();
        Assert.Equal(0, _lifecycle.DefinitionSubscribeAttempts);
    }

    [Fact]
    public void DefinitionSetEvents_RetryOnTimer_WhenDefinitionManagerNotAvailableYet()
    {
        _lifecycle.NullDefinitionResults = 2;
        var host = Create(pushed: () => { });
        host.Start();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();
        Assert.Equal(1, _lifecycle.DefinitionSubscribeAttempts);
        Assert.Equal(1, _dispatcher.DelayedCount);

        _dispatcher.RunDelayed();
        Assert.Equal(2, _lifecycle.DefinitionSubscribeAttempts);
        _dispatcher.RunDelayed();
        Assert.Equal(3, _lifecycle.DefinitionSubscribeAttempts);
        Assert.Equal(1, _lifecycle.DefinitionSubscriptionsActive);
        Assert.Equal(0, _dispatcher.DelayedCount);
    }

    [Fact]
    public void DefinitionSetRetries_AreBounded()
    {
        _lifecycle.NullDefinitionResults = int.MaxValue;
        var host = Create(pushed: () => { });
        host.Start();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();

        var guard = 0;
        while (_dispatcher.DelayedCount > 0 && guard++ < 1000)
        {
            _dispatcher.RunDelayed();
        }

        Assert.Equal(BridgeHostCore.MaxDefinitionSubscribeAttempts, _lifecycle.DefinitionSubscribeAttempts);
        Assert.Equal(0, _lifecycle.DefinitionSubscriptionsActive);
    }

    [Fact]
    public void DefinitionSetRetry_StopsWhenHostIsDisposed()
    {
        _lifecycle.NullDefinitionResults = int.MaxValue;
        var host = Create(pushed: () => { });
        host.Start();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();
        host.Dispose();

        _dispatcher.RunDelayed();
        Assert.Equal(1, _lifecycle.DefinitionSubscribeAttempts);
        Assert.Equal(0, _dispatcher.DelayedCount);
    }

    // ------------------------------------------------------------------ exit / dispose

    [Fact]
    public async Task Exiting_InvokesCallback_DisposesHost_AndStopsServer()
    {
        var exiting = 0;
        var host = Create(exiting: () => exiting++);
        host.Start();
        var port = host.BoundPort;

        _lifecycle.FireExiting();

        Assert.Equal(1, exiting);
        Assert.False(host.IsGameReady);
        Assert.False(host.IsStarted);
        await Task.Delay(100);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var c = new System.Net.Sockets.TcpClient();
            await c.ConnectAsync("127.0.0.1", port);
        });
    }

    [Fact]
    public void Exiting_CallbackException_DoesNotPreventDispose()
    {
        var host = Create(exiting: () => throw new InvalidOperationException("x"));
        host.Start();
        Assert.Null(Record.Exception(() => _lifecycle.FireExiting()));
        Assert.False(host.IsStarted);
        Assert.Equal(0, _lifecycle.ApplicationSubscriptionsActive);
    }

    [Fact]
    public async Task Dispose_IsIdempotentAndThreadSafe()
    {
        var host = Create(pushed: () => { });
        host.Start();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();

        var tasks = new List<Task>();
        for (var i = 0; i < 8; i++)
        {
            tasks.Add(Task.Run(host.Dispose));
        }

        await Task.WhenAll(tasks);
        Assert.Equal(0, _lifecycle.DefinitionSubscriptionsActive);
        Assert.Equal(0, _lifecycle.ApplicationSubscriptionsActive);
    }

    [Fact]
    public void Dispose_RemovesOwnedTokenFile_OnlyWhenItStillMatches()
    {
        var tokenPath = _options.ResolveSessionTokenFilePath();

        File.WriteAllText(tokenPath, "MINE");
        var mine = Create(auth: _ => new BridgeResolvedLaunchAuth(0, "MINE", false, BridgeAuthSource.SessionTokenFile, tokenPath, "MINE"));
        Assert.True(mine.Start());
        mine.Dispose();
        Assert.False(File.Exists(tokenPath));

        File.WriteAllText(tokenPath, "MINE");
        var other = Create(auth: _ => new BridgeResolvedLaunchAuth(0, "MINE", false, BridgeAuthSource.SessionTokenFile, tokenPath, "MINE"));
        Assert.True(other.Start());
        File.WriteAllText(tokenPath, "NEWER-INSTANCE");
        other.Dispose();
        Assert.True(File.Exists(tokenPath));
        Assert.Equal("NEWER-INSTANCE", File.ReadAllText(tokenPath));
    }

    // ------------------------------------------------------------------ RunOnGameThreadAsync

    private static string Err(string e) => "ERR:" + e;

    [Fact]
    public async Task RunOnGameThread_ReturnsError_WhenNotReady()
    {
        var host = Create();
        host.Start();
        var r = await host.RunOnGameThreadAsync(() => "ok", Err, CancellationToken.None);
        Assert.Equal("ERR:SE2 runtime is not ready yet.", r);
    }

    [Fact]
    public async Task RunOnGameThread_RunsWorkOnDispatcher_AndReturnsResult()
    {
        var host = Create();
        host.Start();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();

        var task = host.RunOnGameThreadAsync(() => "ok", Err, CancellationToken.None);
        Assert.False(task.IsCompleted);
        _dispatcher.RunImmediate();
        Assert.Equal("ok", await task);
    }

    [Fact]
    public async Task RunOnGameThread_MapsWorkExceptionToError()
    {
        var host = Create();
        host.Start();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();

        var task = host.RunOnGameThreadAsync<string>(() => throw new InvalidOperationException("kaboom"), Err, CancellationToken.None);
        _dispatcher.RunImmediate();
        Assert.Equal("ERR:InvalidOperationException: kaboom", await task);
    }

    [Fact]
    public async Task RunOnGameThread_ReportsUnavailableQueue()
    {
        var host = Create();
        host.Start();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();
        _dispatcher.Available = false;

        var r = await host.RunOnGameThreadAsync(() => "ok", Err, CancellationToken.None);
        Assert.Equal("ERR:VRageCore.UpdateQueue unavailable.", r);
    }

    [Fact]
    public async Task RunOnGameThread_Timeout_ReportsTimeout_AndLateWorkNeverRuns()
    {
        var host = Create();
        host.Start();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();

        var ran = false;
        var r = await host.RunOnGameThreadAsync(() => { ran = true; return "late"; }, Err, CancellationToken.None, timeoutSeconds: 1);
        Assert.Equal("ERR:Timed out waiting for SE2 game-thread execution.", r);

        _dispatcher.RunImmediate(); // the game thread finally catches up
        Assert.False(ran);
    }

    [Fact]
    public async Task RunOnGameThread_CallerCancel_ReportsCancel_AndLateWorkNeverRuns()
    {
        var host = Create();
        host.Start();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();

        using var cts = new CancellationTokenSource();
        var ran = false;
        var task = host.RunOnGameThreadAsync(() => { ran = true; return "late"; }, Err, cts.Token);
        await cts.CancelAsync();

        Assert.Equal("ERR:Request was canceled before the SE2 game thread ran it.", await task);
        _dispatcher.RunImmediate();
        Assert.False(ran);
    }

    [Fact]
    public async Task RunOnGameThread_WorkQueuedBeforeDispose_IsSkippedAfterDispose()
    {
        var host = Create();
        host.Start();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();

        var ran = false;
        var task = host.RunOnGameThreadAsync(() => { ran = true; return "x"; }, Err, CancellationToken.None, timeoutSeconds: 1);
        host.Dispose();
        _dispatcher.RunImmediate();

        var r = await task;
        Assert.StartsWith("ERR:", r, StringComparison.Ordinal);
        Assert.False(ran);
    }

    [Fact]
    public async Task RunOnGameThreadAsync_AsyncWork_HappyPath()
    {
        var host = Create();
        host.Start();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();

        var task = host.RunOnGameThreadAsync(
            async _ =>
            {
                await Task.Yield();
                return "async-ok";
            },
            Err,
            CancellationToken.None);

        Assert.False(task.IsCompleted);
        _dispatcher.RunImmediate();
        Assert.Equal("async-ok", await task);
    }

    [Fact]
    public async Task RunOnGameThreadAsync_AsyncWork_MapsAsyncExceptionToError()
    {
        var host = Create();
        host.Start();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();

        var task = host.RunOnGameThreadAsync<string>(
            async _ =>
            {
                await Task.Yield();
                throw new InvalidOperationException("async-kaboom", new ArgumentException("inner"));
            },
            Err,
            CancellationToken.None);

        _dispatcher.RunImmediate();
        Assert.Equal("ERR:InvalidOperationException: async-kaboom", await task);
    }

    [Fact]
    public async Task RunOnGameThreadAsync_AsyncWork_TimeoutAndCancelAndDispose()
    {
        var host = Create();
        host.Start();
        _lifecycle.FireReady();
        _dispatcher.RunImmediate();

        // 1. Timeout while async task never completes
        var observedWorkToken = CancellationToken.None;
        var tcsNever = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeoutTask = host.RunOnGameThreadAsync(
            ct =>
            {
                observedWorkToken = ct;
                return tcsNever.Task;
            },
            Err,
            CancellationToken.None,
            timeoutSeconds: 1);
        _dispatcher.RunImmediate();
        Assert.Equal("ERR:Timed out waiting for SE2 game-thread execution.", await timeoutTask);
        Assert.True(observedWorkToken.IsCancellationRequested);

        // 2. Caller cancel before execution
        using var cts = new CancellationTokenSource();
        var ran = false;
        var cancelTask = host.RunOnGameThreadAsync(
            async _ =>
            {
                ran = true;
                await Task.Yield();
                return "late";
            },
            Err,
            cts.Token);
        await cts.CancelAsync();
        Assert.Equal("ERR:Request was canceled before the SE2 game thread ran it.", await cancelTask);
        _dispatcher.RunImmediate();
        Assert.False(ran);

        // 3. Host dispose before execution skips work
        var ranAfterDispose = false;
        var disposeTask = host.RunOnGameThreadAsync(
            async _ =>
            {
                ranAfterDispose = true;
                await Task.Yield();
                return "late";
            },
            Err,
            CancellationToken.None,
            timeoutSeconds: 10);
        host.Dispose();
        _dispatcher.RunImmediate();
        Assert.StartsWith("ERR:", await disposeTask, StringComparison.Ordinal);
        Assert.False(ranAfterDispose);
    }

    public void Dispose()
    {
        foreach (var h in _hosts)
        {
            h.Dispose();
        }

        Occupied.Release();
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>Holds a loopback port busy so server.Start() fails deterministically.</summary>
    private static class Occupied
    {
        private static readonly System.Net.Sockets.TcpListener Listener = Create();

        public static int Port => ((System.Net.IPEndPoint)Listener.LocalEndpoint).Port;

        private static System.Net.Sockets.TcpListener Create()
        {
            var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            l.ExclusiveAddressUse = true;
            l.Start();
            return l;
        }

        public static void Release()
        {
            // Intentionally kept for the test process lifetime; other tests may still share the port.
        }
    }
}
