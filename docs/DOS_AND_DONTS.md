# Do's and Don'ts

> Rules that govern **this** repository and plugins built with it.
> **Authoritative short list for AI agents:** [`../AGENTS.md`](../AGENTS.md). This file is the long-form explanation.

---

## 1. Rules for THIS repository

### 1.1 Must always

| ID | Rule | Why | Enforced by |
|---|---|---|---|
| A1 | Keep every type under `src/Core` and `src/Se2` `internal`, in `namespace SE2ProtoBridgeCore` | Source-only delivery: no extra DLL, no version collisions | review; `AGENTS.md` rule 1 |
| A2 | `src/Core` has **zero** references to `Keen*`, `VRage*`, `Game2*` | Pure code must build and test with no game installed | `AGENTS.md` rule 2; tests project builds Core with adapters off |
| A3 | Every Keen reference is `<Private>false</Private>` and `CopyLocalLockFileAssemblies=false` | Never copy Keen binaries into output | `build/*.targets`; output check in [TESTING_AND_VERIFICATION.md](TESTING_AND_VERIFICATION.md) |
| A4 | Fail closed: default is authenticated; unauthenticated needs an explicit env opt-in | A local HTTP port that controls a game must not be open by accident | `BridgeTokenStore`, `BridgeLoopbackServer` ctor |
| A5 | Bind `127.0.0.1` only; reject non-loopback peers, non-loopback `Host`, **any** `Origin` | CSRF / DNS-rebinding defence | `BridgeLoopbackServer` |
| A6 | Run **all** engine reads/writes on `VRageCore.UpdateQueue` | Engine objects are not thread-safe | host; app code |
| A7 | Recurring ticks use `Enqueue(action, TimeSpan)` with a **positive** delay (33 ms / 500 ms) | Zero-delay recursion starves/freezes the queue | `TryEnqueueOnGameThreadDelayed` throws on ≤ 0 |
| A8 | Check `Singleton<VRageCore>.Instance is null` first and do nothing in the bootstrapper pass | SE2 loads plugins twice | lifecycle host |
| A9 | Snapshot a definition member **once, before** mutating it; restore on reset / definition-set pop / exit | Worlds must stay vanilla-compatible | `VanillaDefinitionSnapshotStore` |
| A10 | Walk `BaseType` (`DeclaredOnly`) when reflecting over Keen definitions | Private setters / base-class members | `BridgeReflectionHelpers` |
| A11 | Key snapshots by **reference identity** | Keen types may override `Equals` | snapshot store + test |
| A12 | Log failures; logging, cleanup and `Dispose()` must **never throw** into SE2 | Plugin must not destabilise the game | logger, host |
| A13 | Delete `bridge.token` on exit **only if** it still holds this instance's token | Don't remove a newer instance's token | `CleanupOwnedTokenFile` |
| A14 | Write token/handoff files atomically (temp → ACL → content → move) with a user-only protected DACL | No partial or world-readable secrets | `BridgeTokenStore` |
| A15 | Pass secrets via environment/file, **never** command line or URL | Command lines and URLs leak | client contract |
| A16 | Use `Se2VRageTaskHelpers` for Keen `Task`/`Task<T>` | They are not .NET tasks | adapters |
| A17 | After every SE2 update re-run the API-shape checklist | Reflection fallbacks fail silently otherwise | [TESTING_AND_VERIFICATION.md](TESTING_AND_VERIFICATION.md) §6 |
| A18 | Write a failing test before every bug fix; one commit per work item | Regression safety for security code | process |
| A19 | Keep the build at **0 warnings / 0 errors** with `TreatWarningsAsErrors` + `AnalysisLevel=latest-recommended` | | MSBuild props |
| A20 | Update `CHANGELOG.md` and the affected doc in the same change | Docs must not drift | review |

### 1.2 Must never

| ID | Rule | Why |
|---|---|---|
| N1 | **No** Keen/VRage/Game2/SpaceEngineers2 binaries (or decompiled Keen source) committed here, in samples, tests or outputs | Clean-room; SE2 EULA §9A |
| N2 | **No** Harmony / IL patching | Fragile across updates; clean-room promise |
| N3 | **No** `execute_code`, script evaluation, shell exec or arbitrary file path endpoints in anything built on the kit | Remote code execution by design is forbidden; typed endpoints only |
| N4 | **No** zero-delay recursive `UpdateQueue.Enqueue` | Freezes the queue |
| N5 | **No** engine access from HTTP threads, **no** off-thread fallback when the queue is unavailable (return `503` + `Retry-After: 1`) | Data races in the engine |
| N6 | **No** `ManualResetEventSlim`/blocking waits for game-thread results | Disposal races; use `TaskCompletionSource` + `WaitAsync` |
| N7 | **No** writing to `GameData` on disk; **no** persisting plugin-created GUIDs into saved entities | World-save poisoning |
| N8 | **No** cloning an **unregistered** `StatDefinition` (breaks `StatCollectionComponent.UpdateStatHandler` RPC: frozen HUD bars, missing ragdoll) | Verified live (P0-3) |
| N9 | **No** reliance on `Definition.DeepClone()` for per-entity copies (returns the shared singleton) | Verified live |
| N10 | **No** relying on `Equals` for definition identity | Keen types may lie |
| N11 | **No** vendoring or copying code from `yellow5111/SE2Online` (custom non-commercial licence) or `CometWorks/skills2` (AGPL-3.0) | Licensing |
| N12 | **No** uploading executable plugins to Steam Workshop / mod.io; **no** monetising plugins without Keen's written agreement | SE2 EULA §9A.3 |
| N13 | **No** tokens, secrets or personal paths in logs, docs, commits or test fixtures | |
| N14 | **No** non-Windows code paths (`SetUnixFileMode` etc.); non-Windows must fail closed | Windows-only product |
| N15 | **No** `[SupportedOSPlatform("windows")]` on kit types | Would raise CA1416 in consumers compiled as plain `net9.0` under `TreatWarningsAsErrors` |
| N16 | **No** NuGet packages or packaging metadata anywhere in the repo (GitHub-only) | Zero-dependency kit and test suite |

### 1.3 AI-assistance hygiene (EULA §9A.2)
When using AI assistants on SE2 plugin code: opt out of model training where available, send only the minimal Keen excerpts needed, and never upload a full game install or a reconstructed Keen source tree. Reflection probes of the local install may be used locally; do **not** commit their raw dumps.

---

## 2. Quick decision guide

| You want to… | Do this | Never do this |
|---|---|---|
| Change a Keen definition | `SnapshotAndSet`, register a post-restore action, restore on pop/exit | Mutate without a snapshot; write `GameData` |
| Run something every N ms | `TryEnqueueOnGameThreadDelayed(action, 33–500 ms)` | Re-enqueue with zero delay |
| Answer an HTTP request that reads the engine | `RunOnGameThreadAsync`; `503` + `Retry-After: 1` if unavailable | Read on the HTTP thread; block with `.Result` / `ManualResetEventSlim` |
| Add auth knobs | Env prefix + options record | Hard-code secrets; accept tokens on the command line |
| Let a desktop app find the token | Env → `bridge.token` (≤ 4096 bytes, printable ASCII) | Put the token in a URL or log |
| Share code between plugins | Add to `src/Core` (pure) or `src/Se2` (Keen) as `internal` | Ship a shared DLL |
| Release a plugin | GitHub / Keen Prototype Hub; MIT, free | Workshop / mod.io upload; paid features |
