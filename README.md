# SE2-ProtoBridge-Core

A **source-only, zero-DLL-collision** core kit for building standalone `net9.0` `IPlugin` loopback bridges for **Space Engineers 2** companion tools.

> **Windows desktop only** (Steam SE2). **Status:** v2.1.0 (released). Hardened, unit-tested, and **live-verified through SE2 build `4.1.1.84` ("Grenades, Grids & Jetpacks", 2026-12-07; full 8/8 acceptance on `4.0.0.3169`, 2026-12-05)** — see [docs/TESTING_AND_VERIFICATION.md](docs/TESTING_AND_VERIFICATION.md).

📚 **Documentation:** start at [docs/README.md](docs/README.md). For SE2 engine pitfalls & hard-won lessons, read [docs/SE2_PROTO_BRIDGE_GUIDE.md](docs/SE2_PROTO_BRIDGE_GUIDE.md). AI agents must read [AGENTS.md](AGENTS.md) and [docs/DOS_AND_DONTS.md](docs/DOS_AND_DONTS.md) first.

---

## Why Source-Only?

If two SE2 plugins are loaded into one `SpaceEngineers2.exe` and each ships its own `SE2ProtoBridge.Core.dll` at a different version, .NET loads the first it sees and the second plugin can crash with `MissingMethodException` or `FileLoadException`.

**This kit avoids that completely:**
- All shared types are **`internal`** under `namespace SE2ProtoBridgeCore`.
- Consumers import `build/SE2ProtoBridgeCore.props` and `build/SE2ProtoBridgeCore.targets` directly from GitHub (git submodule or sibling path — no NuGet packages anywhere in the repo).
- MSBuild compiles the shared `.cs` files directly into **your plugin's own DLL**: zero extra runtime DLLs, zero assembly-version collisions, zero Keen/`VRage*`/`Game2*` DLLs copied to output (`<Private>false</Private>`).

## What's included

### Pure core — `src/Core/` (zero Keen references; unit-tested without the game)
| File | Purpose |
|---|---|
| `BridgeCoreOptions.cs` | Port, env prefix, AppData folder, file names, limits; `Validate()` |
| `BridgeTokenStore.cs` | **4-tier fail-closed auth**: `<PREFIX>_TOKEN` env → one-shot `bridge-session.json` Steam-relaunch handoff → explicit `<PREFIX>_ALLOW_UNAUTHENTICATED` opt-in → plugin-owned `bridge.token` (user-only DACL, 256-bit) |
| `BridgePluginRegistry.cs` | **Multi-plugin co-launch registry**: user-only DACL `%LocalAppData%\SE2-ProtoBridge\plugins.json`, named-mutex updates, port-collision-aware `-plugins:<A.dll>;<B.dll>` resolution |
| `BridgeHttpWireProtocol.cs` | Strict HTTP/1.1 framing, security-header rules, fixed + chunked bodies, Host/media-type/Bearer helpers |
| `BridgeLoopbackServer.cs` | `127.0.0.1` raw-socket server: 401/403/415/413/417/500/503, concurrency cap, lingering close, non-blocking `Stop()` |
| `BridgeHostCore.cs` + `GameRuntimeAbstractions.cs` | Engine-agnostic host: lifecycle, ready-once, definition-set subscriptions with retry, game-thread dispatch |
| `BridgeEventBinder.cs` | Reflection event binding for 0/1/2-argument handlers; loud on failure; instance-safe unsubscribe |
| `VanillaDefinitionSnapshotStore.cs`, `BridgeReflectionHelpers.cs` | Snapshot-before-mutate with rollback and guaranteed restore; base-class-aware reflection |
| `BridgeDiagnosticsLogger.cs`, `BridgeCoreInfo.cs` | Rolling log that never throws; kit version |

### SE2 adapters — `src/Se2/` (compile only with a local Steam SE2)
| File | Purpose |
|---|---|
| `Se2GameRuntime.cs` | The only Keen-touching host adapter (`VRageCore`, `DefinitionManager`, `UpdateQueue`) |
| `Se2PluginLifecycleHost.cs` | Facade: `new` → assign → `Start()`; bootstrapper guard; `RunOnGameThreadAsync` |
| `Se2SceneDiscoveryHelpers.cs` | `GameCoreScene`, sessions, components, entity/grid helpers |
| `Se2VRageTaskHelpers.cs` | Adapters for Keen's own `Task` / `Task<T>` |

## Quick start

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <TargetFramework>net9.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
  </PropertyGroup>
  <Import Project="..\..\SE2-ProtoBridge-Core\build\SE2ProtoBridgeCore.props" />
  <Import Project="..\..\SE2-ProtoBridge-Core\build\SE2ProtoBridgeCore.targets" />
</Project>
```

```csharp
_host = new Se2PluginLifecycleHost(Options, HandleRouteAsync, OnGameReady);
_host.Start();   // after the field is assigned; a no-op in SE2's bootstrapper pass
```

Full recipe: [docs/CONSUMING.md](docs/CONSUMING.md). Sample: [samples/SampleSe2Plugin](samples/SampleSe2Plugin/SamplePlugin.cs).

## Build & verify

```powershell
./build.ps1                                                         # tests + sample build + "no Keen/extra DLLs in output" check
dotnet run --project tests/SE2ProtoBridgeCore.Tests -c Release      # unit tests only (no game, zero external packages)
dotnet build samples/SampleSe2Plugin/SampleSe2Plugin.csproj -c Release   # compiles adapters against the local Steam install
```

Requirements: .NET SDK (see `global.json`), C# 13 / `net9.0` target, Steam Space Engineers 2 installed (only for the adapters/sample).

## License
MIT. Plugins built with the kit must remain free and must not be uploaded to Steam Workshop / mod.io or monetised without Keen's written agreement (SE2 EULA §9A). Not affiliated with Keen Software House.
