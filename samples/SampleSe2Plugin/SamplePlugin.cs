namespace SampleSe2Plugin;

using System;
using System.Threading;
using System.Threading.Tasks;
using Keen.VRage.Core.Plugins;
using SE2ProtoBridgeCore;

/// <summary>
/// Minimal Space Engineers 2 <see cref="IPlugin"/> demonstrating source-only consumption of
/// <c>SE2-ProtoBridge-Core</c> with zero extra runtime DLLs and zero Keen DLL output leakage.
/// </summary>
public sealed class SampleSe2BridgePlugin : IPlugin, IDisposable
{
    private static readonly BridgeCoreOptions Options = new()
    {
        AppDataFolderName = "SE2 Sample Bridge",
        EnvPrefix = "SE2_SAMPLE_BRIDGE",
        DefaultPort = 58499,
        LogFileName = "sample-bridge.log"
    };

    private readonly Se2PluginLifecycleHost _host;
    private readonly VanillaDefinitionSnapshotStore _snapshots = new();

    public SampleSe2BridgePlugin()
    {
        _host = new Se2PluginLifecycleHost(
            options: Options,
            routeHandler: HandleRouteAsync,
            onGameReadyOnGameThread: OnGameReady,
            onDefinitionSetPushed: OnDefinitionSetPushed,
            onBeforeDefinitionSetPopped: OnBeforeDefinitionSetPopped,
            onApplicationExiting: OnApplicationExiting);

        // Start only AFTER the field is assigned: the host may call back into this plugin immediately
        // (an HTTP request, a late-load ready callback). In SE2's early bootstrapper pass Start() is a no-op.
        _host.Start();
    }

    private void OnGameReady()
    {
        var scene = Se2SceneDiscoveryHelpers.TryResolveGameCoreScene();
        var server = Se2SceneDiscoveryHelpers.TryGetActiveServerSession(scene);
        BridgeDiagnosticsLogger.Info("SamplePlugin", $"Ready (hasServerSession={server is not null}).");
    }

    private void OnDefinitionSetPushed() =>
        BridgeDiagnosticsLogger.Info("SamplePlugin", "DefinitionSetPushed observed.");

    private void OnBeforeDefinitionSetPopped()
    {
        _ = _snapshots.RestoreAll();
        BridgeDiagnosticsLogger.Info("SamplePlugin", "Restored snapshots before definition set pop.");
    }

    private void OnApplicationExiting() => _ = _snapshots.RestoreAll();

    private Task<BridgeHttpResponse> HandleRouteAsync(BridgeHttpRequest request, CancellationToken ct)
    {
        if (request.Method == "GET" && request.Path == "/health")
        {
            return Task.FromResult(BridgeHttpResponse.Json(200, "OK", new
            {
                status = "ok",
                plugin = "SampleSe2Plugin",
                kitVersion = BridgeCoreInfo.Version,
                gameReady = _host.IsGameReady,
                port = _host.BoundPort,
                authSource = _host.AuthSource.ToString(),
                logPath = BridgeDiagnosticsLogger.CurrentLogPath,
                appDataPath = Se2PluginLifecycleHost.TryGetAppDataPath()
            }));
        }

        if (request.Method == "GET" && request.Path == "/api/v1/session")
        {
            return _host.RunOnGameThreadAsync(
                work: () =>
                {
                    var scene = Se2SceneDiscoveryHelpers.TryResolveGameCoreScene();
                    var client = Se2SceneDiscoveryHelpers.TryGetActiveClientSession(scene);
                    var server = Se2SceneDiscoveryHelpers.TryGetActiveServerSession(scene);
                    return BridgeHttpResponse.Json(200, "OK", new
                    {
                        ok = true,
                        hasClientSession = client is not null,
                        hasServerSession = server is not null,
                        snapshotted = _snapshots.Count
                    });
                },
                onError: err => BridgeHttpResponse.ServiceUnavailable(err),
                ct: ct);
        }

        return Task.FromResult(BridgeHttpResponse.NotFound());
    }

    public void Dispose() => _host.Dispose();
}
