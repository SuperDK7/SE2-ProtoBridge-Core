namespace SE2ProtoBridgeCore;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Thin Space Engineers 2 facade over <see cref="BridgeHostCore"/> (all logic and tests live there).
/// </summary>
/// <remarks>
/// <b>Breaking change in kit v2:</b> the constructor no longer starts anything. Create the host, assign it to your
/// plugin field, and only then call <see cref="Start"/>; otherwise a fast HTTP request or a late-load ready callback
/// can reach your plugin before its fields exist.
/// <code>
/// _host = new Se2PluginLifecycleHost(Options, HandleRouteAsync, OnGameReady, OnDefinitionSetPushed, OnBeforeDefinitionSetPopped, OnApplicationExiting);
/// _host.Start();
/// </code>
/// </remarks>
internal sealed class Se2PluginLifecycleHost : IDisposable
{
    private static readonly Se2GameRuntime Runtime = new();

    private readonly BridgeHostCore _core;

    public Se2PluginLifecycleHost(
        BridgeCoreOptions options,
        Func<BridgeHttpRequest, CancellationToken, Task<BridgeHttpResponse>> routeHandler,
        Action? onGameReadyOnGameThread = null,
        Action? onDefinitionSetPushed = null,
        Action? onBeforeDefinitionSetPopped = null,
        Action? onApplicationExiting = null)
    {
        _core = new BridgeHostCore(
            options,
            routeHandler,
            lifecycle: Runtime,
            dispatcher: Runtime,
            onGameReadyOnGameThread,
            onDefinitionSetPushed,
            onBeforeDefinitionSetPopped,
            onApplicationExiting);
    }

    public bool IsStarted => _core.IsStarted;

    public bool IsGameReady => _core.IsGameReady;

    public int BoundPort => _core.BoundPort;

    public BridgeAuthSource AuthSource => _core.AuthSource;

    /// <summary>Starts the bridge. Returns <c>false</c> in SE2's early bootstrapper pass (host stays inert) or on failure.</summary>
    public bool Start() => _core.Start();

    public Task<T> RunOnGameThreadAsync<T>(Func<T> work, Func<string, T> onError, CancellationToken ct, int timeoutSeconds = 10) =>
        _core.RunOnGameThreadAsync(work, onError, ct, timeoutSeconds);

    public Task<T> RunOnGameThreadAsync<T>(Func<CancellationToken, Task<T>> work, Func<string, T> onError, CancellationToken ct, int timeoutSeconds = 10) =>
        _core.RunOnGameThreadAsync(work, onError, ct, timeoutSeconds);

    public static bool TryEnqueueOnGameThread(Action action) => Runtime.TryEnqueue(action);

    public static bool TryEnqueueOnGameThreadDelayed(Action action, TimeSpan delay) => Runtime.TryEnqueueDelayed(action, delay);

    public static string? TryGetAppDataPath() => Se2GameRuntime.TryGetAppDataPath();

    public void Dispose() => _core.Dispose();
}
