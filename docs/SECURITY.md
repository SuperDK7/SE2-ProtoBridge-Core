# Security — Threat Model, Controls and Client Contract

> Windows desktop only. This document explains **why** each control exists. The mechanics are in [ARCHITECTURE.md](ARCHITECTURE.md) §5–§6.

## 1. Assets and trust boundaries

| Asset | Why it matters |
|---|---|
| The bridge port (`127.0.0.1:<port>`) | Controls a running game (mutates definitions, spawns entities, writes files) |
| The Bearer token | Grants full bridge access |
| `bridge.token`, `bridge-session.json` | Contain the token at rest |
| `%LocalAppData%\SE2-ProtoBridge\plugins.json` | Lists `.dll` paths passed to `SpaceEngineers2.exe` via `-plugins:` (tampering would execute arbitrary code in the user's game process) |
| The SE2 process | A crash or hang destroys the player's session |

Trust model: the **local Windows user** and their native desktop app are trusted. Everything else is not: other local users, web pages running in the user's browser, other processes that merely guess the port, malformed network input.

## 2. Threats and controls

| # | Threat | Control | Where |
|---|---|---|---|
| T1 | Remote network attacker | Bind `IPAddress.Loopback` only; drop non-loopback peers | `BridgeLoopbackServer` |
| T2 | **Browser CSRF** (a web page POSTs to `http://127.0.0.1:port`) | Reject **every** request with an `Origin` header (browsers always send it, native clients never do); require `Content-Type: application/json` (non-safelisted → needs preflight); Bearer token required | server pipeline #5, #6, #7 |
| T3 | **DNS rebinding** (attacker domain resolves to 127.0.0.1) | Exact `Host` allow-list with port: `127.0.0.1:<port>`, `localhost:<port>`, `[::1]:<port>` | pipeline #4 |
| T4 | Other local Windows user reads the token | Token files get protected DACL `D:P(A;;FA;;;<userSid>)` (no inherited ACEs, single ACE) | `BridgeTokenStore` |
| T5 | Token guessing / timing attack | 256-bit random token; compare `SHA256(supplied)` to stored hash with `CryptographicOperations.FixedTimeEquals` | `ValidateBearer` |
| T6 | Request smuggling / parser confusion | Strict request line (`HTTP/1.0|1.1`), no obs-fold, no whitespace before `:`, duplicate security headers rejected, TE+CL conflict rejected, only `chunked` | `BridgeHttpWireProtocol` |
| T7 | Resource exhaustion | Header cap 16 KB, trailer cap 8 KB, body cap (`MaxBodyBytes`), 16 concurrent clients, 30 s request timeout, fixed/chunked size checks (`413`) | pipeline #1, #9, #11 |
| T8 | Token lost across Steam relaunch → silent downgrade to unauthenticated | One-shot `bridge-session.json` (180 s TTL, DACL, deleted in `finally`) + fail-closed Tier 4 | `BridgeTokenStore` |
| T9 | Stale/forged handoff | Validate port range, token format, `issuedUtc` freshness (−30 s … +180 s); malformed file is deleted and ignored | `BridgeLaunchHandoffPayload.IsFreshAndValid` |
| T10 | Orphan secrets after crash | `bridge.token` only removed if content still matches; handoff always consumed or expires | |
| T11 | Plugin crashes the game | Handler exceptions → `500`; logging/cleanup swallow errors; `Stop()` never blocks the shutdown thread | server, logger, host |
| T12 | Header injection through `ExtraHeaders` | **[v3]** reject CR/LF in caller-supplied headers | `WriteJsonAsync` |
| T13 | Arbitrary code execution through the API | Policy N3: typed endpoints only; no `execute_code` | review |
| T14 | Path traversal in app endpoints | App-level: canonicalise, contain within allow-listed roots, resolve symlinks, check extension/size | app code |
| T15 | Other local Windows user poisons co-launch `plugins.json` to load a rogue `.dll` | Protected user-only DACL `D:P(A;;FA;;;<userSid>)` on both `%LocalAppData%\SE2-ProtoBridge` and `plugins.json`; atomic temp-with-DACL → move; reparse points refused | `BridgePluginRegistry` |
| T16 | `-plugins:` CLI switch injection or UNC/SMB remote DLL load via `dllPath` | `ValidateAndNormalizeDllPath` requires a rooted local drive `.dll` path (`<Drive>:\...`), rejecting `;`, `"`, control chars, `.` / `..` traversal segments, UNC/device paths (`\\...`), NTFS ADS colons, and DOS device names; `FormatSe2PluginsArgument` re-validates every path | `BridgePluginRegistry` |
| T17 | Corrupt/oversized `plugins.json` or simultaneous launcher race | Pre-read `64 KB` size cap on opened `FileStream`; named local mutex `Local\SE2ProtoBridge_PluginRegistry` (`AbandonedMutexException` recovery) + `RetryOnContention`; malformed entries skipped with `WARN` | `BridgePluginRegistry` |

## 3. Token handling rules

- Never put the token on a command line, in a URL, in logs, or in committed files.
- Launchers pass it via **process environment** (`<PREFIX>_TOKEN`) **and** write the one-shot handoff right before `Process.Start`; delete the handoff if the process fails to start.
- A desktop app that did not launch the game finds the token in `%LocalAppData%\<AppDataFolderName>\bridge.token`.
- Token format: printable ASCII `0x21–0x7E`, no whitespace. Readers cap the file at **4096 bytes** **[v3]**.

## 4. Unauthenticated mode

`<PREFIX>_ALLOW_UNAUTHENTICATED=1|true` disables Bearer checks. It exists for diagnostics only. `Host` and `Origin` checks still apply. Never enable it in a shipped launcher by default (only set it when an explicit diagnostic flag is passed).

## 5. Residual risks (accepted, documented)

| Risk | Why it remains | Mitigation |
|---|---|---|
| Same-user malware can read the token file or the process environment | A DACL cannot separate processes of the same user | Out of scope for a loopback dev bridge |
| Another local process could bind the port before the game does and capture a token sent by a client | Loopback ports are first-come | Clients should authenticate by response shape (`/health` plugin id) and treat repeated 401/odd responses as hostile; do not reuse the token elsewhere |
| `localhost` may resolve to `::1` first on some stacks, but the server listens on IPv4 only | Clients fall back to IPv4 normally | Clients should use `127.0.0.1` literally |
| Windows-only protections (DACL) are the only at-rest protection | Product is Windows only | Non-Windows hosts throw (fail closed) **[v3]** |
| Chunk/body decoding allocates up to `MaxBodyBytes` per active client | 16 clients × 32 MB worst case for Grid | Size the limit per app |

## 6. Client contract (for desktop apps; the kit ships no client)

Desktop clients connecting to a kit-based plugin should follow these rules:

1. **Loopback only:** accept `127.0.0.1`, `localhost`, `[::1]`; reject others. Parse the authority strictly (the .NET `Uri` class can rewrite `http://loopback:port` to `localhost` in `Host`). Reject userinfo, query and fragment in the base URL.
2. `HttpClientHandler`/`SocketsHttpHandler`: `AllowAutoRedirect = false`, `UseProxy = false`.
3. Send `Authorization: Bearer <token>`; send **no** `Origin` header; for bodies send `Content-Type: application/json`.
4. Token source order: explicit setting → `<PREFIX>_TOKEN` env → `bridge.token` file (≤ 4096 bytes, non-empty, printable ASCII).
5. On `401` with no user-entered token, re-read `bridge.token` once and retry once (the plugin may have restarted and minted a new token). **UI/ViewModel pitfall (verified live):** do not copy an auto-discovered `bridge.token` into a user-override textbox/property that re-calls `Configure(BearerToken)` before every request — if you do, the *first* probe after a restart rotates cleanly, but the *second* probe re-pushes the stale UI value so the client treats it as an explicit user override and returns `401`. Leave the explicit-override field empty unless the user typed a token (or sync it back on rotation).
6. Bound response reads (e.g. 1 MB for `/health`, size-specific caps for payloads); apply timeouts.
7. Treat `503` + `Retry-After` as "game not ready", not as failure.
8. Never log the token.
9. **Multi-plugin co-launch:** register your plugin `.dll` on app startup via `BridgePluginRegistry.RegisterOrUpdatePlugin` and resolve all enabled peer `.dll`s via `ResolveLaunchPluginDllPaths` + `FormatSe2PluginsArgument` whenever launching `SpaceEngineers2.exe`. Only write `<PREFIX>_TOKEN` / `bridge-session.json` for your own primary plugin — co-launched peer plugins authenticate automatically via their own Tier-4 `bridge.token`. If `SpaceEngineers2` is already running when a brand-new plugin registers for the first time (probe refuses connection while the SE2 process is active), prompt the user for a one-time SE2 restart so SE2 loads the updated `-plugins:` list (see [CONSUMING.md](CONSUMING.md) §7).

## 7. Attack matrix for acceptance testing

Run against the live plugin (see [TESTING_AND_VERIFICATION.md](TESTING_AND_VERIFICATION.md) §5). Expected results:

| Probe | Expected |
|---|---|
| No `Authorization` | `401` + `WWW-Authenticate: Bearer` |
| Wrong token | `401` |
| `Host: evil.example:<port>` | `403` |
| `Host: 127.0.0.1` (no port) | `403` |
| Any `Origin:` header | `403` |
| Duplicate `Authorization` / `Host` / `Content-Length` | `400` |
| `Content-Length : 5` (space before colon) | `400` |
| Folded header (line starting with space/tab) | `400` |
| `HTTP/2.0` or garbage request line | `400` |
| `POST` with `text/plain` | `415` |
| `Transfer-Encoding: chunked` + `Content-Length` | `400` |
| `Transfer-Encoding: gzip` | `501` |
| `Expect: foo` | `417` |
| Header block > 16 KB | `431` |
| Body > `MaxBodyBytes` (fixed and chunked) | `413` |
| Chunk size `FFFFFFFF`, bad hex, missing CRLF | `400` |
| 17+ simultaneous idle connections | extra connections refused/`503`; server still healthy after they close |
| Connect and close with no bytes | no error log, server healthy |
