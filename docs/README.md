# SE2-ProtoBridge-Core — Documentation Index

> **Audience:** human maintainers **and** AI coding agents. Every document is written so that a reader with no prior context can act safely.
> **Platform:** Windows desktop only (Steam Space Engineers 2, `net9.0` plugin host). Linux/macOS are **not** supported and will not be.

## What this project is

`SE2-ProtoBridge-Core` is a **source-only kit**: shared C# files that are compiled **into each SE2 plugin's own assembly** (never shipped as a DLL). It provides the plumbing a Space Engineers 2 desktop-companion plugin needs:

| Concern | Provided by |
|---|---|
| Loopback-only HTTP/1.1 server with hard security checks | `src/Core/BridgeLoopbackServer.cs`, `BridgeHttpWireProtocol.cs` |
| Fail-closed Bearer authentication + Steam-relaunch handoff | `src/Core/BridgeTokenStore.cs` |
| Shared multi-plugin co-launch registry (`-plugins:` discovery) | `src/Core/BridgePluginRegistry.cs` |
| Safe in-memory definition mutation with guaranteed restore | `src/Core/VanillaDefinitionSnapshotStore.cs`, `BridgeReflectionHelpers.cs` |
| Rolling diagnostic log that never throws into the game | `src/Core/BridgeDiagnosticsLogger.cs` |
| SE2 plugin lifecycle, game-thread dispatch, scene discovery | `src/Se2/*` |

## Reading order

**AI agents (mandatory before editing code):**
1. [`../AGENTS.md`](../AGENTS.md) — non-negotiable rules.
2. [DOS_AND_DONTS.md](DOS_AND_DONTS.md) — repository rules and quick decision guide.
3. [ARCHITECTURE.md](ARCHITECTURE.md) — how it works.
4. [SE2_PROTO_BRIDGE_GUIDE.md](SE2_PROTO_BRIDGE_GUIDE.md) — SE2 engine pitfalls and verified facts. **Required** before touching lifecycle, reflection, snapshot or threading code.
5. [SECURITY.md](SECURITY.md) — before touching anything in the HTTP/auth path.

**Humans consuming the kit:** [CONSUMING.md](CONSUMING.md) → [SE2_PROTO_BRIDGE_GUIDE.md](SE2_PROTO_BRIDGE_GUIDE.md) → [TESTING_AND_VERIFICATION.md](TESTING_AND_VERIFICATION.md).

## Document map

| Document | Purpose |
|---|---|
| [ARCHITECTURE.md](ARCHITECTURE.md) | Delivery model, layers, lifecycle, auth flow, HTTP pipeline, threading, snapshot/restore, options |
| [DOS_AND_DONTS.md](DOS_AND_DONTS.md) | Consolidated repository rules and quick decision guide |
| [SECURITY.md](SECURITY.md) | Threat model, controls, token/ACL handling, client contract, residual risks |
| [SE2_PROTO_BRIDGE_GUIDE.md](SE2_PROTO_BRIDGE_GUIDE.md) | SE2 engine facts, verified API shapes, pitfalls, NO-GOs |
| [CONSUMING.md](CONSUMING.md) | How to build a plugin on the kit (csproj, options, routes, game thread) |
| [TESTING_AND_VERIFICATION.md](TESTING_AND_VERIFICATION.md) | Commands, test inventory, in-game acceptance checklist, attack matrix |
| [`../SE2_PLUGIN_DEV_HOW-TO.md`](../SE2_PLUGIN_DEV_HOW-TO.md) | Concise, Discord-ready SE2 (`4.1.1.x`) plugin dev lessons learned (lifecycle, Avalonia UI, rotation, seats/FMOD, publishing) |
| [`../CHANGELOG.md`](../CHANGELOG.md) | Version history and breaking changes |

## Glossary

| Term | Meaning |
|---|---|
| **Bridge** | The loopback HTTP endpoint a plugin exposes so a desktop app can talk to the running game |
| **Companion** | A desktop app paired with its in-game SE2 plugin |
| **Core / `src/Core`** | Pure C# (no Keen references), unit-testable with no game installed |
| **SE2 adapters / `src/Se2`** | Code that touches Keen assemblies (`VRage*`, `Game2*`); only compiles with a local Steam SE2 |
| **Keen** | Keen Software House, developer of Space Engineers 2 |
| **`VRageCore`** | Keen's engine singleton (`Singleton<VRageCore>.Instance`); `null` during the early bootstrapper pass |
| **`UpdateQueue`** | `ContinuationQueue` on `VRageCore`; the only safe place to touch engine state from plugin code |
| **Handoff** | `bridge-session.json`, a one-shot file that carries the Bearer token across Steam's process relaunch |
| **Session token file** | `bridge.token`, plugin-owned, user-only ACL, holds a generated token for standalone launches |
| **Co-launch registry** | `%LocalAppData%\SE2-ProtoBridge\plugins.json`, user-only ACL manifest of registered companion `.dll`s so any launcher can pass all enabled plugins via `-plugins:` |
| **Process #1 / #2** | The first SE2 process, and the one Steam relaunches ~5 s later with custom env vars stripped |
| **Snapshot store** | `VanillaDefinitionSnapshotStore`: records original definition values once so they can be restored |
| **Vanilla definition** | A Keen-owned definition object living in `DefinitionManager`; mutated **in memory only** |
| **DACL** | Windows discretionary ACL; the kit protects token files with `D:P(A;;FA;;;<userSid>)` |
