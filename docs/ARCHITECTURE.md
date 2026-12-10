# Architecture — How SE2-ProtoBridge-Core Works

> **Scope:** the contract of the kit as of **v2.1.0**. Windows only.

## 1. Goals and non-goals

**Goals**
- One shared, tested implementation of the loopback bridge plumbing for every SE2 plugin.
- **Zero** extra runtime DLLs and **zero** assembly-version collisions when several plugins run in one `SpaceEngineers2.exe`.
- Fail-closed security by default; the plugin must never destabilise the game (logging and cleanup never throw).

**Non-goals**
- GitHub-only source distribution (not a NuGet package, zero external package dependencies anywhere in the repo, no runtime DLL).
- No desktop/WPF client library (each app keeps its own; the *client contract* is documented in [SECURITY.md](SECURITY.md) §6).
- No app-specific logic (blueprints, NPC patching, catalogs). Those stay in each plugin.
- No Harmony / IL patching. No Linux/macOS.

## 2. Delivery model — source-only

```mermaid
flowchart LR
    subgraph Core["SE2-ProtoBridge-Core (this repo)"]
        P["build/SE2ProtoBridgeCore.props"]
        T["build/SE2ProtoBridgeCore.targets"]
        C["src/Core/*.cs  (pure)"]
        S["src/Se2/*.cs  (Keen adapters)"]
    end
    subgraph Plugin["Consuming plugin .csproj"]
        I1["Import props"]
        I2["Import targets"]
        A["Plugin assembly (net9.0)<br/>= plugin code + compiled Core + compiled Se2"]
    end
    P --> I1
    T --> I2
    I2 -->|"Compile Include (linked)"| C
    I2 -->|"Compile Include (linked)"| S
    C --> A
    S --> A
    K["Local Steam SE2 Game2\\*.dll<br/>Private=false"] -.->|"reference only"| A
```

- Every type is `internal` under `namespace SE2ProtoBridgeCore`.
- Consequence: each plugin owns **its own copy** of every class, including **static state** (`BridgeDiagnosticsLogger` path, etc.). State is *not* shared between plugins; that is intentional and is why collisions cannot happen.
- Consequence: a type named `BridgeTokenStore` in your plugin's namespace **shadows** the kit's type silently. Delete any duplicate local types when adopting the kit.
- Optional DI abstractions (`IBridgeLogger` / `StaticBridgeLoggerAdapter`, `IBridgeTokenStore` / `DefaultBridgeTokenStore`) are accepted by `BridgeHostCore` and `BridgeLoopbackServer` with non-breaking defaults so tests and hosts can inject isolated dependencies without mutating process-global state.
- The minimum toolchain for consumers is **C# 13 / .NET 9 runtime target** (`Lock`, collection expressions are used; `LangVersion=13.0` is enforced on both the tests and `SampleSe2Plugin`, and `global.json` pins `9.0.100` with `rollForward: latestMajor`).

### MSBuild properties (`build/SE2ProtoBridgeCore.props` & `.targets`)

| Property | Default | Meaning |
|---|---|---|
| `SE2ProtoBridgeIncludeCore` | `true` | Compile `src/Core/*.cs` |
| `SE2ProtoBridgeIncludeSe2Adapters` | `true` | Compile `src/Se2/*.cs` (needs Keen references) |
| `SE2ProtoBridgeValidateSe2Install` | = IncludeSe2Adapters | Fail the build if required Keen assemblies (`VRage.Core.dll`, and when `SE2ProtoBridgeIncludeBaseKeenRefs=true`, all 5 base Keen DLLs) are missing |
| `SE2ProtoBridgeIncludeBaseKeenRefs` | = IncludeSe2Adapters | Add the five base Keen references (all `Private=false`) |
| `SE2InstallDir` | `C:\Program Files (x86)\Steam\steamapps\common\SpaceEngineers2` | Steam install root (never committed or vendored) |
| `SE2Game2Dir` | `$(SE2InstallDir)\Game2` | Folder containing the managed Keen DLLs |
| `TreatWarningsAsErrors` | `true` unless `SE2ProtoBridgeLenientWarnings=true` | Explicit strict warning gate (SDK pre-defines `false`, so props set it directly unless opted out) |
| `AnalysisLevel`, `Deterministic`, `CopyLocalLockFileAssemblies=false`, `ProduceReferenceAssembly=false` | set if empty | Hygiene defaults |

`SE2ProtoBridgeCore.targets` also verifies via `ValidateSE2ProtoBridgePropsImported` (`BeforeBuild`) that `SE2ProtoBridgeCore.props` was imported before `.targets`.

Base Keen references (all `<Private>false</Private>`): `VRage.Core`, `VRage.Library`, `VRage.Core.Game`, `VRage.DCS`, `Game2.Simulation`. A plugin that needs more (`VRage.Game`, `Game2.Client`, `VRage.AI`, `VRage.Physics`, `VRage.Voxels`, …) adds its own references, also `Private=false`.

## 3. Layers

```mermaid
flowchart TB
    subgraph SE2["src/Se2  (compiles only with Steam SE2 installed)"]
        H["Se2PluginLifecycleHost"]
        D["Se2SceneDiscoveryHelpers"]
        V["Se2VRageTaskHelpers"]
    end
    subgraph CORE["src/Core  (pure; unit-tested with no game)"]
        HC["BridgeHostCore"]
        O["BridgeCoreOptions"]
        TS["BridgeTokenStore"]
        PR["BridgePluginRegistry"]
        FH["BridgeFileHelpers"]
        SV["BridgeLoopbackServer"]
        RV["BridgeHttpRequestValidator"]
        WP["BridgeHttpWireProtocol"]
        EB["BridgeEventBinder"]
        SN["VanillaDefinitionSnapshotStore"]
        RF["BridgeReflectionHelpers"]
        LG["BridgeDiagnosticsLogger"]
    end
    H --> HC
    HC --> TS
    HC --> SV
    HC --> LG
    SV --> RV
    SV --> WP
    RV --> WP
    WP --> FH
    TS --> FH
    TS --> LG
    PR --> FH
    PR --> LG
    SV --> LG
    SN --> RF
    D --> RF
    H --> EB
```

### `src/Core` (zero Keen references — enforced)

| File | Responsibility |
|---|---|
| `BridgeCoreInfo.cs` | Kit version metadata compiled into consuming plugins |
| `BridgeCoreOptions.cs` | Immutable record: port, env prefix, AppData folder, file names, handoff TTL, body/concurrency/timeout limits, `Validate()` (incl. DOS reserved names & server bounds) |
| `BridgeTokenStore.cs` | `IBridgeTokenStore`, `DefaultBridgeTokenStore`, `BridgeTokenStore`: resolves port + Bearer token (4 tiers), writes/consumes the handoff file, writes `bridge.token` atomically with a user-only DACL, size-guarded cleanup-if-still-mine |
| `BridgePluginRegistry.cs` | `IBridgePluginRegistry`, `DefaultBridgePluginRegistry`, `BridgePluginRegistry`, `BridgeRegisteredPlugin`: shared user-local co-launch manifest (`%LocalAppData%\SE2-ProtoBridge\plugins.json`), user-only DACL, named-mutex updates, port-collision-aware `-plugins:` resolution & formatting |
| `BridgeFileHelpers.cs` | Atomic disk-flushed file persistence (`WriteBytesAtomic`, `RetryOnContention`) |
| `BridgeHttpWireProtocol.cs` | Byte-level HTTP/1.1: O(N) header parsing, security-header rules, fixed + chunked bodies, Host/media-type/Bearer helpers, `IsValidStatusAndReason`, `WriteJsonAsync` |
| `BridgeHttpRequestValidator.cs` | Pure HTTP request security & framing validation (`Host`, `Origin`, Bearer, `Content-Type`, `Transfer-Encoding`/`Content-Length`, `Expect`) |
| `BridgeLoopbackServer.cs` | `BridgeLoopbackServer`: `127.0.0.1` listener, accept loop, per-client pipeline, concurrency cap (`503` when full), lingering close, non-blocking `Stop()`, `IBridgeLogger` injection |
| `BridgeHostCore.cs` | Engine-agnostic host lifecycle: inert bootstrapper handling, ready idempotency + bounded retry, definition-set subscription retry, sync/async `RunOnGameThreadAsync`, non-throwing `Dispose` |
| `GameRuntimeAbstractions.cs` | `IGameThreadDispatcher`, `IGameLifecycleSource`, `BridgeSubscription` |
| `BridgeEventBinder.cs` | Inheritance-safe reflection event binding (0/1/2-parameter handlers, base-class private events via `GetAddMethod(true)`/`GetRemoveMethod(true)`) |
| `BridgeReflectionHelpers.cs` | Cached, indexer-safe, inheritance-safe get/set of private setters, `<Prop>k__BackingField`, private fields; `MemberwiseClone` helper |
| `VanillaDefinitionSnapshotStore.cs` | Reference-identity snapshot before mutate, atomic rollback, restore-all + post-restore actions |
| `BridgeDiagnosticsLogger.cs` | `IBridgeLogger`, `StaticBridgeLoggerAdapter`, `BridgeDiagnosticsLogger`: rolling 2 MB UTF-8 log + `Trace`; configurable path; never throws |

### `src/Se2` (Keen references, `Private=false`)

| File | Responsibility |
|---|---|
| `Se2PluginLifecycleHost.cs` | Bootstrapper guard, ready/exit events, definition-set events, server + token lifetime, game-thread dispatch |
| `Se2SceneDiscoveryHelpers.cs` | `GameCoreScene`, client/server `Session`, component lookup, safe entity enumeration |
| `Se2VRageTaskHelpers.cs` | Continuation adapters for Keen's own `Task` / `Task<T>` awaitables |

## 4. Plugin lifecycle

SE2 loads `IPlugin` assemblies **twice**: an early *bootstrapper* pass (`Singleton<VRageCore>.Instance == null`) and the real game process. The host must be inert in the first pass.

```mermaid
sequenceDiagram
    participant SE2 as SpaceEngineers2.exe
    participant P as Plugin ctor
    participant H as Lifecycle host
    participant TS as BridgeTokenStore
    participant S as BridgeLoopbackServer
    participant G as Game thread (UpdateQueue)

    SE2->>P: construct IPlugin (bootstrapper pass)
    P->>H: create
    H-->>P: VRageCore == null → return, no sockets, no files
    SE2->>P: construct IPlugin (game pass)
    P->>H: create (+ Start() [v3])
    H->>H: configure logger, subscribe OnApplicationReady / OnApplicationExiting
    H->>TS: ResolveLaunchAuth(options)
    TS-->>H: port, token, AuthSource, owned token file
    H->>S: new + Start()  (127.0.0.1:port)
    alt plugin loaded after game is already ready
        H->>H: IsApplicationAlreadyReady → HandleApplicationReady
    end
    SE2-->>H: OnApplicationReady
    H->>G: enqueue: subscribe definition-set events, call plugin ready callback
    Note over S,G: HTTP requests use RunOnGameThreadAsync to touch the engine
    SE2-->>H: OnApplicationExiting
    H->>H: Dispose: unsubscribe, stop server (non-blocking), delete bridge.token only if it still matches
```

Invariants:
- Never bind sockets, create files or subscribe to events before the `VRageCore` null check.
- `OnApplicationReady` must be handled **exactly once** **[v3: idempotency guard]**.
- Dispose is idempotent and must not block the game's shutdown thread.
- Constructors must not start work that can call back into a not-yet-assigned plugin field **[v3: explicit `Start()`]**.

## 5. Authentication resolution

`BridgeTokenStore.ResolveLaunchAuth(options)` picks exactly one tier, in this order:

```mermaid
flowchart TD
    A["Start"] --> B{"<PREFIX>_TOKEN set?"}
    B -- yes --> B1["Tier 1: Env<br/>use token; port = <PREFIX>_PORT or default<br/>LEAVE bridge-session.json untouched"]
    B -- no --> C{"fresh valid bridge-session.json?<br/>(≤ 180 s, valid port + token)"}
    C -- yes --> C1["Tier 2: HandoffFile<br/>consume and delete in finally"]
    C -- no --> D{"<PREFIX>_ALLOW_UNAUTHENTICATED = 1 / true?"}
    D -- yes --> D1["Tier 3: AllowUnauthenticated<br/>no token (explicit opt-in)"]
    D -- no --> E["Tier 4: SessionTokenFile<br/>generate 256-bit hex; write bridge.token atomically with user-only DACL"]
```

Why this exact order:
- **Env first.** The desktop launcher sets it for Process #1.
- **Handoff second.** Steam relaunches the game as Process #2 and **strips custom env vars** but keeps `-plugins:`; the launcher therefore also writes a one-shot, user-only `bridge-session.json` containing `{port, bearerToken, issuedUtc}` that Process #2 consumes (Process #1 logs `Env`, Process #2 logs `HandoffFile`).
- **`ALLOW_UNAUTHENTICATED` before `bridge.token`.** `bridge.token` always succeeds (it generates a token), so any tier placed after it is unreachable.
- **`bridge.token` last.** A standalone launch (no launcher) is still authenticated; desktop apps read the file.

Token/file facts:

| Item | Value |
|---|---|
| Generated token | 32 random bytes → 64 hex chars (`RandomNumberGenerator`) |
| Token format rule | printable ASCII `0x21–0x7E`, no whitespace |
| Handoff TTL | 180 s (`LaunchHandoffMaxAgeSeconds`); future skew tolerated up to 30 s |
| Files | `%LocalAppData%\<AppDataFolderName>\bridge.token`, `…\bridge-session.json` |
| ACL | protected DACL `D:P(A;;FA;;;<current user SID>)` (no inheritance, one ACE) |
| Writes | temp file in the same folder → ACL → content → `File.Move(overwrite)`; temp deleted on failure |
| Cleanup | `bridge.token` is deleted on exit **only if its content still equals this instance's token** (never delete a newer instance's file) |
| Invalid env token | `ResolveLaunchAuth` throws `InvalidOperationException` (fail loudly); the host logs the error and does not start |

### 5.1 Multi-plugin co-launch registry (`BridgePluginRegistry`)

Desktop companions built on the kit share one user-local discovery manifest at `%LocalAppData%\SE2-ProtoBridge\plugins.json` (`schemaVersion: 1`) so any companion launcher can start `SpaceEngineers2.exe` with **all** installed, enabled companion `.dll`s in a single `-plugins:` argument (`"-plugins:<primary.dll>;<peer1.dll>;..."`):

| Item | Contract |
|---|---|
| Entry fields | `pluginId` (case-insensitive key), `appName`, `dllPath` (normalized rooted local `.dll` path), `defaultPort` (`int?`), `enabled` (`bool`, default `true`), `updatedUtc` (`DateTimeOffset`) |
| Concurrency | Read-modify-write mutations (`RegisterOrUpdatePlugin`, `SetPluginEnabled`, `UnregisterPlugin`) synchronize across companion processes via named mutex `Local\SE2ProtoBridge_PluginRegistry` (recovering `AbandonedMutexException`) + `BridgeFileHelpers.RetryOnContention` |
| At-rest protection | Both `%LocalAppData%\SE2-ProtoBridge\` and `plugins.json` carry a protected user-only DACL (`D:P(A;;FA;;;<userSid>)`); writes use temp-with-DACL → `Flush(flushToDisk: true)` → atomic `File.Move(overwrite: true)`; reads enforce `<= 64 KB` (`MaxRegistryFileBytes`) on the opened `FileStream` and refuse reparse points |
| Launch resolution | `ResolveLaunchPluginDllPaths(primaryPluginDllPath, ..., primaryPort)` always places `primaryPluginDllPath` **first**, appends enabled entries whose `File.Exists(dllPath)` is `true`, deduplicates case-insensitively by normalized path and `pluginId`, and skips any secondary entry whose `defaultPort` collides with `primaryPort` (or an earlier included plugin's `defaultPort`) with a logged warning |
| Peer auth | The primary launching app uses Tier 1 (`Env`) → Tier 2 (`HandoffFile`); every co-launched peer plugin has no env var or handoff file and automatically falls through to **Tier 4 (`SessionTokenFile`)**, minting its own `%LocalAppData%\<PeerFolder>\bridge.token` so its desktop app can connect/disconnect at any time mid-session |
| Already-running SE2 | Because SE2 parses `-plugins:` once at process startup, if a brand-new plugin registers while `SpaceEngineers2` is already running without it loaded, the companion app records its registration immediately and prompts the user for a one-time SE2 restart (see [CONSUMING.md](CONSUMING.md) §7.5) |

## 6. HTTP request pipeline

Every connection is handled by `BridgeLoopbackServer.HandleClientAsync`. Checks run **in this order**; the first failure answers and closes (`Connection: close` always).

| # | Check | Failure |
|---|---|---|
| 0 | Peer is a loopback address | connection dropped silently |
| 1 | Read headers (≤ 16 KB, ≤ 30 s total request time) | `400` / `431` |
| 2 | Request line: 3 tokens, version exactly `HTTP/1.0` or `HTTP/1.1` **[v3]** | `400` |
| 3 | Header lines: no folding/leading whitespace, no whitespace before `:` **[v3]**, no duplicate security headers (`host`, `origin`, `authorization`, `content-length`, `transfer-encoding`, `content-type`) | `400` |
| 4 | `Host` is `127.0.0.1:<port>`, `localhost:<port>` or `[::1]:<port>` (port strict) | `403` |
| 5 | **No `Origin` header at all** (browsers always send one; native clients never do) | `403` |
| 6 | Bearer token valid (SHA-256 of supplied vs expected, `FixedTimeEquals`) unless explicit unauthenticated mode | `401` + `WWW-Authenticate: Bearer` |
| 7 | `POST`/`PUT`/`PATCH`: `Content-Type` is `application/json` (parameters like `charset` allowed) **[v3: exact]** | `415` |
| 8 | `Transfer-Encoding` + `Content-Length` together | `400` |
| 9 | Only `chunked` transfer encoding; valid non-negative `Content-Length` ≤ `MaxBodyBytes` | `501` / `400` / `413` |
| 10 | `Expect`: only `100-continue` (answered with `100 Continue`) | `417` |
| 11 | Read body (fixed or chunked; chunk trailers ≤ 8 KB) | `400` / `413` / `431` |
| 12 | Route handler `Func<BridgeHttpRequest, CancellationToken, Task<BridgeHttpResponse>>` | exception → `500` `{"ok":false,"error":"Internal bridge error."}` |

Notes:
- Authentication happens **before** the body is read.
- Concurrency is capped (`MaxConcurrentClients`, default 16); over-cap connections are dropped **[v3: reply 503]**.
- Responses always carry `Content-Type: application/json; charset=utf-8`, `Cache-Control: no-store`, `X-Content-Type-Options: nosniff`.
- `BridgeHttpResponse.Json(...)` uses camelCase by default; pass app-specific `JsonSerializerOptions` if you need a custom wire contract.

## 7. Threading and timing

- **All** engine reads/writes run on `Singleton<VRageCore>.Instance.UpdateQueue` (`ContinuationQueue`). HTTP worker threads must never touch `DefinitionManager`, sessions, entities, AI, weather, particles.
- **Never** recursively `Enqueue(action)` with zero delay: it starves the queue. Recurring ticks use `Enqueue(action, TimeSpan)` with a positive delay (33 ms for physics/HP/descent, 500 ms for directors). `TryEnqueueOnGameThreadDelayed` throws on `delay <= 0`.
- `RunOnGameThreadAsync<T>(work, onError, ct, timeoutSeconds)` supports both synchronous `Func<T>` and asynchronous `Func<CancellationToken, Task<T>>` work initiated on the game thread: `TaskCompletionSource` with `RunContinuationsAsynchronously`, bounded timeout (default 10 s, clamp 1–120). Never use `ManualResetEventSlim` here. If the queue is unavailable, return an error result (callers map it to `503` + `Retry-After: 1`); **never** fall back to running on the HTTP thread.
- Keen's `Keen.VRage.Library.Threading.Task` / `Task<T>` are **not** `System.Threading.Tasks.Task`. Bridge them with `Se2VRageTaskHelpers.ContinueVRageTask` (never poll or block).
- Note: Keen's own cookbook suggests server-side simulation work run from a `Scene.Tick` postfix on the server scene; this kit runs everything on `UpdateQueue` (Harmony off), which is live-verified across SE2 builds. Revisit only if server-session threading problems appear.

## 8. Snapshot and restore (`VanillaDefinitionSnapshotStore`)

```mermaid
flowchart LR
    M["SnapshotAndSet(target, member, value)"] --> K{"key (target ref, member) already recorded?"}
    K -- no --> R["record original once"]
    K -- yes --> W
    R --> W["SetMemberValue"]
    W -- throws --> RB["remove newly added snapshot, rethrow (atomic rollback)"]
    X["RestoreAll()"] --> RS["restore every recorded member"]
    RS --> PA["run registered post-restore actions (e.g. rebuild loot sampler, ReloadTrees)"]
    PA --> RES["SnapshotRestoreResult(restored, failed[])"]
```

Rules:
- Key by **reference identity** (`ReferenceEquals` / `RuntimeHelpers.GetHashCode`); Keen definition types may override `Equals`.
- Restore on: explicit reset, `BeforeDefinitionSetPopped`, profile switch, application exit, plugin dispose.
- Post-restore actions are **one-shot**: they are cleared after `RestoreAll()`; re-register them when you mutate again.
- **[v3]** Entries whose restore failed are retained (never silently forget a vanilla baseline); `GetOriginalOrCurrent<T>` returns a snapshotted `null` correctly.
- `Definition.DeepClone()` returns the **shared singleton**; use `BridgeReflectionHelpers.CloneViaMemberwise` for per-entity copies (shallow: mutable reference fields stay shared).

## 9. Reflection helpers

`BridgeReflectionHelpers` walks `Type.BaseType` with `BindingFlags.DeclaredOnly | Public | NonPublic | Instance` for each level, trying in order: property setter (`GetSetMethod(true)`), `<Name>k__BackingField`, field `Name`. Plain `GetProperty/GetField` on the leaf type misses private setters and members declared on base classes (e.g. `ProjectileWeaponBaseDefinition.MaxAngleDeviation`). Getter-only auto-properties are settable through their backing field.

## 10. Scene discovery (`Se2SceneDiscoveryHelpers`)

- Primary path: `Singleton<VRageCore>.Instance` is a `Keen.Game2.GameApp`, which declares a **non-public instance property `CoreScene : GameCoreScene`** (verified by reflection on build 4.0.0.3169). The helpers walk the type hierarchy including non-public members.
- Sessions: `GameCoreScene.GameClient` / `GameServer` entities → component implementing or exposing `Session` (`OwnedSession`, `Session`, `ClientSession`, `ServerSession`); skip `IsUnloading`.
- Components: `Entity.ForEach<Component>(Action<Component>, bool)` (public API) first; fallback to reflecting the private `Entity.Components` field (`ImmutableArray<Component>`) **[v3: restores API-first order]**.
- Enumeration is snapshot-based so mutation during iteration cannot throw into the caller.
- The old "scan every `Game2*` static for a `GameCoreScene`" fallback found nothing in 24,683 types, cost ≈ 0.4–0.6 s per call and aborted on unloadable types; it is **removed [v3]**.

## 11. Logging

`BridgeDiagnosticsLogger` writes `[timestamp] [LEVEL] [category] message` to `%LocalAppData%\<AppDataFolderName>\logs\<LogFileName>` (rolls to `.bak` at 2 MB) and to `System.Diagnostics.Trace`. Any failure inside logging is swallowed; it must never throw into SE2. Configure once with the host (`Configure(options)`); state is per plugin assembly.

## 12. `BridgeCoreOptions` reference

| Property | Default | Notes |
|---|---|---|
| `AppDataFolderName` | `SE2 Proto Bridge` | folder under `%LocalAppData%` |
| `EnvPrefix` | `SE2_BRIDGE` | env vars `<P>_PORT`, `<P>_TOKEN`, `<P>_ALLOW_UNAUTHENTICATED` |
| `DefaultPort` | `58421` | choose a unique free loopback port per plugin |
| `LogFileName` | `bridge.log` | |
| `SessionTokenFileName` | `bridge.token` | |
| `LaunchHandoffFileName` | `bridge-session.json` | |
| `LaunchHandoffMaxAgeSeconds` | `180` | |
| `MaxBodyBytes` | 4 MB | server clamps to 1 KB … 64 MB (increase for large payloads) |
| `MaxConcurrentClients` | 16 | clamped 1 … 128 |
| `RequestTimeoutSeconds` | 30 | clamped 1 … 300 |
| `BaseDirectoryOverride` | `null` | tests only |

## 13. Adding an endpoint (app code, not the kit)

1. Handle it in your route handler: switch on `request.Method` + `request.Path`; parse `request.Body` yourself.
2. Anything touching the engine goes through `RunOnGameThreadAsync` and returns a `BridgeHttpResponse`.
3. Validate every input; return `400` with `{ok:false,error}`; map "game not ready / queue unavailable" to `503` + `Retry-After: 1` (`ExtraHeaders` must be a complete `Name: value\r\n` line).
4. Keep secrets, file paths outside allow-listed roots, and arbitrary code execution **out** of the API (see [DOS_AND_DONTS.md](DOS_AND_DONTS.md)).
