# Space Engineers 2 — Proto Bridge Engineering & Pitfalls Guide

> **Canonical engine reference** for humans and AI agents building or maintaining `net9.0` `IPlugin` bridges with `SE2-ProtoBridge-Core`.
> **Provenance:** the facts below were **live-verified** on SE2 builds `2.0.2.51` → `4.1.1.84` ("Grenades, Grids & Jetpacks"), including full 8/8 kit acceptance on `4.0.0.3169` (2026-12-05) and live smoke + API-shape verification on `4.1.1.84` (2026-12-07). Items marked **(inspected)** were confirmed by read-only metadata/reflection inspection over the local `Game2\*.dll` (assembly version `4.1.1.84`).
> **Rules** live in [DOS_AND_DONTS.md](DOS_AND_DONTS.md); this file explains the engine behaviour behind them.

---

## 1. Platform and plugin loading

- Retail Steam SE2 (AppID `1133870`) loads in-process C# plugins with: `SpaceEngineers2.exe "-plugins:<path>\Plugin.dll"`.
- **Loading multiple plugins (inspected & live-verified):** `Keen.VRage.Core.Plugins.PluginHost.LoadPlugins` splits the `-plugins:` value on **semicolons (`;`)**: `SpaceEngineers2.exe '-plugins:<path1>\PluginA.dll;<path2>\PluginB.dll'` (in PowerShell, wrap the argument in single quotes so `;` is not parsed as a command separator). Because all kit types are `internal`, two kit-based plugins on different ports run side-by-side with isolated loggers, tokens, and zero assembly collisions.
- Any public, non-abstract class implementing `Keen.VRage.Core.Plugins.IPlugin` is instantiated at startup.
- The plugin host is **`.NET 9`** → plugin DLLs must target `net9.0`. Desktop apps may be `net10.0-windows` and share DTOs through a `net9.0` contracts library (a `net9.0` plugin cannot reference a `net10.0` assembly; the reverse works).
- Closing SE2 and launching normally from Steam (no `-plugins:`) disables the plugin completely; the kit never modifies game files.
- Free plugins may be shared on GitHub or via Keen's Prototype Hub; Workshop/mod.io uploads and monetisation are prohibited (EULA §9A.3). Decompiling Keen managed code is permitted *for free plugins in a lawful install* (§9A.1) but decompiled source must never be committed anywhere.

### 1.1 Double boot (bootstrapper pass)
SE2 constructs plugins **twice**: first in an early *bootstrapper* pass where `Singleton<VRageCore>.Instance == null`, then in the real game. Binding a socket unconditionally in the first pass leaks an orphan listener or throws port-in-use in the second.
- **Rule:** return immediately from the constructor path if `Singleton<VRageCore>.Instance is null` (no sockets, no token file, no event subscriptions).
- **Late load:** a plugin may be constructed *after* `OnApplicationReady` fired. Detect with `VRageCore.IsApplicationShown == true` or `Singleton<DefinitionManager>.Instance != null` and run the ready logic immediately, or `/health` stays "not ready" forever.

### 1.2 Steam relaunch strips environment variables
When a launcher starts `SpaceEngineers2.exe` with custom env vars:
1. **Process #1** receives them (`AuthSource=Env`).
2. ~5–6 s later Steam's `SteamAPI_RestartAppIfNecessary` exits it and **relaunches Process #2** under `steam.exe`.
3. Steam **preserves `-plugins:`** but **strips custom env vars** → Process #2 would silently lose its token/port.

Fix (live-verified): the launcher writes a one-shot `%LocalAppData%\<App>\bridge-session.json` (`{port, bearerToken, issuedUtc}`, TTL 180 s) right before `Process.Start`; Process #1 leaves it untouched; Process #2 consumes and deletes it. Delete the file if `Process.Start` fails. A launcher that does not write a handoff falls back to the plugin-generated `bridge.token` in Process #2, so a client holding only the launcher's env token will see `401` until it re-reads `bridge.token`.

### 1.3 Lifecycle events (inspected)

| Member | Type |
|---|---|
| `VRageCore.OnApplicationReady` / `OnApplicationExiting` / `OnApplicationShown` | `System.Action` |
| `VRageCore.UpdateQueue` | `Keen.VRage.Library.Threading.ContinuationQueue` (get-only) |
| `VRageCore.IsApplicationShown` | `bool` |
| `VRageCore.AppDataPath` | `string` |
| `VRageCore.Engine` | `Keen.VRage.DCS.Components.Entity` |
| `DefinitionManager.DefinitionSetPushed` / `BeforeDefinitionSetPopped` | `Action<IDefinitionSet>` (today) |
| `Singleton<T>.Instance` | get-only `T` |
| `ContinuationQueue.Enqueue` | `(Action)`, `(Action, TimeSpan)`, `(ICompletion)`, `(ICompletion, TimeSpan)` |

The kit subscribes to the definition-set events through **reflection with 0/1/2-parameter void delegates** so a signature change in a future SE2 update does not break loading. Keep that tolerance, but **log loudly** whenever a subscription cannot be created (a silent no-op hides stale caches).

---

## 2. Threading

- **Everything** that reads or writes `DefinitionManager`, sessions, entities, AI, weather, particles, blueprints runs on `UpdateQueue`.
- **Zero-delay recursive `Enqueue(action)` starves and freezes the queue.** Recurring ticks must use `Enqueue(action, TimeSpan.FromMilliseconds(33))` (physics / HP / descent) or `500` (directors / session watch).
- Stop recurring loops on exit or shutdown can hang.
- Keen's `Keen.VRage.Library.Threading.Task` / `Task<T>` are custom awaitables. Use `GetAwaiter()` → `IsCompleted` / `OnCompleted` → `GetResult()` (the kit's `Se2VRageTaskHelpers.ContinueVRageTask`). Never poll or block them.
- HTTP → game thread: `TaskCompletionSource<T>(RunContinuationsAsynchronously)`, bounded timeout (10 s), single-shot completion (`Interlocked` / `TrySet*`). Using `ManualResetEventSlim` caused real `ObjectDisposedException` races when SE2 was slow (world load, async blueprint commit).
- If the queue is unavailable or times out: respond `503` + `Retry-After: 1`. Never run the engine call on the HTTP thread.

---

## 3. Definitions: mutation, snapshot, cloning

### 3.1 Save safety (verified P0-10)
Worlds saved with live plugin entities that use **only vanilla prefabs and in-memory mutations** load cleanly in vanilla SE2 without the plugin. This holds only if you: never write `GameData`, never persist plugin-created GUIDs into entities, and restore in-memory edits on unload.

### 3.2 Base-class reflection walk
Many definitions inherit mutable members from abstract bases (e.g. `GunToolDefinition` inherits `MaxAngleDeviation`, `RoundsPerMinute`, `CooldownTime` from `ProjectileWeaponBaseDefinition`). `target.GetType().GetProperty/GetField` misses private setters, `<Prop>k__BackingField` and base-declared private fields. Walk the hierarchy with `DeclaredOnly` per level (`BridgeReflectionHelpers`). Caution: subclasses may hide a base member with `new`; a leaf-type `GetProperty("Definition")` then throws `AmbiguousMatchException` (use the strongly typed reference or `DeclaredOnly`).

### 3.3 Snapshot rules
Reference-identity keys, record once, atomic rollback on a failed write, restore on reset/pop/exit, post-restore actions for derived state (rebuilding loot `DiscreteSampler`, `ReloadTrees()`, clearing cached FOV cosines). See [ARCHITECTURE.md](ARCHITECTURE.md) §8.

### 3.4 Cloning traps
- `Definition.DeepClone()` returns the **shared singleton**. Use CLR `MemberwiseClone` (cached `MethodInfo`) for per-entity copies; it is shallow.
- **Never replace an entity's `StatDefinition` with an unregistered clone** (P0-3): it breaks `StatCollectionComponent.UpdateStatHandler` (`[Clients]` RPC) → frozen HUD bars, missing client ragdoll death. Keep the registered vanilla definition and drive per-entity values on a 33 ms tick instead.

---

## 4. Scene and entity discovery (inspected)

- `Singleton<VRageCore>.Instance` is a `Keen.Game2.GameApp`, which declares a **non-public** instance property `CoreScene : GameCoreScene`. Reflection must include `NonPublic`.
- No `GameCoreScene` exists as a static member anywhere in `Game2*` / `SpaceEngineers2` (0 of 24,683 types). Do not scan for one.
- `Entity.ForEach<TFeature>(Action<TFeature>, bool)` is public and the preferred way to enumerate components. `Entity.Components` is a private field of type `ImmutableArray<Component>` (fallback only; a default instance throws when enumerated).
- `Entity.Get<T>(StringId)` / `TryGet<T>(StringId)` exist for keyed lookups.
- Sessions hang off `GameCoreScene.GameClient` / `GameServer`; always skip sessions with `IsUnloading`.
- When reflecting over loaded assemblies, per-member `try/catch`: some Keen types reference assemblies that are not loadable outside the editor (`VRage.Plugin.Editor`), and one `FileNotFoundException` aborts the whole scan if not guarded.

---

## 5. Engine facts that matter only if your plugin does X

These are **domain-specific engine notes** for reference, not rules for the kit itself.

### 5.1 Blueprints, grids and import
- Block identity is a **definition GUID** (not SE1's `TypeId/SubtypeId`). Base cell is 25 cm; large = 10 cells (250 cm), medium = 2 (50 cm), small = 1 (25 cm).
- `CubeBlockDefinition.BoundingBox` is a `BoundingBoxI` in **inclusive** integer cells. Validate with `Max >= Min`; never `IsEmptyOrInvalid()` (rejects 1-cell-thick blocks); size = `GetSizeIncludingMax()`; never divide integer bounds by `0.25`.
- Emit **`_Server`** prefab GUIDs; `_Client` prefabs break `SE1GridsToImport` / `GridBuilder`.
- `SE1GridsToImport` record: `<guid>|px|py|pz|h|s|v|fwd|up|integrity|` (10 pipe-terminated fields, **no `#` comment lines**). Orientation uses `Base6Directions` (`Forward=0, Backward=1, Left=2, Right=3, Up=4, Down=5`); forward and up must be orthogonal (`(fwd>>1) != (up>>1)`).
- Native `.vrb` blueprints are `VR3B` binary (Brotli chunks), layout changes between builds: **never hand-serialize**; use SE2's `IBlueprints` (`CreateAsync` → `UpdateGridData` → screenshot/icon → `CommitAsync`) with `LegacyBlueprintImporterComponent.ImportGrids()` as fallback.
- `Keen.VRage.Core.Game.Systems.EntityBundle.Add(..., isRoot: true)` is mandatory; with the default `false`, `PasteGrid` crashes SE2 (`IndexOutOfRangeException`). Validate with `BlueprintHelpers.ValidateBundle`.
- Live ghost preview requires a **possessed** `ToolbarInputHandlerComponent` (`ObserverControllable?.Controller != null`, `HasCopyPasteHandler != false`, `IsToolbarActive != false`); an unpossessed one crashes SE2.
- **Magnetic Plates & Grid Groups (`4.1.1.84+`, inspected):** `MagneticPlate50` / `MagneticPlate250` attach via `MagneticBlockComponent` (`LockedEntity`, `IsLocked`) while multi-grid groupings live on `CubeGridGroupsComponent.RootGroups` (`PooledList<GridGroup>`). Per-block `CubeBlockComponent.Grid` and `HierarchyComponent.Parent` still point to each block's immediate grid, so `Se2SceneDiscoveryHelpers.TryResolveOwningCubeGrid` returns the immediate owning `CubeGridComponent` (not magnetically locked sibling grids).
- **Block Schematics (`4.1.1.84+`, inspected):** contract-reward schematics (`BlockSchematicItemDefinition`) inherit from `ConsumableDefinition` (`BlockSchematicServerSessionComponent` / `BlockSchematicClientSessionComponent`).
- Physics: SE2 content sets `GravityMultiplier = 2`; thrust draw is all-or-nothing; no thruster flame damage; mass is not a sum of component masses.

### 5.2 AI, spawning and gameplay
- Apply weapon spread/range edits **before** solving `AITargetingDefinition` hit-chance thresholds (P0-12); do not clamp `PreferredHitChance` up to vanilla `0.052` for long-range roles.
- Align spawned entities to local planet-up, never world `(0,1,0)`.
- NPC ownership: `ownerId "2"` hostile, `"1"` colony ally; `GetDefaultOwner()` is the local player.
- NPC loot uses `NPC_AmmoLootTier` + `NPC_LootAll`; append consumable tiers and rebuild `DiscreteSampler` keeping the leading `NoItemProbability` bin. Filter out `BlockSchematicItemDefinition` when scanning `ConsumableDefinition` subtypes unless you intend to drop block schematics.
- Perception FOV caches cosines (`_cosPrimaryFOVHalf`, `_cosSecondaryFOVHalf`): clear them when you change FOV. `AIControllerConfiguration.WakeDistance` (400) / `SleepDistance` (500) bound effective sight.
- Weather: query each planet's exact biome weather `StringId`s (generic `"Rain"` falls back to Snowstorm on Verdure).
- `CharacterMovementComponentDefinition` is shared by players and NPCs for ground movement: compensate NPC movement when buffing the player. Jetpack NPCs (`4.1.1.84+`, inspected) use dedicated `NPC_JetpackMovementComponentDefinition` and `NPCJetpackFuelComponentDefinition` definitions separate from the player's `JetpackMovementComponentDefinition`.
- Co-op: shared vanilla definitions mean player-side edits apply to **all** connected players.
- **Throwables & Jetpack NPCs (`4.1.1.84+`, inspected):** native Frag Grenades and Flashbangs exist under `ThrowableToolDefinition` (inherits `Definition` directly, **not** `ProjectileWeaponBaseDefinition`) paired with `ThrowableFuseDefinition`, `ThrowableExplosionDefinition`, `ThrowableShrapnelDefinition`, `ThrowableFlashDefinition`, and NPC AI subtrees (`GrenadeThrowSubtree`, `GrenadeReactionSubtree`, `GrenadeWatcherSubtree`). Male and female Renegades & Boatmen jetpack NPC variants (`JetpackNPCPerceptionProfileDefinition`, `CharacterJetpackRagdollComponentDefinition`, `JetpackExplosion`) and explosion ragdoll knockback are also native as of `4.1.1.84`.
- **Remaining engine caveats:** direct `ExplosionsServerSessionComponent.CreateExplosionAsync` calls returned `ok` without visible/audible client effects when tested pre-`4.1.1.84` (re-verify before calling directly); Acid Rain deals no damage; small floating loot hides in tall grass; `ShootAtTargetNode` caches weapon stats per burst.
- Coalesce `DefinitionSetPushed` bursts during main-menu load (set a pending flag, apply on a 500 ms tick, detect world entry with `ReferenceEquals(_lastServerSession, serverSession)`); the naive approach logged ~1,500 redundant lines per boot.

### 5.3 SE2 AppData paths

SE2 itself reads/writes under `%AppData%\SpaceEngineers2\AppData\` (`Blueprints`, `SE1GridsToImport`, `SE1ImportedGrids`).

---

## 6. After every SE2 update

Reflection fallbacks fail silently. Re-verify (see [TESTING_AND_VERIFICATION.md](TESTING_AND_VERIFICATION.md) §6): lifecycle event signatures, `DefinitionManager` event signatures, `UpdateQueue.Enqueue(Action, TimeSpan)`, `GameApp.CoreScene`, `Entity.ForEach`, then run the in-game acceptance checklist and read `bridge.log` for `WARN`/`ERROR`.
