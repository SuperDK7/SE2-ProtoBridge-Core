# Testing and Verification

> Windows only. Commands are PowerShell. "Unsandboxed" matters only for AI agents running inside a restricted sandbox: MSBuild user-config/registry/ACL access can be blocked there, and the DACL test may fail inside it (a sandbox artefact, **not** a bug).

## 1. Commands

| Goal | Command |
|---|---|
| Pure unit tests (no game, zero external packages) | `dotnet run --project tests/SE2ProtoBridgeCore.Tests -c Release` (add `-- --filter <name>` to filter) |
| Compile the SE2 adapters against the local Steam install | `dotnet build samples/SampleSe2Plugin/SampleSe2Plugin.csproj -c Release` |
| Everything + output hygiene check | `./build.ps1` |
| Use another SE2 location | `-p:SE2InstallDir="D:\SteamLibrary\steamapps\common\SpaceEngineers2"` |

Expected: **0 warnings, 0 errors**, all tests pass, and `samples/SampleSe2Plugin/bin/Release/net9.0/` contains **only** `SampleSe2Plugin.dll`, `.pdb`, `.deps.json` (no `VRage*`, `Game2*`, `SpaceEngineers2*`, `Keen*`, and no extra runtime `.dll` files).

Toolchain: `global.json` pins SDK `9.0.100` with `rollForward: latestMajor` (builds cleanly on `.NET 9`, `.NET 10`, and `.NET 11` SDKs); both tests and `SampleSe2Plugin` compile with `LangVersion=13.0` so consumers on a `.NET 9` SDK baseline still build.

## 2. Test inventory (`tests/SE2ProtoBridgeCore.Tests`)

| File | Covers |
|---|---|
| `TestHarness/` (`TestAttributes`, `Assert`, `TestRunner`) + `Program` | Zero-dependency built-in test runner (`[Fact]`, `[Theory]`, `[InlineData]`, `[MemberData]`, `[Collection]`, parallel class execution, `--filter`) |
| `BridgeLoopbackServerTests` | Original end-to-end server scenario (401/403/400/415/413/417, chunked, routing, ctor fail-closed) |
| `BridgeWireProtocolParityTests` | Wire protocol strictness: HTTP version, folding, whitespace before `:`, invalid names/control chars, exact media type, Host matrix, auth ordering and modes, body/chunk corpus, `Expect`, 500/ExtraHeaders, status/reason validation, O(N) chunked header reads, parser-level checks (duplicate `Host`, clean EOF) |
| `BridgeHttpRequestValidatorTests` | Direct unit tests on `ParsedRequestHeaders` covering Host, Origin, Bearer, Content-Type, TE/CL conflicts, Content-Length bounds, and `Expect` |
| `BridgeFileHelpersTests` | `BridgeFileHelpers.WriteBytesAtomic` (directory creation, atomic overwrite, zero `.tmp` residue) and `BridgeHttpWireProtocol.WriteBytesAtomic` forwarding |
| `BridgeLoopbackServerLifecycleTests` | Client-tracking race, stop/drain, restart, `503` when busy, error responses reach a still-sending client, quiet idle probes |
| `BridgeHostCoreTests` | Lifecycle with fakes: inert in bootstrapper pass, start failure cleanup, ready `IsGameReady` ordering & delayed-enqueue retry (bounded), late load, queued work dropped after dispose, definition-set retry (bounded), exit/dispose, owned-token cleanup, DI logger/token-store isolation, sync & async `RunOnGameThreadAsync` timeout/cancel/dispose/late-work |
| `BridgeEventBinderTests` | 0/1/2-arg, custom and `EventHandler<T>` signatures, private/protected events declared on abstract base classes, unsupported signatures return `null`, same-instance unsubscribe |
| `BridgeTokenStoreTests` / `BridgeTokenStoreHardeningTests` | 4-tier resolution and ordering, handoff consume/expire/malformed/future/concurrent claim, DACL on token and handoff files (incl. overwrite), options validation, oversized cleanup guard, invalid env token/port + opt-in warnings (`BridgeTokenStoreLoggingTests`), opt-in values |
| `BridgeTokenFileReaderTests` | Token-file guards (≤ 4096 B, printable ASCII) |
| `BridgePluginRegistryTests` | Multi-plugin co-launch registry (`schemaVersion: 1`): register/idempotent update, enable/disable, unregister, resolution ordering (`primary` first, missing/disabled/duplicate skip, `defaultPort` collision skip + warning), CLI/path injection rejection (`;`, `"`, control chars, `..`, UNC, non-`.dll`), corrupt/oversized (`> 64 KB`) JSON recovery, user-only Windows DACL on directory + `plugins.json`, 16-way concurrent registration, `FormatSe2PluginsArgument` with spaces, and `IBridgePluginRegistry` DI isolation |
| `BridgeCoreOptionsValidationTests` | `Validate()` rules, Windows reserved DOS device names, server bounds (`MaxBodyBytes`, `MaxConcurrentClients`, `RequestTimeoutSeconds`), and multi-plugin option presets |
| `BridgeReflectionAndSnapshotTests` / `BridgeSnapshotStoreHardeningTests` | Base-class members, overloaded indexer safety, cached lookups, identity keys, rollback, null originals, retained failures, one-shot actions, concurrency |
| `BridgeDiagnosticsLoggerTests` / `BridgeLoggerHardeningTests` | Path configuration, `Configure` options validation, throwing `TraceListener`, literal braces, 2 MB rotation |

The `BridgeDiagnosticsLogger` is process-global static state, so every test that reconfigures it lives in the non-parallel group `LoggerTestGroup`. `TestProcessSetup` (`[ModuleInitializer]`) also redirects the default logger path into `Path.GetTempPath()` at module load so no test can touch real `%LocalAppData%`.

Rules: every bug fix starts with a failing test; no test touches real `%LocalAppData%` (use `BaseDirectoryOverride` and injected `IBridgeLogger`); the logger is process-global static, so logger-mutating tests run in one non-parallel collection and restore the path.

## 3. What unit tests cannot prove

`src/Se2/*` touches Keen types and cannot run without the game. Compile-verification (the sample build) plus the in-game acceptance checklist below are the safety net.

## 4. Output hygiene check
After any build of a consuming plugin: list its `bin\Release\net9.0` folder; it must contain no Keen assemblies. `build.ps1` automates this for the sample.

## 5. In-game acceptance checklist (sample plugin)

Run with `SpaceEngineers2.exe "-plugins:<path>\SampleSe2Plugin.dll"`. Read `%LocalAppData%\SE2 Sample Bridge\logs\sample-bridge.log` afterwards.

1. **Standalone launch (no env):** `GET /health` without a token → `401`; with the token from `%LocalAppData%\SE2 Sample Bridge\bridge.token` → `200`, `gameReady:true`, `authSource:"SessionTokenFile"`. `icacls` on the file shows only your SID.
2. Log shows **exactly one** "SE2 application ready".
3. **Env + handoff launch:** have a test launcher set `SE2_SAMPLE_BRIDGE_TOKEN` and write the handoff. Process #1 logs `AuthSource=Env`; the Steam-relaunched Process #2 logs `AuthSource=HandoffFile`; `bridge-session.json` is gone.
4. In the main menu, `GET /api/v1/session` answers promptly (no ~0.5 s stall).
5. Enter and leave a world: definition-set events appear once each; no duplicates.
6. Quit the game: `bridge.token` removed, port released, **no** `WARN`/`ERROR` lines.
7. Run the attack matrix in [SECURITY.md](SECURITY.md) §7 against the live port.
8. Start two different plugins built on the kit at once (on different ports, e.g. `58498` and `58499`) using SE2's semicolon-delimited `-plugins:` syntax: `SpaceEngineers2.exe '-plugins:<path>\PluginA.dll;<path>\PluginB.dll'` (single-quoted in PowerShell). Both work, log to separate files, create/clean up separate `bridge.token` files, and throw no `MissingMethodException`/`FileLoadException`.

## 6. After every SE2 update — API-shape checklist

Verify with a local read-only reflection probe over `$(SE2Game2Dir)\*.dll` (load in-place, copy nothing):

| Check | Expected (verified through build 4.1.1.84) |
|---|---|
| `VRageCore` events `OnApplicationReady`, `OnApplicationExiting` | `Action` |
| `DefinitionManager` events `DefinitionSetPushed`, `BeforeDefinitionSetPopped` | `Action<IDefinitionSet>` (0/1/2-arg tolerated) |
| `VRageCore.UpdateQueue.Enqueue(Action, TimeSpan)` | present |
| `GameApp.CoreScene` | non-public instance property of type `GameCoreScene` |
| `Entity.ForEach<TFeature>(Action<TFeature>, bool)` | public |
| `Entity.Components` | field `ImmutableArray<Component>` |
| `Singleton<T>.Instance` | get-only `T` |

Then run §5 and grep the log for `WARN`/`ERROR`.

## 7. Failure triage

| Symptom | Likely cause |
|---|---|
| `/health` stuck `gameReady:false` | Plugin loaded late and the already-ready check failed, or ready event handled before queue existed |
| `401` right after a Steam relaunch | Launcher wrote no handoff; client must re-read `bridge.token` |
| Definition-set events never arrive | Subscription skipped (see log `WARN`), or `DefinitionManager` was null at ready time |
| Game freezes after enabling a tick | A recurring action was enqueued with zero delay |
| Duplicated behaviour on load | Ready handler ran twice (missing idempotency guard) |
| Build error "Space Engineers 2 managed assemblies were not found" | `SE2InstallDir` wrong; set the property |
| DACL test fails only in a sandbox | Sandbox ACL filtering; re-run normally |
