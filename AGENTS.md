# SE2-ProtoBridge-Core — AI Agent & Maintainer Rules

> Windows desktop only (Steam Space Engineers 2). Read [docs/README.md](docs/README.md) for the documentation map and [docs/DOS_AND_DONTS.md](docs/DOS_AND_DONTS.md) for the long-form rules.

1. **Source-Only Zero-Collision Kit (`internal` types under `SE2ProtoBridgeCore`):**
   - All shared source files under `src/Core/` and `src/Se2/` MUST be `internal` (never `public`) so consuming SE2 plugins compile them into their own assembly with zero extra runtime DLLs and zero assembly-version collisions when multiple plugins run simultaneously in Space Engineers 2.
2. **Strict Pure vs. SE2 Separation:**
   - `src/Core/*.cs` MUST have **zero** references to Keen / `VRage*` / `Game2*` namespaces or DLLs, and must compile cleanly under `net9.0` (C# 13) with `TreatWarningsAsErrors=true` and `AnalysisLevel=latest-recommended`.
   - `src/Se2/*.cs` contains the SE2 `VRageCore` / `DefinitionManager` / `GameCoreScene` adapters; every Keen reference in `build/SE2ProtoBridgeCore.targets` MUST keep `<Private>false</Private>`. Keep Keen-touching code as thin as possible; logic belongs in `src/Core` behind `IGameThreadDispatcher` / `IGameLifecycleSource` so it is unit-tested.
3. **Clean-Room & Security Non-Negotiables:**
   - Zero vendored Keen binaries anywhere in this repo or test/sample outputs.
   - Harmony stays OFF.
   - Loopback `127.0.0.1` only; fail-closed Bearer authentication by default. Auth resolution order (first match wins): **`<PREFIX>_TOKEN` env var → one-shot DACL-protected Steam-relaunch handoff (`bridge-session.json`) → explicit `<PREFIX>_ALLOW_UNAUTHENTICATED` opt-in → plugin-owned DACL-protected `bridge.token` (generated, the fail-closed default for standalone launches)**. The opt-in precedes `bridge.token` because `bridge.token` always succeeds; anything placed after it would be unreachable. Reject non-loopback `Host` and all browser `Origin` headers (`403`).
   - All engine reads/writes run on `VRageCore.UpdateQueue`; recurring ticks MUST use timed `Enqueue(action, TimeSpan)` continuations with a positive delay.
   - Windows only: no non-Windows code paths; token-file writing throws on other platforms rather than writing an unprotected secret.
4. **Engineering Reference:** Read `docs/SE2_PROTO_BRIDGE_GUIDE.md` before modifying lifecycle, reflection, snapshot, or threading code, and `docs/SECURITY.md` before touching the HTTP/auth path.
5. **Process:**
   - Write a failing test before every bug fix; keep `dotnet run --project tests/SE2ProtoBridgeCore.Tests -c Release` and `dotnet build samples/SampleSe2Plugin -c Release` at 0 warnings / 0 errors (or run `./build.ps1`). Zero external packages anywhere in the repo (GitHub-only).
   - Update `CHANGELOG.md` and the affected document in the same change. Breaking changes to the consumable API require a changelog entry and a version bump.
   - Never commit `docs/plans/`, internal AI planning notes, or session checkpoints to Git (keep them gitignored / local only). When working locally, check `docs/plans/` (if present on disk) for local-only maintainer plans and notes.
