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

## 7. Desktop launcher: authentication & multi-plugin co-launch

### 7.1 Compiling pure `src/Core` helpers into a desktop launcher

Desktop companion apps (WPF, WinUI, Avalonia, CLI) can compile the pure `src/Core/*.cs` helpers (`BridgeCoreOptions`, `BridgeTokenStore`, `BridgePluginRegistry`) directly into their launcher assembly with **zero Keen references**:

```xml
<PropertyGroup>
  <SE2ProtoBridgeIncludeSe2Adapters>false</SE2ProtoBridgeIncludeSe2Adapters>
  <SE2ProtoBridgeValidateSe2Install>false</SE2ProtoBridgeValidateSe2Install>
</PropertyGroup>
<Import Project="..\..\SE2-ProtoBridge-Core\build\SE2ProtoBridgeCore.props" />
<Import Project="..\..\SE2-ProtoBridge-Core\build\SE2ProtoBridgeCore.targets" />
```

### 7.2 Registering on app startup (`BridgePluginRegistry`)

On companion app startup, register (or update) your `IPlugin` `.dll` in the shared, user-only DACL-protected manifest (`%LocalAppData%\SE2-ProtoBridge\plugins.json`):

```csharp
// Run once during companion app startup (thread/process-safe via Local\SE2ProtoBridge_PluginRegistry mutex):
BridgePluginRegistry.RegisterOrUpdatePlugin(
    pluginId: "SE2CombatDirectorBridge",
    appName: "SE2 Combat Director",
    dllPath: myPluginDllPath,           // rooted local .dll path (no ';', '"', '..', or UNC paths)
    defaultPort: Options.DefaultPort);  // e.g. 58422 (Grid Design Studio uses 58421)
```

Optional settings/uninstall hooks:
- Toggle co-launch participation without deleting the entry: `BridgePluginRegistry.SetPluginEnabled("SE2CombatDirectorBridge", enabled: false);`
- Clean up during uninstallation: `BridgePluginRegistry.UnregisterPlugin("SE2CombatDirectorBridge");`
- Inspect all registered companions (with live `DllExists` status): `BridgePluginRegistry.GetRegisteredPlugins();`
- For MVVM / DI services, inject `IBridgePluginRegistry` (`DefaultBridgePluginRegistry.Instance` or `new DefaultBridgePluginRegistry(logger: appLogger)`).

### 7.3 Launching SE2 with all registered plugins + handoff auth

Whenever *any* companion app launches `SpaceEngineers2.exe`, it sets its own `<PREFIX>_TOKEN` environment variable + one-shot `bridge-session.json` handoff **and** resolves all enabled, existing peer `.dll`s into SE2's semicolon-delimited `-plugins:` switch:

```csharp
var token = BridgeTokenStore.GenerateRandomToken();
BridgeTokenStore.WriteLaunchHandoff(Options, port: Options.DefaultPort, bearerToken: token);

var pluginDlls = BridgePluginRegistry.ResolveLaunchPluginDllPaths(
    primaryPluginDllPath: myPluginDllPath,
    primaryPort: Options.DefaultPort);  // primary is ALWAYS first; missing/disabled/port-colliding peers skipped

var psi = new ProcessStartInfo
{
    FileName = se2ExePath,
    Arguments = BridgePluginRegistry.FormatSe2PluginsArgument(pluginDlls), // "-plugins:C:\...\My.dll;C:\...\Peer.dll"
    UseShellExecute = false,
};
psi.Environment[Options.PortEnvironmentVariable] = Options.DefaultPort.ToString(CultureInfo.InvariantCulture);
psi.Environment[Options.TokenEnvironmentVariable] = token;

try
{
    Process.Start(psi);
}
catch
{
    BridgeTokenStore.DeleteLaunchHandoff(Options);
    throw;
}
```

### 7.4 How co-launched peer plugins authenticate automatically

1. **Primary plugin (the app that clicked "Launch SE2"):** Process #1 authenticates via **Tier 1 (`Env`)** (`<PREFIX>_TOKEN`) and leaves its `bridge-session.json` untouched; Steam's relaunched Process #2 consumes and deletes `bridge-session.json` via **Tier 2 (`HandoffFile`)**.
2. **Co-launched peer plugins:** No `<PEER_PREFIX>_TOKEN` env var or `bridge-session.json` handoff exists for them, so `BridgeTokenStore.ResolveLaunchAuth` automatically enters **Tier 4 (`SessionTokenFile`)** — each peer plugin generates its own 256-bit token and writes its own user-only DACL-protected `%LocalAppData%\<PeerAppDataFolder>\bridge.token`.
3. **Mid-game companion open/close:** Users can open, close, and reopen any registered companion desktop app mid-session without restarting SE2 or editing Steam Launch Options. Each peer desktop app auto-discovers its own `bridge.token` (following [SECURITY.md](SECURITY.md) §6 rules 4–5) and connects immediately.

### 7.5 UX contract when `SpaceEngineers2.exe` is already running

SE2's `PluginHost.LoadPlugins` parses `-plugins:` **once at process startup** (plugins cannot be hot-injected into an already-running game). Companion apps must handle the first-install edge case cleanly:

1. Still call `BridgePluginRegistry.RegisterOrUpdatePlugin(...)` immediately when the companion app opens so `plugins.json` records the new `.dll`.
2. If your initial `/health` probe fails to connect (`HttpRequestException` / connection refused) **and** a `SpaceEngineers2` process is currently running, display a clear one-time notice:
   > *"Space Engineers 2 is already running without `<AppName>`'s bridge plugin loaded. Restart Space Engineers 2 once (from `<AppName>` or any companion app) to co-load all registered bridge plugins."*
3. From the next SE2 launch onward, *every* companion app using `BridgePluginRegistry` will automatically co-launch the new plugin.

Client security rules: [SECURITY.md](SECURITY.md) §6.

## 8. Checklist before shipping a plugin
- [ ] Builds with 0 warnings; output has no Keen DLLs.
- [ ] `Start()` called after the host field is assigned.
- [ ] No engine access outside `RunOnGameThreadAsync` / `UpdateQueue`; no zero-delay re-enqueue.
- [ ] Every definition mutation goes through the snapshot store; restore on pop, reset and exit.
- [ ] Desktop launcher registers its `.dll` via `BridgePluginRegistry.RegisterOrUpdatePlugin` on startup, launches SE2 with `ResolveLaunchPluginDllPaths` + `FormatSe2PluginsArgument`, and prompts for a one-time SE2 restart if SE2 is already running without the plugin loaded.
- [ ] The in-game acceptance checklist ([TESTING_AND_VERIFICATION.md](TESTING_AND_VERIFICATION.md) §5) passes for your plugin.
- [ ] Free and MIT; not uploaded to Workshop/mod.io.
