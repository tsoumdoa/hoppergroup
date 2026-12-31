# HopperGroup

HopperGroup is a Grasshopper plugin that automatically manages group membership when objects are dragged on the canvas.

aectooling by tomoS

## Features

- New objects stay independent even when placed over a group. This includes search, ribbon and file drops, paste, duplication and inserted definitions. Existing links in a pasted selection are preserved.
- Drag the object and release it with its center inside a group to join the innermost eligible group. You can start and finish inside the same group. Clicking, dragging another object or refreshing an unchanged layout leaves the new object alone.
- Protects components and groups from unrelated overlaps until they clear the exit buffer. They can still enter a nested child or move to a sibling after leaving the source outline.
- Prefers the nearest enclosing ancestor and its descendants when a member leaves a nested group. A locked or moving group that still holds the member prevents duplicate placement.
- Keeps every group in a chain together when all its contents move together, whether you drag a title or the components. Automatic transfers keep at least one visible member in each previously visible group.
- Keeps surviving contents in the parent group when a nested group is deleted or ungrouped.
- Adds a dragged group to another group when its whole bounding box fits inside the destination, measuring Blob groups by their contents as Grasshopper does.
- With the canvas focused, select exactly one group plus one or more non-group objects and tap `G` twice to add those objects to that group immediately, in one Undo step. Existing members are skipped; a selection already in the group reports `Already in 'Name'`. This explicit command also works with `[lock]` groups.
- With two or more groups selected (for example a component, a group to nest, and the destination group), hover the destination group and tap `G` twice: the innermost selected group under the cursor receives everything else selected, in one Undo step.
- For other selections (no group, only one group, or two or more groups with no selected group under the cursor), tap `G` twice, then click anywhere inside the destination group (including a component or empty space). The innermost group under the cursor receives the captured selection. A group-only selection can be nested this way. Press `Esc` to cancel. All GG flows use the larger of 650 ms and the system double-click interval and show feedback such as `Last: +3 → 'Inputs'`.
- With both plugins updated, one canvas Escape cancels a pending GG destination and steps back one level in HopperDraw. Starting a drawing shortcut or leaving the canvas for a text field also cancels the pending destination. Mixed taps such as G, D, G do not activate GG. When another canvas handler such as Ditto has already claimed Escape, GG stays armed until the next Escape.
- Formatting with HopperFormat (`FF`) does not change membership. Later drags and Refresh keep the members it moved. See [Development Notes](#development-notes) for how it is recognized.
- Provides manual refresh and optional debug logging.
- Groups with `[lock]` anywhere in their nickname (case-insensitive) opt out: drag, placement, nested-group handling, deletion promotion, and Refresh never edit their membership. They are skipped as automatic destinations, so the next eligible containing group is used, or none. Explicit GG additions can still target them.
- HopperDraw annotations never join or leave a group automatically, whether drawn, dragged or refreshed. Moving an independent annotation leaves pending component moves alone. Add them with `Ctrl+G` or GG; they then move with their group, and stay in it until removed by hand.
- Marks cached group regions dirty when groups are created or deleted.

## Compatibility

- Rhino 8 / Grasshopper.
- Current build targets: `net48`, `net7.0`, and `net7.0-windows`.

## Installation

After the package is published to Yak:

```bash
yak install hoppergroup
```

For manual installation, build the project and copy the appropriate `HopperGroup.gha` output into a Grasshopper libraries or package location.

### Replacing a manual installation

Keep only one copy. A `HopperGroup.gha` copied by hand (for example 0.2.2) is not updated or removed by the package manager.

1. In Grasshopper, open `File > Special Folders > Components Folder`, where manual copies usually live (`%AppData%\Grasshopper\Libraries` on Windows). Then close Rhino.
2. Move `HopperGroup.gha` out of that folder to a backup location.
3. Install `hoppergroup` from Rhino's `PackageManager`, or with `yak install hoppergroup`, then start Rhino.

To go back, close Rhino, uninstall the package and restore the backup.

Saved definitions need no changes: the component ID, inputs and outputs are the same as in 0.2.2. The behavior differs:

- `GG` replaces the `F6` shortcut.
- New objects stay independent until you drag them. 0.2.2 grouped them where they landed.
- Only one enabled HopperGroup component controls each document. Others report that they are inactive.
- Groups with `[lock]` in their nickname are left alone.

### With other Hopper plugins

Each plugin installs and updates on its own. Coordination with HopperDraw needs HopperDraw 0.4.10-beta or newer. Earlier versions do not report their drawing shortcuts, so press `Esc` to cancel a pending GG before drawing.

HopperFormat needs no particular version and does not have to know about HopperGroup.

## Component Reference

The component is available under `Params > Util > Hopper Group`.

### Inputs

- `Enabled`: turns the automation on or off. Default: `true`. Grasshopper's own Disable command also stops the automation.
- `Exit Scale`: multiplier for the removal buffer. On each axis the buffer is `min(max(1.5 × object size, 40), 120) × Exit Scale` canvas units. The 40–120 clamp applies before scaling. Increase it for a less sensitive exit; set it to `0` for no buffer. Values are clamped to 0–1000, and an invalid number (NaN) uses the default `1`. During a member drag, the exit reference for each non-carried group starts with its settled outline and extends to cover its current stationary members with Grasshopper's Box padding.
- `Refresh`: toggle to process pending moves, unplaced objects and manual membership edits. Repeating Refresh on an unchanged layout preserves accepted placements. Skips `[lock]` groups. `Ctrl+Z` undoes changes.
- `Debug`: writes debug messages to Rhino command history and the `Log` output.

### Outputs

- `Status`: `Active · N groups`, `Off`, or `Inactive (another HopperGroup is active)`, plus feedback from the last operation (for example, `Last: +1 → 'Inputs'`).
- `Groups`: number of groups being tracked (excluding `[lock]` groups).
- `Changes`: membership changes from the last operation.
- `Log`: the most recent 200 debug lines. Rhino command history receives every debug message.

## Development

Install the .NET 10 SDK to build the solution and run both executable test suites. The plugin itself also builds with the .NET 9 SDK. The Windows input suite requires Windows and the Windows Desktop runtime; the portable shell scripts/installers work in Git for Windows sh and macOS, but the full gate and release checks need Windows.

```bash
dotnet build HopperGroup.csproj
dotnet build HopperGroup.slnx
dotnet run --project tests/HopperGroup.RegressionTests
dotnet run --project tests/HopperGroup.WindowsInputTests
```

`HopperGroup.slnx` is the single solution and includes the plugin and both test runners. Tests are console programs: use `dotnet run`, not `dotnet test`. SDK 9.0.3xx or newer understands the solution format; building its .NET 10 test projects requires SDK 10.

Plugin build outputs:

- `bin/Debug/net48/HopperGroup.gha`
- `bin/Debug/net7.0/HopperGroup.gha`
- `bin/Debug/net7.0-windows/HopperGroup.gha`

Close Rhino before rebuilding if the plugin is loaded.

Install the tracked local pre-commit hook once per clone (Git for Windows includes the required shell):

```bash
sh scripts/install-hooks.sh
```

Or from PowerShell:

```powershell
./scripts/install-hooks.ps1
```

Both installers set `git config core.hooksPath .githooks`. The hook skips commits with no staged code or tooling changes. It watches `*.cs`, `*.csproj`, `*.sln*`, `Directory.Build.*`, `tests/**`, `.githooks/**`, and `scripts/**`; otherwise it builds every plugin target and runs both test suites. It uses quiet, incremental Debug builds to share normal development outputs and avoid a second Release build cache. Restore stays enabled so fresh clones work. It prints elapsed time and failure details.

The hook checks the working tree without stashing or changing the index, so partially staged edits and untracked work remain safe. If unstaged or untracked code/tooling exists, it warns that the staged code may differ from what was tested. Stage the intended changes and rerun when that distinction matters. To run it manually, use `sh .githooks/pre-commit`; to bypass a gate when necessary, use `git commit --no-verify`. These are local quality gates; no CI is configured.

## Release / Yak Packaging

Create a local Yak package with:

```bash
./scripts/release-yak.sh 0.2.8
```

Run the Bash release script on Windows (Git Bash) with the .NET 10 SDK. It first runs both the regression and Windows input checks. If they pass, it updates `HopperGroup.csproj` and `yak/manifest.yml`, builds all Release targets, stages the Rhino 8 multi-target package under `artifacts/yak/stage/`, and writes the final `.yak` package to `artifacts/yak/`. Failures restore the source versions until a push succeeds; a failed test-server search after publishing keeps the published version.

If this is your first Yak publish from this machine, log in first:

```bash
"/Applications/Rhino 8.app/Contents/Resources/bin/yak" login
```

On Windows, use PowerShell:

```powershell
& "C:\Program Files\Rhino 8\System\Yak.exe" login
```

The release script finds `yak` on PATH or in the default Rhino 8 macOS/Windows location. Set `YAK_BIN` to override the executable path.

To rehearse publishing on McNeel's daily-wiped test server:

```bash
./scripts/release-yak.sh 0.2.8-beta.1 --push-test
```

To publish to the public Yak server:

```bash
./scripts/release-yak.sh 0.2.8 --push-public
```

Close Rhino before rebuilding if the plugin is loaded. Public Yak package versions cannot be overwritten after publishing; bump the version if a pushed release is wrong. Generated release artifacts live under `artifacts/yak/` and are ignored by git.

## Development Notes

An ordinary component enters by its canvas-space center. A group enters only when its whole footprint fits, and stays protected from unrelated groups until its footprint clears the buffered boundary. Each object uses its own size for the exit buffer. The buffer is limited by both the stored reference and the outline at the start of the move.

Inside the source outline, a member can transfer into an explicit descendant. Outside the outline, it can also transfer to another branch under a common ancestor while still inside the buffer. The nearest enclosing ancestor and its descendants take precedence over unrelated overlaps. When several destinations qualify, a nested child wins over its parent. Smaller areas and then stable group IDs break remaining ties.

The manager plans each gesture from one layout and records all affected groups before editing membership. A group cannot grow around a second object and capture it in the same drop. If a keyboard or script move precedes a drag, the drag uses the updated parent links and outlines even without an intervening Refresh. Each stationary nested group contributes its own padding to the exit boundary.

Refresh handles pending moves and unplaced objects, preserves previously accepted drops, and updates the reference outline. An explicit membership edit can make a newly expanded child eligible for stationary members of its parent. An ungrouped object can enter a group created, unlocked or manually edited since its last placement, even if other objects moved before Refresh. Undoing a deletion restores the object's previous placement, including a drop outside all groups.

Deleting or ungrouping a nested group promotes its surviving direct contents to its parent groups. Surviving nested groups keep their descendants. If several nested groups are deleted together, their contents pass through to the nearest surviving parents; deleted components are skipped. Native Ungroup/Delete and the membership transfer share one Undo step.

Dragging a group title or moving all its components together carries the group and every enclosing group whose contents moved together. The first ancestor with stationary contents stays in place. In a group containing only components, a selected majority moving together also keeps the group intact. Moving one component out of a two-component group still removes it.

If a split move would remove every visible member with no replacement, the least displaced member stays. Ties follow the group's original membership order. Empty nested groups and missing objects cannot serve as the last visible member. To intentionally remove the final member or dissolve a group, use Grasshopper's manual membership commands or Ungroup.

Component movement is tracked using pivots, so resizing labels or other layout changes do not count as component drags. Scribbles retain center-based movement tracking because their corner pivots change when rotating in place. Matching movement offsets allow one canvas unit of layout rounding. When the group itself is selected, this also preserves members whose movement rounds to zero during a small group drag. Empty nested groups and members without usable canvas bounds do not prevent the tracked members from carrying their group. Containment and exit distances still use the visible bounds and object centers described above.

For objects with an established layout, moves made outside a canvas drag, such as keyboard or script repositioning, are reconciled on the next manual `Refresh` or component or group drag. Before the first layout snapshot after insertion, a loose object's final position is treated as part of insertion. Groups whose members all translate together keep their membership. Clicking without moving anything leaves pending moves untouched.

An undoable layout command such as HopperFormat is the exception. HopperGroup recognizes it from the undo record, not its name: the record holds only position or layout changes, arrives when positions or sizes have already changed, and Alt alone, the mouse buttons and canvas interactions are inactive. The current links and outlines are then accepted, as they are after Undo. Refresh leaves the moved or resized objects where the command put them. When HopperFormat publishes the IDs of the objects it changed, unrelated moves remain pending until Refresh or a drag. With older versions and other commands that omit those IDs, HopperGroup accepts all pending moves along with the layout. An unrelated resize since the last layout can have the same effect on a record without IDs that includes a size change. Until the first click or drag on the canvas, a new panel that is only resized is not recognized. Grasshopper's Alt+arrow nudge and Align record before moving, so they are still reconciled later.

When an external group move is followed by a member drag, the drag uses the group's translated boundary at mouse-down. Individual members can still leave that boundary. Completed Undo and Redo operations reset the stored layout so later movement or Refresh preserves the restored memberships. Replaying a HopperGroup membership change marks the document as modified, including after a save.

Disabling the component, either through `Enabled` or Grasshopper's Disable command, detaches the canvas and document handlers. Movement, placement, Refresh, and undo/redo do not trigger membership work while disabled. Re-enabling captures the current layout without replaying moves made while disabled.

Manual additions and removals update the boundaries used for pending external moves, including nested groups. Adding a member at a group's destination after a coherent external move keeps the original members together. Existing members are checked against the revised boundary at their settled positions so a large move can still leave the group. Unrelated groups retain their pending movement history, including when membership is added with GG. Both GG additions and drag destinations reject nesting a group inside its own descendant.

GG adds direct membership without removing any existing membership. Selecting a parent group and a component already in its nested child adds the component directly to the parent as well; the child and its membership stay intact. Instant GG and click-destination GG share this behaviour and the same membership Undo action.

When a new object is manually grouped before the next Refresh or canvas drop, that membership uses its current position unless every member of the group moved together. Clicking a newly grouped selection preserves its manual memberships even over overlapping groups. Refresh after a manual addition establishes the boundary for later individual moves.

Run the isolated membership regression checks with the .NET 10 SDK:

```bash
dotnet run --project tests/HopperGroup.RegressionTests -c Release
```

These checks compile the production manager against a simulated canvas, group geometry, undo-record server, and completed undo/redo notifications. They exercise entry and exit at depths 1 through 10, title and component drags, shared and locked parents, simultaneous drops, Refresh and external moves. The tests replay membership actions or explicitly restore positions and links before raising host undo/redo events. Live Grasshopper canvas interaction and undo/redo restoration still require host verification.

On Windows, GG intercepts keys on the focused Grasshopper canvas before the editor can forward them to Rhino. It consumes both taps and their translated characters, requires physical releases between taps, and leaves text fields, modified keys, native canvas interactions, and reserved navigation/menu bindings available to the host. Multiple enabled HopperGroup components share one shortcut owner. Document changes, focus changes, other keys, mouse clicks, and wheel events reset incomplete gestures. Non-Windows builds retain the managed canvas key callbacks.

A lone `G` with a selection is also consumed. It is not replayed after the tap window: Rhino's `SendKeystrokes` targets its current command line rather than the original Grasshopper key context, and delayed input could reach a different command or focus state. With no selection, `G` is left to the host.

Run the Windows input checks with the .NET 10 SDK on Windows:

```powershell
dotnet run --project tests/HopperGroup.WindowsInputTests -c Release
```

To exercise HopperDraw's production Windows input hook in both installation orders, run the following from this repository with HopperDraw checked out beside it.

```powershell
dotnet run --project tests/HopperGroup.WindowsInputTests -c Release "-p:HopperDrawRoot=$((Resolve-Path ../HopperDraw).Path)"
```

The regression suite can also check HopperDraw's annotation ID against its source. Set `HopperDrawRoot` as an environment variable to enable it; the Windows input suite reads the same variable.

These Windows input checks compile the production manager and native hook against real WinForms controls and a simulated GH document. They exercise queued keyboard messages, `TranslateMessage`, editor `KeyPreview` forwarding, text typing, focus, physical repeat, handle recreation, multiple component ownership, and coexistence with another canvas shortcut hook in both installation orders. A live Rhino/Grasshopper smoke test is still needed for the host's native interactions and plugin integration.

`CanvasShortcutHook.cs` is kept in sync with the
[canonical HopperFormat source](https://github.com/tsoumdoa/hopper-format/blob/main/CanvasShortcutHook.cs).
Keep HopperGroup's key policy in `CanvasShortcutHook.Policy.cs`. Each build
compiles its local copy of the handler.

## License

HopperGroup is released under the [MIT License](LICENSE).
