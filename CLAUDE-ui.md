# CLAUDE-ui.md

The UI's rules that no single file owns, and where its nodes differ from the scenegraph's on purpose. What each part does is ARCHITECTURE.md's `src/ui`, `src/ui-reactive` and `src/ui-windowing` entries.

## One node concept

A UI element and a scene node (CLAUDE-scene.md) are written the same way: subclass a kind, declare its slots, make it with `new`, `Add` it. Both node types derive from General's `NodeBase<TNode>` (`src/general/cs/NodeBase.cs`), which owns the structure: the name, the parent, the slots, the children in order, and every check on what may go where. A rule about structure goes there, once; a rule only one side has overrides `CheckSlot` or `CheckChild` on that side. What changes the structure is `NodeLinks`, which only each node type's constructor is given: `Node` and `UiNode` keep it private and build `Add`, `Move` and the rest on it, so a game's kind can't skip a join, a hook or an id.

What stays different, and why:

| | Scene | UI |
|---|---|---|
| Tree | `SceneTree`, one root, sim state | `UiRoot`, a tree per layer and per popup |
| Leaving | destroyed for good | removed, and may be added again: popups, islands and the reactive layer rely on it |
| Moving | `Move` takes the node to another parent, keeping its id | `Reorder` within its slot; to another parent, remove and add |
| Identity | recorded ids and handles | the object itself; messages show a number |
| Events | signals, deferred and recorded | delegates and `InputBehavior`, at once, since input has to know whether it was used |
| Ticks, attachments, random, recording | yes | none |

## Rules

- **What arranges children is a kind; what doesn't is attached.** `UiStack` is a kind. `Painter`, `Semantics` and `InputBehavior` are objects a node is given. A panel, a button and a radio group are a setup for a container of any kind, so none of them fixes an arrangement. A widget that draws its own parts or holds a value is a kind (`UiCheckBox`, `UiSlider`).
- **A node keeps its kind for life.** To arrange children another way, build the other container and move them to it, which loses focus. Don't bring back a layout object that can be replaced in place: nothing ever used it (owner, 2026-12-30).
- **A node joins one root for life** (`UiRoot.Join`, or by first being added, realized, opened as a popup or given to a layer), and a subtree is always of one root or none, so taking in a node of a root joins the rest. Until then `Root` is null, and what needs a root, such as a theme's look, isn't known. A kind that holds something only a root can check overrides `ValidateRoot`, which refuses it before anything changes. Code that makes nodes for a root and wants such a failure where it makes them calls `Join` itself, as the reactive layer does.
- **Layers and popups aren't nodes.** Each holds a tree of its own, so popup content inherits its look from the theme, never from what opened it. What does cross (direction, `Enabled`, inherited properties) goes through the popup's owner.
- **State and caches stay apart in a kind.** What the app or the user set is state; measurements, geometry, draw lists and glyphs are caches that can be rebuilt from it. Nothing tells them apart mechanically yet, but saving UI trees will need it ("Not yet").
- **A frame in which nothing changed allocates nothing**, `UiRoot.Update` and `Paint` together (`Frame_InWhichNothingChanged_AllocatesNothing`). Walk children with `foreach` over `AllChildren` or `Children(slot)`, or by index: as an `IReadOnlyList` the view is boxed.

## Not yet

- **Cloning and saving a UI tree**, which will be needed at some point (owner, 2026-12-30). Today a scene that reaches a UI node refuses to record. The structure is ready, since `NodeLinks.Restore` serves either side; what's missing is recording each kind's state, a constructor Dec can call for the kinds whose constructors take arguments, and what becomes of handlers, focus and fonts.
- A scene node that hosts a UI, UI in the world, and scene files or an editor for UI.
