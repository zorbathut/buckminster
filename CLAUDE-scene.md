# CLAUDE-scene.md

The scenegraph (`src/scene`, namespace `Buckminster.Scene`): one hierarchical node concept for every tree, whose trees are sim state that ticks, clones, saves and checksums. The design and its owner decisions are in the plan the package came from; this file holds the rules no single file owns, and what's knowingly left out.

## Map

- `SceneTree.cs` — the tree: the environment unit. Node table, signal queue, the tick and its phases (the Areas phase included), clone/checksum/save, and the thread's active-tree stack that handles resolve against.
- `SceneTrees.cs` — a run's trees as their owner (the stage, src/stage) holds them: lineage ids, when trees are built, the tree-major tick.
- `Node.cs` — the abstract node: slots and children, lifecycle hooks, attachments, signal connections, and recording (`RecordState`).
- `Slots.cs` — `Slot`, slot declarations, a kind's space, and the stored per-slot children.
- `Signals.cs` — `Signal` and `Signal<T>`, the keys kinds declare signals with.
- `Ids.cs` — `TreeId`, `NodeId`, `Handle<T>`.
- `Group.cs`, `Node2D.cs`, `Area2D.cs` — the plain holder, the positioned holder (with its visibility and tint), and the overlap-reporting rect.
- `Sprite2D.cs`, `ColorRect.cs`, `Camera2D.cs` — the drawing kinds: an image by key, a flat rect, and the view with its fit. Nothing draws them yet. `Transform2F` is General's (src/general/cs).
- `SceneRecording.cs` — what nodes see while being recorded (the tree, the purpose), `SceneTransient`, Dec's process-global setup, `ToHandle`.

## Rules

- **Every field of a kind is state or marked `[SceneTransient]`.** A kind records its fields in `RecordState`, base first, each under its own field name; `Node` records its own structure before it. A field left out silently drops out of clones, saves and checksums. `SceneRecordCoverageTests` enforces this for every type the scene records; a game's kinds aren't checked. A transient field is only ever set within one call.
- **A tree's state reaches only its own live nodes.** Recording refuses a node from another tree, a node never attached, or a destroyed one; across trees, hold a `Handle<T>`. The engine's own references between nodes that can outlive their target (connections, queued signals) are `NodeId`s, so a destroy never strands one. A container that is shared outside the tree but isn't a node (a `List` two trees both hold) is a hole the check can't see.
- **A tree is recorded and ticked only between calls.** `Clone`, `Checksum`, `Write` and `Tick` refuse to run from inside the tree's own tick, hooks or drain, where its state is partway through a change.
- **Saves are same-build snapshots.** `Write` is Dec XML of private field names and type names: a renamed field, handler or type breaks it. A durable save format comes with scene files, with its own decision.
- **Restore runs no hooks.** A clone or a read is complete state: no hook runs, so anything a node caches lives in recorded state or is recomputed on demand. Dec does construct each node with its parameterless constructor before recording into it, so a kind's constructor runs on every clone and read: it only sets defaults and builds required children, which recording then replaces. That costs allocations, never a duplicate child.
- **Order is total.** Children traverse and tick in slot declaration order, then list order. Ticks go by `TickPriority`, ties in tree order, from a list taken at the start of the tick. Attachments sort by type full name, ordinal. Signals deliver first in, first out, with connections fanned out at the emit in the order they were made.
- **Signals are deferred only.** A kind declares its signals as static `Signal`/`Signal<T>` fields. `Emit` queues one delivery per matching connection, and the tree drains the queue after each phase until it's empty; 100,000 deliveries in one drain is called a loop and throws. A delivery leaves the queue even when its handler throws, so nothing is delivered twice. A direct method call is the immediate path. A handler is a method found by name, taking nothing or the argument, checked against the signal at `Connect` and against the argument at `Emit`; an overloaded name is refused. Emitter and target are in the same tree.
- **Lifecycle.** A node is never attached (fresh from its constructor) or in a tree, or destroyed: there's no removed-but-alive state. Adding a subtree to a tree runs `EnteredTree` top-down, then `Ready` bottom-up, once per node lifetime. `Move` keeps ids and runs no hooks. `Destroy` is immediate: the whole subtree is closed first (nothing is added to it or moved in or out), `ExitingTree` runs bottom-up, then ids die, so connections and queued signals naming them resolve to nothing. A hook may destroy anything, itself and the root included; each `ExitingTree` still runs once, and the destruction completes even when a hook throws. A child added in `EnteredTree` enters and readies at once, ahead of the rest of its parent's subtree.
- **Space.** A spatial kind places its node in a space (`Node2D`: 2D), and a child lives in its parent's space or none, so a transform always composes up to its space's root. The space is read from the kind's type in one place (`NodeSpaces.Of`). 2D space is y-down on screen with (0, 0) at the top-left, as Godot's canvas, so a positive rotation turns +x toward +y, clockwise on screen, and a rect's min is its top-left.
- **Phases.** A tree's tick runs its phases in order, delivering the signals each queued before the next: Tick, then Areas. A run's trees tick tree-major, in add order: each runs every phase before the next tree starts, so no tree sees another's same-tick result.
- **Sim reads only its input frame.** A tree's tick is handed the tick's `InputFrame` (src/input), which `Node.Input` serves for the length of the tick, its hooks and handlers included, and throws outside one: a tree built at the stage's start has none in its `Ready`. Game modules, the presentation side, keep reading window events.
- **The lockout.** While a tree is busy (a tick, hooks, a drain) it holds core's `SimLockout`, under which the live-state services refuse: `Window`'s held-key and held-button queries and `Gamepad`'s button and axis queries. A service whose answer differs between runs of the same sim (live input, so far) refuses under it. It covers only those so far: render, audio and the clock aren't checked, and game modules' own `Tick` runs outside it.
- **Lineage ids are minted in add order.** `SceneTrees.Add` gives the next `TreeId` from 1, which handles record, so a game adds its trees in the same order every run. A tree added before the stage starts is built there, hooks and all; one added later is built at once; either ticks from the next tick.
- **Areas.** The Areas phase finds every pair of overlapping `Area2D`s in tree order, by their rects in the tree's space (half-open), and emits `Exited` for each pair that stopped, in the order the pairs began, then `Entered` for each that started, each on both areas. The overlap set is tree state. A pair losing an area to destruction ends without a signal. A rotated or skewed area is refused there, since its rect wouldn't stay axis-aligned; the refusal comes after the Tick phase ran, so it leaves that tick half done, as any throw from a phase does.
- **Handles resolve in the active clone.** `SceneTree.Activate` pushes a tree for the thread. Ticks, hooks and drains activate their own tree, and a handle resolves in the innermost active tree of its lineage. With none active it throws rather than guessing.
- **Dec's configuration is the scene's.** The scene sets Dec's process-global `Config` once: recorder_enumerator's converters, Dec's info and warnings routed into the engine log, and its errors and exceptions thrown. The scene's own refusals reach the caller through Dec's exception handler, so a game that also writes `Dec.Config` (src/dec's ARCHITECTURE entry) can silence them.

## Accepted limitations

- **Depth.** Browsers give WebAssembly a stack .NET can't see (Safari's Web Workers, about 450 KB), so Dec counts nesting instead, under browser limits on every platform (src/dec's `DecLimits`, owner call, 2026-12-18): it splits deep records onto a shallow stack, so a tree's depth doesn't bound recording (`Record_ADeepTree` pins 300), but data nested more than 32 deep where Dec can't split it, a kind's own unshared structure, is refused, on desktop as in a browser. The scene's own walks (pre-order, global transforms, hooks) still recurse once per tree level, measured to no depth on a browser's stack.
- **Value types.** General's value types (`Vector2F`) have no Dec recording, so `Node2D` records its position and scale as separate floats. A Dec converter would be the fix, but Dec scans for converters once per process, so one in a later-loaded assembly is missed depending on load order.
- **Floats.** The sim API is float (`Vector2F`, radians, `double dt`) until PLAN.md's fixed-point math. `Transform2F.FromParts` calls `MathF.Cos`/`Sin`, which is platform libm, so transforms are deterministic on one machine and build only.
- **Checksums.** NaN makes equal states checksum apart, since Dec hashes float bits. `SceneTree.Checksum` refuses NaN in the engine kinds' floats only.
- **Areas are quadratic.** The Areas phase compares every pair of a tree's areas each tick. A broad phase is the fix once a port has enough areas to notice.
- **Saves.** A save holding recorded delegates or coroutines loads only in the build that wrote it, and records don't move between CoreCLR and Mono (src/dec/vendor/VERSION.txt).

## Not yet

- Drawing the 2D kinds (a scene-render package) comes next, then coroutines and delegate connections.
- Pads, press counts and typed text in the input frame; a scriptable input source for tests and replays; UI-filtered input once UI joins the stage.
- Lockout coverage for render, audio, the clock and module ticks.
- Removing a tree, or replacing one in place (loading a save); tearing trees down at shutdown, so `ExitingTree` runs then.
- Area shapes beyond the axis-aligned rect.
- Scene files, variants and nested overrides; whether an override may remove a base child.
- Several trees cloned together; the two-process determinism harness; permanent ids for reattaching saved nodes.
- A dirty-flag cache for global transforms; a deterministic dictionary.
