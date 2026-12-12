*** WRITTEN BY AI - MAY OR MAY NOT BE FACTUAL ***
# SE2 Plugin Dev — Lessons Learned (Discord posts)
*** WRITTEN BY AI - MAY OR MAY NOT BE FACTUAL ***

Each post below is under Discord's 2,000-character limit. Copy everything between the `=====` lines.

===== POST 1/7 =====
**🛠️ SE2 Plugin Dev — Lessons Learned (1/7): Getting Started**
We spent a lot of hours learning these the hard way. Hope they save you some time! Verified on SE2 4.1.1.x.
• Plugins are **net9.0** class libraries. A public class implementing `Keen.VRage.Core.Plugins.IPlugin` gets loaded automatically.
• Load it with `SpaceEngineers2.exe "-plugins:C:\full\path\My.dll"`. For more than one plugin, separate them with `;` (in PowerShell, wrap the argument in single quotes).
• Steam will show **"Allow game launch?"** with your `-plugins:` argument. That's normal. Click Allow.
• Reference the game DLLs from `<SE2>\Game2\*.dll` with `<Private>false</Private>` and set `<CopyLocalLockFileAssemblies>false</CopyLocalLockFileAssemblies>`, so **no Keen DLLs ever end up in your output or zip.**
• Only add the refs you actually use: `VRage.Core`, `VRage.Library`, `VRage.Game`, `VRage.DCS`, `Game2.Simulation`, `Game2.Client`, and so on.
• **You don't need Harmony.** Everything below works through the official runtime APIs, `DefinitionManager`, and changing definitions in memory.
• Make it **standalone-first**: the plugin should work without any companion .exe. Read config from `%LocalAppData%\YourPlugin\` and fall back to vanilla defaults.
• Desktop companion apps can target net10, but a net9 plugin can't reference net10 code. Put shared DTOs in a **net9 Contracts** library.
• Free open-source kit (lifecycle, game-thread dispatch, secure loopback HTTP, snapshots): https://github.com/SuperDK7/SE2-ProtoBridge-Core

===== POST 2/7 =====
**🛠️ SE2 Plugin Dev (2/7): Boot Lifecycle & Threading**
• **SE2 creates your plugin TWICE.** The first time is an early bootstrapper pass where `Singleton<VRageCore>.Instance == null`. If it's null, return immediately. No sockets, no events, no UI.
• Your plugin can also load *after* the app is already ready. Check for that (`IsApplicationShown`, or `DefinitionManager` already non-null) instead of waiting for an event that already fired.
• **All engine reads and writes must run on `VRageCore.UpdateQueue`.** Never touch entities or definitions from a worker or HTTP thread.
• ⚠️ **Re-enqueuing with zero delay freezes the queue.** For recurring ticks, always pass a positive delay: `UpdateQueue.Enqueue(action, TimeSpan.FromMilliseconds(33))`.
• Server-side actions (seating NPCs, arming grenades, deleting weather entities) belong on the **in-process server thread**, through `TimerSessionComponent.InvokeOnce(TimeSpan.Zero, ..., TimeSource.GameTime)`, not `UpdateQueue`.
• Closing entities: **always** call `Session.MarkEntityForClose(entity, moveToStaging: true)`. With `false`, the trash-removal system double-closes corpses and the game crashes with an NRE.
• Keen's `Task<T>` must be awaited (or `.SkipWait()`), never polled.
• `DefinitionSetPushed` fires in bursts on the main menu. Coalesce the events into one re-apply instead of re-applying on every one.
• Subscribe to `DefinitionSetPushed` / `BeforeDefinitionSetPopped` with reflection-built delegates, so a signature change in an update doesn't crash you.
• **Steam relaunch trap:** Steam restarts the exe about 5 s after launch. It **keeps `-plugins:` but drops your custom environment variables.** If you pass tokens through env vars, hand them off through a short-lived file instead.

===== POST 3/7 =====
**🛠️ SE2 Plugin Dev (3/7): In-Game UI (Avalonia / VRage.UI)**
SE2's UI is **Avalonia**. Reference `Avalonia.Base`, `Avalonia.Controls`, `VRage.UI` and `VRage.UI.Shared` with `Private=false`.
• ⚠️ **Black-screen trap:** plugins are constructed about 3 s *before* SE2 initializes Avalonia. If you touch `Dispatcher.UIThread` or create a `DispatcherTimer` in your constructor, a null dispatcher gets cached **forever**: the GUI stays 100% black while audio keeps playing. **Create all UI lazily** (for example on the first hotkey press), and only after `UIEngineComponent.ScreenManager` exists.
• Never `new` a `ScreenView` yourself (it throws). Use `screenManager.CreateAdvancedScreen(typeof(MyView), vm, ScreenLayer.Top)`, and give the view a parameterless constructor.
• Call `InitializeInputContext()` in your `InputExclusiveScreenViewModel` constructor. That unlocks the cursor, blocks gameplay input underneath, and makes Esc close *your* screen instead of opening the pause menu.
• **Tiny or blurry text:** SE2 lays out UI on a **1920×1080 design canvas**, so desktop 12 px fonts render at about 6 px and look blurry (worse with FSR). Use `FontFamily("NotoSans")`, only Normal (400) or Bold (700), **font sizes 19–32**, control heights 44–52, and `UseLayoutRounding = true` on the root.
• Keep `Button.Content` a plain string so Keen's hover colors still apply.
• **Invisible mouse pointer** (buttons highlight but you can't see the cursor): screens opened directly on ScreenManager skip `showCursor`. Get `IPlatformWindows` → `.Window`, save `ShowCursor`/`CaptureCursor`, set `CaptureCursor=false; ShowCursor=true; SetCursor(Arrow)`, and **restore the saved values when the screen closes.**
• Detect hotkeys with Keen's `InputDeviceManager` + `KeyboardInputs` on a timed UpdateQueue loop. No P/Invoke needed.

===== POST 4/7 =====
**🛠️ SE2 Plugin Dev (4/7): Grids, Blocks & Rotation**
• SE2's grid cell is **25 cm**. A 2.5 m block = 10 cells, 50 cm = 2 cells, 25 cm = 1.
• Orientation is a **(Forward, Up)** pair of `Base6Directions`: `Forward=0, Backward=1, Left=2, Right=3, Up=4, Down=5`. That gives 24 valid combinations. Forward and Up must be perpendicular: reject the pair if `(fwd>>1)==(up>>1)`.
• SE2 model axes: **Forward = −Z, Backward = +Z, Right = +X, Up = +Y.**
• ⚠️ **SE1 and SE2 armor don't share local axes.** Don't copy SE1 orientations across directly. Examples: the SE2 2×1 slope tip needs **(Backward, Up)** or the ramps flip 180° into sawtooth steps, and the SE2 Half Block is **2×2×1**, not 2×2×2. Pull ground truth from the game's block data.
• **Chairs, seats, beds, toilets, sinks, lockers, panels:** the usable front is local **−Z** and the back is **+Z**. Put the back against the wall and point the front 180° into the room. A seat that "faces the wall" is the classic mistake.
• Blocks are **not centered on their pivot**: each has a bounding-box `Min` offset (for example Min=(-2,-3,-5)), and conveyor ports often sit off-center. Read the real bounds from `DefinitionManager` (`CubeBlockDefinition` + default prefabs) instead of guessing.
• To get a world rotation as block directions: `Base6Directions.GetClosestDirection(Vector3.Transform(Vector3.Forward, orientation))`, and the same with `Vector3.Up`.
• Use **double precision** when transforming world↔grid at planet scale. Spawn things aligned to **local gravity-up**, never world (0,1,0) or `Quaternion.Identity`.
• Some blocks/components exist in the DLLs or definitions but aren't fully live in-game yet. **Test in-game before building a feature on one**, and keep unfinished ones inert rather than half-working.

===== POST 5/7 =====
**🛠️ SE2 Plugin Dev (5/7): Seats, NPCs & FMOD Audio**
**Seats / cockpits**
• Single-player runs a **client session and a server session**. The grid you get from the player controller is a *client* grid. Putting a server NPC into a client seat (`ModelChangingSeatComponent`) crashes with `KeyNotFoundException: Controllable`. Use the **server** `SeatComponent` (check `seat.GetType() == typeof(SeatComponent)`), and board/unboard on the server thread.
• While the player is seated, the copy/paste (grid paste) handler is unavailable. Make sure they're on foot, spawned in, and no menus are open.
**NPCs / definitions**
• NPCs have **3 inventories**: index 0 rejects consumables, so medkits and fuel go in index 1, `ConsumableInventory`. Iterate all `InventoryComponent`s.
• Don't clone `StatDefinition` for per-NPC HP: the HUD health bar freezes and the ragdoll breaks. Drive HP through `Stats.TrySetValue` on a tick instead.
• `Definition.DeepClone()` returns the **shared** instance. Use `MemberwiseClone` for per-entity copies.
**🔊 FMOD: sounds stop working**
• Vanilla `VRage.Audio` has pool bugs. Repeated 3D explosion sounds go silent after a while: one-shot wrappers return to the pool already disposed, and pooled events leak their active count until about the 32nd blast.
• Fix: play your own 3D sounds directly: `IAudioManager.GetEventDescription(evt)` → `createInstance` → `set3DAttributes` → `setParameterByName` → `start()` → `release()` in a `finally`.
• Space out heavy explosion sounds (≥5 s apart) to avoid the SFX-bus ducking bug.
• Never decompile or patch FMOD, Havok or Kythera (licensed middleware, EULA 9A).

===== POST 6/7 =====
**🛠️ SE2 Plugin Dev (6/7): Definitions, Saves & Game Updates**
• **Never write to GameData on disk.** Change definitions **in memory only**, snapshot each original value before the first change, and restore everything on reset, world unload (`BeforeDefinitionSetPopped`) and exit.
• Key snapshots by **reference identity** (`ReferenceEqualityComparer`), not `.Equals`.
• Many settable members live on **base classes**: walk `BaseType` with `BindingFlags.DeclaredOnly`, and check backing fields named `<Name>k__BackingField`.
• If you never save plugin-only GUIDs into entities, worlds saved with your plugin **still load cleanly in vanilla**.
• Changing shared vanilla definitions affects **every connected player** in co-op.
• **Game updates break binaries.** For example `AIMovementComponent.MoveTo` went from 6 to 8 parameters in 4.1.1.84. Recompile against the current Game2 DLLs after every SE2 patch, and use reflection plus loud logging for fragile hooks.
• Retail builds don't include some dev components (for example `DefinitionHotReloadManagerComponent`). Guard with `TryGet` before calling things like `ReloadTrees()`.
• Blueprint `.vrb` files are versioned binary (VR3B + Brotli). Don't hand-write them; let the game's own `IBlueprints` / `EntityBundle` serializers do it.
• Particles don't block raycasts; if smoke needs to block line-of-sight, do the check yourself.
• Acid rain does no damage. Asking for "Rain" on a biome that doesn't have it falls back to something else (Verdure gives a snowstorm). Query each planet's real weather IDs.
• Helpful refs: Keen's **Se2PrototypeHubandSkill** (official, MIT) and **InflexCZE/Veronica** wiki pages (MIT).

===== POST 7/7 =====
**🛠️ SE2 Plugin Dev (7/7): Publishing & Rules**
• **EULA §9A** allows free plugins, decompiling Keen's *managed* code for plugin development, and sharing on GitHub. You keep ownership of your code.
• ❌ **Executable plugins can't go on Steam Workshop or mod.io** (EULA 9A.3). Share them through **GitHub**, the **SE2 Plugin Loader (https://se2pl.dev)**, Keen's Prototype Hub, or Pulsar's PluginHub-SE2.
• **se2pl.dev builds from your source:** you submit a public repo, the path to your plugin `.csproj`, and a pinned **40-character commit SHA**. **Every update = push a new commit + submit the new SHA.**
• Its builder clones **only your repo**, so: vendor any sibling dependencies into the repo, resolve the game folder through overridable properties (`Game2Dir`/`SE2Bin`…), keep Keen refs `Private=false`, and set Release to no `.pdb` + `PathMap` (so your local username doesn't leak into the build).
• Test that the build works from a clean copy of the repo in another folder (no sibling repos, fake Steam path) before you submit.
• ⚠️ **Plugins that download or update their own code at runtime** skip the source-review step that SHA pinning gives you. If you go that route, be upfront with users about it. As a user, trust those plugins accordingly.
• Check licenses before copying code. Some community SE2 repos are AGPL or custom non-commercial.
• **Security:** if your plugin opens a port, bind to `127.0.0.1` only, require a Bearer token by default, and reject non-loopback `Host` headers and any browser `Origin` header.
• GitHub releases for a companion app: self-contained "unzip & run" .exe, no `.ps1`/`.bat`/`.pdb` in the zip (antivirus heuristics), include `SHA256SUMS.txt`, and put a **Download & Play** section at the top of the README.
Questions welcome. Happy building, Engineers! 🚀
