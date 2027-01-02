# Menu / Dropdown Audit

Full audit of every menu, popup, dropdown and tray surface in the app, performed
after the Asset Store feature work. Date: 2027-01-02. Branch: `feature/asset-store`.

## How menus are wired in this codebase

- Godot 4.6 C# `MenuButton` has no item-click event; item clicks are wired via
  `GetPopup().IdPressed` (the signal carries the item's long id).
- `OptionButton` selection is wired via `ItemSelected` / `Selected`.
- `StatusIndicator` (Windows/macOS tray) only works while it lives inside the
  scene tree, and it resolves its `Menu` NodePath **relative to itself**.

## Surfaces audited

| Surface | Location | Status |
|---|---|---|
| New Project popup (6 items: New / New with Project Name / Existing Project Directory... / Clone an Existing Project / Project Manager Settings / About Godot) | `Library/UI/Sections/Projects.tscn` (`CreateProject`) | OK — all 6 items wired via `OnNewProjectMenuItem` (ids 0–5) |
| Engine install filter (Mono check + 6 radio types) | `Library/UI/Dialog/InstallGodotEditor.tscn` (`FilterButton`, code-built menu) | OK — `SetupFilterMenu` / `HandleFilterIdPressed` complete |
| Engine row options (Launch / Open Folder / Copy Location / Set as Default / Uninstall) | `Library/UI/EngineLineItem.cs` (code-built `PopupMenu`) | OK — all 5 ids handled |
| Asset Library sort menu (4 sort options) + Prev/Next Page | `Library/UI/Sections/AssetLib.cs` (`_optionsMenu`) | OK — ids PrevPage=4, NextPage=5 handled |
| Asset Library import menu (From Zip / From Folder) | `Library/UI/Sections/AssetLib.cs` (`_importMenu`) | OK — ids ImportZip=6, ImportFolder=7 handled |
| Asset detail release selector | `Library/UI/Sections/AssetLib.cs` (code-built `OptionButton`) | OK — `ItemSelected` + install reads `Selected` |
| Release row flavor selector (Standard / .NET or Mono / Both) | `Library/UI/ReleaseItem.tscn` (`FlavorButton`) | OK — `ItemSelected` maps to `EngineFlavor` |
| New Project engine version selector | `Library/UI/Dialog/NewProject.tscn` (`EngineVersion`) | OK — creation flow maps `Selected`/`GetItemId` back to model |
| Tray icon menu | `MainWindow.tscn` (`TrayIconMenu`) + `Library/UI/TrayIcon.cs` | **Was broken — fixed** (see below) |
| Project row options button | `Library/UI/ProjectLineItem.tscn` (`ProjectOptions`) | **Was dead — removed** (see below) |
| Right-click / context menus | — | None exist anywhere in the app (no right-button `GuiInput` handlers) |

Tab surfaces (not menus, but checked for completeness): Installs `TabBar`,
InstallGodotEditor `TabBar`, AssetLib `TabBar`, Settings `TabContainer` — all
switch correctly (TabContainer needs no wiring).

## Fixed in this audit (commit `c00cda8`)

1. **Tray icon never appeared on Windows.** `TrayIcon.cs` created a
   `StatusIndicator` but never added it to the scene tree, and assigned the
   `Menu` NodePath as-is (`"TrayIconMenu"`), which `StatusIndicator` resolves
   relative to *itself* — the menu node is a sibling, not a child. Fix:
   `AddChild(_statusIndicator)` and set `Menu` via
   `_statusIndicator.GetPathTo(trayMenu)`.
2. **Tray "Show Window" (id 200) did nothing.** Now calls `GrabFocus()` on the
   main window. (The app never minimizes/hides the window, so focus is the
   correct behavior; `MoveToForeground()` is obsolete in 4.6.)
3. **Tray "About" (id 201) did nothing.** Now opens
   `https://godotengine.org`, matching the New Project menu's About item.
4. **Dead `ProjectOptions` button removed** from `ProjectLineItem.tscn`. It was
   a flat button whose text was an invisible Nerd Font glyph, with no C#
   reference or handler anywhere — a leftover from the upstream project.
5. Removed the unused `_recentProjects` field in `MainWindow.cs` and the
   temporary `GM_PROBE_DIALOG` layout probes in `Projects.cs`.

## Known gaps (documented, not fixed)

1. **Tray "Recent Projects" (id 5)** is disabled with
   `//TODO: Implement Recent Projects Submenu` in `MainWindow.OnReady`. The
   submenu was never implemented upstream; left as-is.
2. **New Project dialog layout bug**: the form (name/location fields) can stay
   collapsed until the window is dragged/resized. A headless GDScript probe
   (`Test/test_dialog_layout.gd`, since deleted) proved the widget tree lays
   out correctly in isolation (scroll container fills, button row pinned to
   bottom), so the collapse is specific to the app runtime — likely related to
   Godot embedding child `Window`s (`gui_embed_subwindows` is not overridden
   in `project.godot`). Still open.
   **Diagnostic lead**: every dialog that calls `PopupCentered()` before
   showing (Settings dialog, AssetLib detail window) renders correctly, while
   the four code-built `Window`s in `Projects.cs` that skip it (New Project,
   Clone, Add from Repository, Add Plugin — all share the identical
   `new Window { Size, MinSize }` + `AddChild` pattern; New Project is the
   confirmed case, the other three are presumed affected) are the suspects.
   Adding a `PopupCentered(size)` call (or an explicit post-`AddChild` size /
   `ResetSize()`) to those four windows is the cheapest next experiment.
   Note: the previous headless `GM_PROBE_DIALOG` run produced no output
   because the exported exe is a GUI-subsystem process — `GD.Print` output is
   discarded on Windows; a file-based dump would be needed to re-probe.
3. **Pre-existing build warnings** (not introduced by this audit):
   - `NU1902`/`NU1903`: `SixLabors.ImageSharp` 3.1.11 has known
     moderate/high severity advisories — consider a package update.
   - `CS8632` nullable-annotation warnings across ~20 files.