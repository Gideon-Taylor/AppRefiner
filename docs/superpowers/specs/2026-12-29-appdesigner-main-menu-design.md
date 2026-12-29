# AppRefiner menu on App Designer's menu bar

Status: approved 2026-12-29. Lines marked *(call)* were the author's proposals, approved with the rest.

## Why

AppRefiner's only visible entry point is an icon inside PeopleCode editors, so you have to open
one to reach it. AppRefiner now does more than edit code. It should have a menu on the main
window, with its commands grouped into submenus.

## Goals

- An **AppRefiner** menu, left of Help, whichever document (or none) is open.
- Commands grouped by category; clicking one runs it.
- New commands, including plugin commands, appear without touching C++.
- Items that cannot run right now are grey.

## Non-goals

- Replacing the Command Palette or changing shortcuts.
- Removing the editor icon. It also holds the per-editor minimap and parameter name toggles.
- User-customizable menu layout.

## Must not happen

- App Designer hanging, crashing or losing its own menu items because of ours.
- A command acting on a PeopleCode window that is not the one in front.
- A dead menu left behind after AppRefiner exits.

## Approaches

1. **Native menu owned by the hook DLL (chosen).** Normal menu behaviour; most C++.
2. Native top-level item that opens a WinForms menu. Less C++, but arrowing between menus and
   focus would feel wrong.
3. Editing the menu from AppRefiner's process. Menus belong to the process that creates them, and
   MFC would still grey the items out.

## What the spike showed (PeopleTools 8.63)

- App Designer swaps menu bars per document type. Moving one popup to the live bar after
  `WM_MDISETMENU` / `WM_MDIACTIVATE` on the MDI client caught every swap tried (four bars); the
  `WM_INITMENU` fallback never fired.
- Handling `WM_INITMENUPOPUP`, `WM_MENUSELECT` and `WM_COMMAND` before MFC keeps items enabled and
  delivers clicks.
- SQL proxy queries complete in 1-2 ms while a menu is held open.
- The menu stays single and in place with maximized documents and with none open; Alt+A works and
  the palette takes keyboard focus.
- The menu goes away when AppRefiner closes, including via Task Manager's End Task.
- After a forced kill the menu stays with every item grey, and goes once a menu closes. It comes
  back when AppRefiner restarts against the same App Designer.

## Menu

```
AppRefiner
  Command Palette...        Ctrl+Shift+P
  Smart Open                Ctrl+O
  Stack Trace Navigator
  ---------
  Editor     >
  Navigate   >
  Refactor   >
  Project    >
  Database   >
  Plugins    >
  ---------
  Debug      >
  Show AppRefiner Window
```

*(call)* throughout this section:

- `BaseCommand` gains `virtual string? MenuCategory`. By default it is the command name's `X: `
  prefix, and that prefix is dropped from the item text. `Navigation` and `Navigate` are one
  submenu.
- Unprefixed built-ins get an explicit category: Go To Definition and Navigate Backward/Forward in
  Navigate; Declare Function in Refactor; Browse Message Catalog and Refresh Component Interface
  Cache in Database; Generate Type Error Report in Debug.
- One-item prefixes fold in: Template, SQL and Snapshot go to Editor.
- Plugin commands go under Plugins, in one submenu per plugin, named by its assembly title. (Changed
  after testing: commands of different plugins were mixed together.)
- Refactors not marked hidden go under Refactor. Per-rule lint entries stay in the palette only.
- Empty submenus are left out. Items are alphabetical within a submenu.
- Shortcuts appear in the right-hand column, using the shortcut actually registered.

## How it works

**Contents.** AppRefiner builds the menu as a flat list (depth, command ID, text, shortcut) and
sends it to App Designer's main window with `WM_COPYDATA`, tagged so the hook recognizes it. Windows
copies the data, so no remote buffer is needed. The hook checks the size and ID range, then rebuilds
its popup. If our menu is open at that moment, the rebuild waits until it closes. The list is sent
when the hook reports that an App Designer is ready and again after plugins reload. It must be built after command
shortcuts are registered.

**IDs.** `0x7000`-`0x7FFF`, unused by the menus and accelerators in the loaded 8.63 modules.
AppRefiner assigns them and keeps the ID-to-command map. IDs keep counting up between rebuilds, so a
click on an outdated menu matches nothing and is ignored.

**Enabled state.** When the menu opens, the hook asks AppRefiner, passing the active MDI child, and
waits at most 250 ms. AppRefiner replies with the enabled IDs. If there is no reply in time, only
Command Palette and Show AppRefiner Window are enabled. The check must not query the database.

**Which editor.** `activeEditor` stays set after focus moves to a record or page. For the menu, an
editor counts only if it sits inside the active MDI child, both when greying and when the click
arrives.

**Clicks.** Posted, never sent, so a dialog cannot block App Designer. AppRefiner first makes the App
Designer that sent the click the active one, then runs the command through `CommandManager`.

**Cleanup.** Removed in `TearDownAndUnload`. If AppRefiner's window no longer exists, the menu is
removed at the next document switch or when a menu closes.

**Messages.** 2540-2549 are reserved for the menu; `project-exploration` already uses 2527-2528 and
`WM_USER+1015` to `+1022`. `WM_USER+1040` is internal to the hook.

## Command fixes that come with it

The menu is less useful if most of it is grey outside an editor, and several commands report
themselves enabled, then do nothing. *(call)*

- Browse Message Catalog, Lint Project and Database: Disconnect use the App Designer's own database
  connection where they can, instead of requiring an editor.
- Declare Function inserts into the editor, so it now requires one.
- Connect is grey while connected. Lint Project and Disconnect are grey without a connection; Format SQL is grey outside SQL editors.

## Testing

- Unit-testable: category rules, list building, ID assignment. The main app has no test project
  today, so this is manual unless one is added.
- Manual: the spike's checks, plus a forced kill, a restart, a plugin reload, two App Designers
  open at once, and AppRefiner busy while the menu opens.

## Left to the builder

Wire format details, class layout, and mnemonic choices.
