# Consuming the Kit — Building a Plugin on SE2-ProtoBridge-Core

> Windows only. C# 13 / `net9.0`. Read [ARCHITECTURE.md](ARCHITECTURE.md) first for the model; this page is the recipe.

## 1. Project file

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <TargetFramework>net9.0</TargetFramework>
    <LangVersion>13.0</LangVersion>
    <Nullable>enable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
  </PropertyGroup>

  <!-- Path to the kit: git submodule or sibling folder. Pin it to a tag/commit. -->
  <Import Project="..\..\SE2-ProtoBridge-Core\build\SE2ProtoBridgeCore.props" />

  <!-- Add Keen references your plugin needs beyond the five base ones. Always Private=false. -->
  <ItemGroup Condition="Exists('$(SE2Game2Dir)\Game2.Client.dll')">
    <Reference Include="Game2.Client">
      <HintPath>$(SE2Game2Dir)\Game2.Client.dll</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>

  <Import Project="..\..\SE2-ProtoBridge-Core\build\SE2ProtoBridgeCore.targets" />
</Project>
```

Rules: keep `ImplicitUsings` disabled (Keen ships its own `Task` type); never copy Keen DLLs to output; after building, verify the output folder contains no `VRage*` / `Game2*` / `SpaceEngineers2*`. Remove any same-named types your plugin already defines (`BridgeTokenStore`, `BridgeLoopbackServer`, …) so they do not shadow the kit's types.

## 2. Options

```csharp
private static readonly BridgeCoreOptions Options = new()
{
    AppDataFolderName = "My Plugin",        // %LocalAppData%\My Plugin\
    EnvPrefix = "MY_PLUGIN",                // MY_PLUGIN_PORT / _TOKEN / _ALLOW_UNAUTHENTICATED
    DefaultPort = 58423,                    // choose a free port unique to your plugin
    LogFileName = "my-plugin.log",
    MaxBodyBytes = 4 * 1024 * 1024,
};
```
`Validate()` runs inside `Start()`; invalid options stop the host and log an error.

## 3. Plugin skeleton

```csharp
public sealed class MyPlugin : IPlugin, IDisposable
{
    private readonly Se2PluginLifecycleHost _host;

    public MyPlugin()
    {
        _host = new Se2PluginLifecycleHost(
            Options,
            HandleRouteAsync,
            onGameReadyOnGameThread: OnGameReady,
            onDefinitionSetPushed: OnDefinitionSetPushed,
            onBeforeDefinitionSetPopped: OnBeforeDefinitionSetPopped,
            onApplicationExiting: OnApplicationExiting);

        // Assign first, THEN start: the host may call back into this object immediately.
        // In SE2's bootstrapper pass Start() is a no-op returning false.
        _host.Start();
    }

    public void Dispose() => _host.Dispose();
}
```

Callbacks:

| Callback | Thread | Use for |
|---|---|---|
| `onGameReadyOnGameThread` | game thread, once | initial engine reads, start timed loops |
| `onDefinitionSetPushed` | engine event thread | invalidate caches; keep it fast and non-throwing |
| `onBeforeDefinitionSetPopped` | engine event thread | `RestoreAll()` snapshots before definitions disappear |
| `onApplicationExiting` | engine | restore snapshots, stop loops. The host then disposes itself |

Exceptions in callbacks are logged and swallowed; they never propagate into the engine.

## 4. Routes

```csharp
private Task<BridgeHttpResponse> HandleRouteAsync(BridgeHttpRequest request, CancellationToken ct)
{
    if (request is { Method: "GET", Path: "/health" })
    {
        return Task.FromResult(BridgeHttpResponse.Json(200, "OK", new
        {
            status = "ok", gameReady = _host.IsGameReady, port = _host.BoundPort,
        }));
    }

    if (request is { Method: "GET", Path: "/api/v1/session" })
    {
        return _host.RunOnGameThreadAsync(
            work: () =>
            {
                var scene = Se2SceneDiscoveryHelpers.TryResolveGameCoreScene();
                var session = Se2SceneDiscoveryHelpers.TryGetActiveServerSession(scene);
                return BridgeHttpResponse.Json(200, "OK", new { ok = true, inWorld = session is not null });
            },
            onError: BridgeHttpResponse.ServiceUnavailable,   // 503 + Retry-After: 1
            ct: ct);
    }

    return Task.FromResult(BridgeHttpResponse.NotFound());
}
```

Guidance:
- The server has already authenticated and validated the request; **you** parse `request.Body` and validate its content (return `400`).
- Everything that touches the engine goes through `RunOnGameThreadAsync`.
- Return `BridgeHttpResponse.ServiceUnavailable(...)` for "not ready"; never fall back to engine access on the HTTP thread.
- Pass your own `JsonSerializerOptions` to `BridgeHttpResponse.Json(…, options)` if you need a specific wire contract.
- `ExtraHeaders` must be complete `Name: value` lines (CRLF-separated); framing headers are rejected.

## 5. Timed loops

```csharp
private void Tick()
{
    // ... engine work ...
    Se2PluginLifecycleHost.TryEnqueueOnGameThreadDelayed(Tick, TimeSpan.FromMilliseconds(500)); // never zero
}
```
Start the first tick from `OnGameReady`; stop re-enqueueing once you are disposed.

## 6. Mutating Keen definitions

```csharp
private readonly VanillaDefinitionSnapshotStore _snapshots = new();

void Apply(object definition)
{
    _snapshots.SnapshotAndSet(definition, "MaxAngleDeviation", 0.0025f);   // base-class private setters are fine
    _snapshots.RegisterPostRestoreAction("reload-trees", ReloadTrees);     // one-shot; re-register after each restore
}

void OnBeforeDefinitionSetPopped() => LogResult(_snapshots.RestoreAll());   // also on reset and exit
```
Check `SnapshotRestoreResult.FailedRestores`; failed entries stay in the store and are retried on the next `RestoreAll()`.

## 7. Authentication from the desktop side

The launcher passes the token and port through environment variables **and** writes the handoff before starting SE2; a standalone launch is authenticated by `bridge.token`. Writing the handoff from a launcher:

```csharp
// Compile src/Core/BridgeTokenStore.cs + BridgeCoreOptions.cs into your launcher (pure Core; no Keen), or write the JSON yourself:
// {"port":58423,"bearerToken":"<token>","issuedUtc":"2026-01-01T00:00:00+00:00"}  -> %LocalAppData%\<AppDataFolderName>\bridge-session.json
BridgeTokenStore.WriteLaunchHandoff(Options, port: 58423, bearerToken: token);
// delete it again if Process.Start fails: BridgeTokenStore.DeleteLaunchHandoff(Options)
```
Client rules: [SECURITY.md](SECURITY.md) §6.

## 8. Checklist before shipping a plugin
- [ ] Builds with 0 warnings; output has no Keen DLLs.
- [ ] `Start()` called after the host field is assigned.
- [ ] No engine access outside `RunOnGameThreadAsync` / `UpdateQueue`; no zero-delay re-enqueue.
- [ ] Every definition mutation goes through the snapshot store; restore on pop, reset and exit.
- [ ] The in-game acceptance checklist ([TESTING_AND_VERIFICATION.md](TESTING_AND_VERIFICATION.md) §5) passes for your plugin.
- [ ] Free and MIT; not uploaded to Workshop/mod.io.
