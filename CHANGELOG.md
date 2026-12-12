# Changelog

All notable changes to the SE2-ProtoBridge-Core source kit. Consumers pin the kit by git tag/commit (submodule or sibling path); read the **Breaking** notes before moving.

The kit is source-only: there is no assembly version. `BridgeCoreInfo.Version` (compiled into each consumer) reports the kit version at runtime.

## [Unreleased]

### Added
- Added [`SE2_PLUGIN_DEV_HOW-TO.md`](SE2_PLUGIN_DEV_HOW-TO.md) — concise, Discord-ready Space Engineers 2 (`4.1.1.x`) plugin development lessons learned (boot lifecycle, `UpdateQueue`/server-thread rules, Avalonia/`VRage.UI` pitfalls, grid/block rotation, seats/NPCs/FMOD audio, in-memory definition hygiene, and `se2pl.dev` / GitHub publishing) and indexed it in `docs/README.md`.

## [2.1.0] — 2026-12-10

### Added
- **`BridgePluginRegistry` (`src/Core/BridgePluginRegistry.cs`)** — shared, fail-closed multi-plugin co-launch registry (`%LocalAppData%\SE2-ProtoBridge\plugins.json`, `schemaVersion: 1`) so desktop companion apps built on `SE2-ProtoBridge-Core` (e.g. Grid Design Studio on `58421`, Combat Director on `58422`, and future tools) automatically co-launch all enabled, installed `IPlugin` `.dll`s in Space Engineers 2's semicolon-delimited `-plugins:` switch:
  - `RegisterOrUpdatePlugin`, `SetPluginEnabled`, `UnregisterPlugin`, and `GetRegisteredPlugins` (with live `DllExists` reporting, named local mutex `Local\SE2ProtoBridge_PluginRegistry` + `AbandonedMutexException` recovery + `BridgeFileHelpers.RetryOnContention`, protected user-only Windows DACL `D:P(A;;FA;;;<userSid>)` on both the registry directory and `plugins.json`, atomic temp-then-move persistence, reparse-point refusal, and `64 KB` pre-read `FileStream` size cap).
  - `ResolveLaunchPluginDllPaths` — places the launching app's validated `primaryPluginDllPath` first, appends enabled registered peers whose `.dll` exists on disk, deduplicates case-insensitively by normalized path and `pluginId`, and skips secondary entries whose `defaultPort` collides with `primaryPort` (or an earlier included plugin's port) with a warning rather than failing the launch.
  - `ValidateAndNormalizeDllPath` & `FormatSe2PluginsArgument` — strict rooted local `.dll` path validation (rejecting `;`, `"`, control characters, relative paths, `.` / `..` traversal segments, UNC/device paths, NTFS alternate data streams, and Windows reserved device names) returning `"-plugins:<dll1>;<dll2>;..."` ready for `ProcessStartInfo.Arguments`.
  - `IBridgePluginRegistry` / `DefaultBridgePluginRegistry` DI wrapper and `BridgeRegisteredPlugin` snapshot record (`BridgeCoreInfo.Version` bumped to `"2.1.0"`).
  - `BridgePluginRegistryTests` (44 new unit test cases; 356 total unit tests).
  - Documented the multi-app co-launch workflow, automatic Tier-4 `bridge.token` peer authentication, and one-time SE2 restart UX when `SpaceEngineers2.exe` is already running in `docs/CONSUMING.md` (§7), `docs/ARCHITECTURE.md` (§5.1), and `docs/SECURITY.md` (§1, §2 T15–T17, §6).

### Verified & Documented
- **Space Engineers 2 `4.1.1.84` ("Grenades, Grids & Jetpacks", 2026-12-07) compatibility verified** with zero runtime C# changes required: 312/312 unit tests pass, `SampleSe2Plugin` compiles with `0` warnings / `0` errors (`net9.0`), all §6 reflection/compile API-shape invariants in `src/Se2/*` match `4.1.1.84`, and live in-game loopback smoke verification (`bridge.token` user-only DACL, `401`/`403`/`200`, `14 ms` `UpdateQueue` `/api/v1/session`, `DefinitionSetPushed` across Steam relaunch, `0` `WARN`/`ERROR` log lines) passed.
- Updated `docs/SE2_PROTO_BRIDGE_GUIDE.md` (§5.1–§5.2) for `4.1.1.84` native throwables (`ThrowableToolDefinition` + modular fuse/explosion/shrapnel/flash definitions), jetpack NPCs (`NPC_JetpackMovementComponentDefinition` / `NPCJetpackFuelComponentDefinition`), Magnetic Plates (`MagneticBlockComponent` / `CubeGridGroupsComponent`), and `BlockSchematicItemDefinition : ConsumableDefinition`.
- Removed the non-existent `tools/Se2ApiProbe` example path from `docs/TESTING_AND_VERIFICATION.md` §6 and updated verified build stamps in `README.md`, `docs/TESTING_AND_VERIFICATION.md`, and `src/Se2/Se2SceneDiscoveryHelpers.cs`.

## [2.0.0] — 2026-12-07

First public release, hardened and **live-verified in Space Engineers 2 (build `4.0.0.3169`, 2026-12-05)**: all 8/8 in-game acceptance checks in `docs/TESTING_AND_VERIFICATION.md` §5 passed, including simultaneous 2-plugin coexistence.

### Breaking
- **`Se2PluginLifecycleHost` no longer starts in its constructor.** Call `Start()` after assigning the host to your plugin field. In SE2's bootstrapper pass `Start()` is a no-op that returns `false`.
- **`VanillaDefinitionSnapshotStore.RestoreAll()`** now *retains* entries whose restore failed (they are retried by the next `RestoreAll()`); previously they were dropped. `Count` therefore may be non-zero after a failed restore.
- **`IsJsonMediaType`** accepts only `application/json` (no `*+json`).
- **Request line / header strictness:** only `HTTP/1.0` and `HTTP/1.1`; header folding, whitespace before `:`, invalid header names and control characters are `400`.
- **`BridgeHttpResponse.ExtraHeaders`** is validated; malformed headers, header-block termination and framing headers (`Content-Length`, `Transfer-Encoding`, `Connection`, …) make the server answer `500` instead of sending them.
- **Non-Windows hosts:** writing token/handoff files throws `PlatformNotSupportedException` (previously the file was written without any ACL).
- Token/handoff ACLs are now applied with managed `FileSecurity` at file creation (the Win32 P/Invoke code was removed).
- `BridgeLoopbackServerBase.cs` renamed to `BridgeLoopbackServer.cs` (class name unchanged).
- Build props: `TreatWarningsAsErrors` is now genuinely set to `true` (the previous "set if empty" default never applied because the SDK defines it first). Opt out with `SE2ProtoBridgeLenientWarnings=true`.

### Added
- `BridgeHostCore`, `IGameThreadDispatcher`, `IGameLifecycleSource`, `Se2GameRuntime`: lifecycle logic is now engine-agnostic and unit-tested.
- `BridgeEventBinder`: reflection-based event binding (0/1/2-parameter handlers) that logs every skipped path and unsubscribes from the exact instance it subscribed to.
- `BridgeCoreOptions.Validate()` (called by the host before anything is created).
- `BridgeHttpResponse.ServiceUnavailable()` (`503` + `Retry-After: 1`).
- Server: `503` answer when all client slots are busy, lingering close so error responses always reach the client, silent handling of connect-and-close probes, exponential back-off in the accept loop, `ActiveClientCount`.
- Scene discovery: `EnumerateCandidateCoreAndSessionEntities`, `FindAllSessionComponents<T>`, `TryResolveOwningCubeGrid`, `TryReadWorldTransform`, `TryReadEntityPackedId`, `ResolveLocalizableDisplayName`, `RotateVectorByQuaternion`, `ComputePointToAabbDistance`.
- Token-file reader guard (≤ 4096 bytes, printable ASCII).
- Atomic one-shot handoff consumption (claim by rename) with retry on transient sharing violations.
- `build.ps1`, `global.json`, `docs/` set, 310+ unit tests.
- Hardened `.gitignore` (secret files, AI agent local configs, `*.pdb`) and replaced local Windows user-profile paths in docs with generic placeholders.
- Additive DI abstractions: `IBridgeLogger` (`StaticBridgeLoggerAdapter`) and `IBridgeTokenStore` (`DefaultBridgeTokenStore`) accepted as optional constructor parameters on `BridgeHostCore` and `BridgeLoopbackServer`.
- `BridgeFileHelpers`: extracted atomic disk-flushed file persistence (`WriteBytesAtomic` with `Flush(flushToDisk: true)` and `RetryOnContention`).
- `BridgeHttpRequestValidator`: extracted HTTP request security/framing validation (`Validate` returning `BridgeValidatedRequest`) from `BridgeLoopbackServer`.
- Async `RunOnGameThreadAsync<T>(Func<CancellationToken, Task<T>>, ...)` overload on `BridgeHostCore` and `Se2PluginLifecycleHost`.
- `BridgeHttpWireProtocol.IsValidStatusAndReason` and O(N) `ReadHeadersAsync` header-terminator scanning.
- MSBuild / build-script guards: `ValidateSE2ProtoBridgePropsImported` (fails if `.props` was not imported before `.targets`), 5-DLL `ValidateSE2InstallDir` check, `LangVersion=13.0` on `SampleSe2Plugin`, `global.json` `9.0.100` (`latestMajor`), zero-dependency built-in C# test runner (`tests/SE2ProtoBridgeCore.Tests/TestHarness/`), and strict single-DLL output check in `build.ps1`.

### Fixed
- `BridgeHostCore.IsGameReady` now flips `true` only when `RunReadyOnGameThread` runs on the game thread (not prematurely before dispatch), and ready enqueueing retries via `TryEnqueueDelayed` (with bounded `MaxReadyEnqueueAttempts = 20`) if `UpdateQueue` is momentarily unavailable.
- `BridgeCoreOptions.Validate()` now rejects Windows reserved DOS device names (`CON`, `PRN`, `AUX`, `NUL`, `CLOCK$`, `COM1`–`COM9`, `LPT1`–`LPT9`) and enforces the server's supported bounds (`MaxBodyBytes` `1024..67108864`, `MaxConcurrentClients` `1..128`, `RequestTimeoutSeconds` `1..300`); `BridgeTokenStore` and `BridgeDiagnosticsLogger.Configure` now validate options up front.
- `BridgeTokenStore` now disposes `WindowsIdentity` handles cleanly, skips oversized (`> 4096 B`) files in `CleanupOwnedTokenFile`, and logs warnings for invalid `<PREFIX>_PORT` values and active `AllowUnauthenticated` mode.
- `BridgeReflectionHelpers` avoids `AmbiguousMatchException` on overloaded indexers (`Item`) and caches resolved `(Type, string)` accessors; `BridgeEventBinder.TryBind` walks `BaseType` (`DeclaredOnly`) and binds private/protected base-class events via `GetAddMethod(true)`/`GetRemoveMethod(true)`.
- `Se2SceneDiscoveryHelpers` uses `ReferenceEqualityComparer.Instance` / `ReferenceEquals` for `Entity` identity, guards `GameCoreScene` root reads in `try/catch`, shares `EnumerateAllSessionComponents<T>` between `TryFindSessionComponent<T>` and `FindAllSessionComponents<T>`, and caches `GameCoreScene` extractors per candidate `Type`.
- `BridgeLoopbackServer` checks `ct.IsCancellationRequested` in `AcceptLoopAsync` and answers `500` (instead of dropping the socket) when a route handler returns an invalid status code (`< 100` or `> 599`) or non-ASCII/control `ReasonPhrase`.
- `TestProcessSetup` (`[ModuleInitializer]`) redirects the default test logger path to `%TEMP%` so unit tests never touch real `%LocalAppData%`.
- Wire protocol strictness fixes (HTTP version, folding, whitespace before colon, media type).
- `Entity.ForEach<Component>` is again the primary component enumeration (reflection is the fallback).
- Race that leaked completed client tasks in the server's tracking dictionary.
- `GetOriginalOrCurrent<T>` returning the mutated value when the original was `null`.
- Snapshot store is thread-safe; post-restore callbacks run outside the lock.
- Logger no longer throws when a `TraceListener` throws; messages containing braces are logged literally.
- Host: `OnApplicationReady` is handled exactly once; work queued before dispose never runs; unsubscription targets the instance that was subscribed; failed start leaves no partial state.
- `RunOnGameThreadAsync`: late work is skipped after timeout/cancel/dispose; cancel and timeout report different messages.
- `Se2VRageTaskHelpers`: a throwing error handler can no longer escape into Keen's scheduler.

### Removed
- Static `GameCoreScene` assembly scan (found nothing in 24,683 types, cost ≈ 0.4–0.6 s per call, aborted on unloadable types).
- All NuGet package references and packaging metadata (`Microsoft.NET.Test.Sdk`, `xunit`, `xunit.runner.visualstudio`, `IsPackable`, `PackageLicenseExpression`) across tests and samples; the repository is now 100% GitHub-only with zero external package dependencies.

### Environment findings (documented, not code)
- Some local network filters strip a duplicate `Host:` header from loopback traffic (pure-socket probe: 36 bytes sent, 27 received; confirmed live against SE2). Duplicate-`Host` rejection is therefore tested at parser level.
- SE2's `Keen.VRage.Core.Plugins.PluginHost.LoadPlugins` splits `-plugins:` on semicolons (`;`): pass `"-plugins:<path1.dll>;<path2.dll>"` (single-quoted in PowerShell) to load multiple plugins in one process.
- Desktop client `bridge.token` rotation pitfall: never copy an auto-discovered file token into a user-override ViewModel property that re-calls `Configure` on every probe — the first probe after a plugin restart rotates cleanly, but the second probe re-pushes the stale UI value as an explicit override and fails with `401`.
