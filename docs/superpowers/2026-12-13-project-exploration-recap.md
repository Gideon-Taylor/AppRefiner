# Branch recap: `project-exploration` (as of 2026-12-13)

This is a handoff for a new agent session that will refine this work from a **UX perspective**.
It lists what the branch adds (124 commits ahead of `origin/main`, pushed, head `7e3f457`), where
each feature lives, how the developer and the coding agent see it, and the rough edges already
known. Specs and plans for most of it are in `docs/superpowers/specs` and `docs/superpowers/plans`.

## 1. The big picture

AppRefiner can now run a **code assist session**:

1. It syncs the App Designer project that's open into a folder.
2. A coding agent (Claude Code etc.) edits files in that folder, talking to AppRefiner through the
   MCP server (`AppRefiner.Mcp`).
3. The developer reviews the changes in AppRefiner's review window.
4. Apply writes them to the database through PeopleTools' own `%Metadata` API, run inside App
   Designer through the SQL proxy.

**AppRefiner never writes to the database directly.** It only runs SELECTs, and every change goes
through `%Metadata` (or the App Designer editor for open programs).

## 2. Developer-facing surfaces (the UX to refine)

### Command palette commands (new)

| Command | File |
|---|---|
| Code Assist: Start Session / Start Session (Full Sync) | `AppRefiner/Commands/BuiltIn/StartCodeAssistSessionCommand.cs` |
| Code Assist: Export Session to Zip / Import Changes from Zip... | `CodeAssistTransferCommands.cs` |
| Code Assist: Check All PeopleCode Files | `CheckCodeAssistFilesCommand.cs` |
| Project: Generate Delta Projects | `GenerateDeltaProjectsCommand.cs` (window: `Dialogs/DeltaProjectsWindow.cs`) |
| Project: Recover Unsaved Changes... | `RecoverProjectChangesCommand.cs` (`Dialogs/ProjectRecoveryDialog.cs`, `RecoverySnapshotPickerDialog.cs`, `LiveProject/Recovery`) |
| Debug-only probes (`DebugMetadata*`, `DebugSyncProject`, `DebugListProjectItems`, ...) | `Commands/BuiltIn/Debug*.cs` |

Debug-only code was un-gated for release testing in `e36ce1b`. Check that before shipping.

### Windows

- **Session window** (`Dialogs/CodeAssistSessionWindow.cs`). A small draggable panel with the
  folder for the agent, a status line, **Review Changes...** and **End Session**. It shows a notice when
  `.apprefiner/tickets.json` or `session.json` couldn't be read (End Session / Start fresh are then refused).
- **Session lifecycle** (`CodeAssist/SessionLifecycle.cs`, `SessionLedger.cs` → `.apprefiner/session.json`).
  A session lasts until **End Session**: closing a window by X/Escape, or a crash, keeps it. Start Session
  (and zip import) on a session that was never ended asks once: **Continue this session / Start fresh /
  Cancel** (`Dialogs/SessionContinueDialog.cs`). End Session confirms when it would clear the Applied list.
  Export never starts a session.
- **Review window** (`Dialogs/CodeAssistReviewWindow.cs`; the main UX surface):
  - **Gating:** only files the agent submitted (`submit_changes` ticket hash matches the file) can be
    applied. Others show *Agent working…* (with the agent's `report_progress` note), *Sent back to the
    agent*, or *You're fixing this* (developer hold). **Treat as Submitted** (right-click) is the
    developer's override; zip-imported files arrive submitted.
  - **Apply is pinned to what was reviewed:** a file (or its view.sql / page labels) that changed since it
    was stamped, or whose re-built plan differs from the confirmed one, is refused "changed since you
    reviewed it". A resubmitted definition is re-planned before it can be confirmed.
  - **List:** grouped by type with readable names (`CodeAssist/ReviewNaming.cs`): Records, Fields, Pages,
    Components, Menus, Portal, **Permission Lists**, **Roles**, Integration Broker, SQL Objects,
    **App Engines** (programs, SQL steps and their PeopleCode), PeopleCode, other definitions, notes.
    **Show applied** keeps this session's applied changes (from the ledger history, with their diffs);
    **Copy list** copies names by type.
  - **Details pane** (`CodeAssist/ReviewHeadline.cs`, `Dialogs/ReviewDetailsPanel.cs`): one headline per
    state, a short explanation, links (Fix It Myself, Treat as Submitted, Open in App Designer, select the
    item it waits on) and **Full plan** for the old full text.
  - **Failures** (`CodeAssist/FailureRouting.cs`): a content failure goes back to the agent once
    (`returnedFiles`), a second failure (or `developerFix`) hands it to the developer; environment
    failures stay with the developer. **Fix It Myself** takes it over; the developer's saved fix goes back
    to the agent as a diff.
  - **Apply All Ready** applies submitted, ready items in dependency rounds (held items only by an
    explicit Apply); confirmations list at most 12 items. Nothing opens in App Designer by itself:
    right-click / double-click **Open in App Designer**, and **Open Containing Folder** (Explorer, inside
    the session folder).
  - Diff pane with **Full file**, **Context lines:**, **Previous** / **Next**; **New tables in:** dropdown.

  Logic: `CodeAssist/SubmissionGate.cs`, `Tickets.cs`, `SessionLedger.cs`, `SessionHistory.cs`,
  `ReviewItems.cs`, `ReviewState.cs`, `ReviewResolver.cs`, `ApplyOrder.cs`. Design:
  `docs/superpowers/specs/2026-12-13-review-submit-gating-design.md`.
- **Definition requests window** (`Dialogs/DefinitionRequestsWindow.cs`). This is App Designer
  work the agent asked for (`request_definition_work`) as steps; the developer does it and clicks
  Done, then AppRefiner re-checks and re-syncs.
- **Project Tools tab** on MainForm, added in `49cde47`. It holds the project sync settings, the
  code assist reference, and on/off toggles for the agent's tools.

### Feedback conventions

- Never use `MessageBox.Show`. Use `Debug.Log`, or the dialogs in `Dialogs/`.
- A **Problem** blocks Apply or submit; a **Warning** doesn't. Compile checks set the severity per
  diagnostic code.

## 3. Agent-facing surfaces (MCP tools)

The MCP server is `AppRefiner.Mcp/ConnectorTools.cs`. The app side is
`AppRefiner/CodeAssist/Connector/*`, and the tool names are in `ConnectorProtocol.cs`.

| Tool | What it does |
|---|---|
| `status` | The session, project and database, and whether App Designer is up. |
| `sync_project` | Re-syncs the project's definitions into the session folder. |
| `get_definition` | Reads definitions outside the project into `.refs/`. |
| `find_definitions` | Searches by name or description. It has `portal_folder` and `tablespace` kinds. |
| `get_signature` | PeopleCode signatures for builtins, builtin types, app classes and record functions, used instead of an LSP. |
| `layout_page` / `preview_page` | Lays out a classic page file; returns a 1:1 PNG of it. |
| `check_files` | Parses and compile-checks `.pcode` files as App Designer would. |
| `submit_changes` | Submits files for review, with a summary; only submitted files can be applied. Refuses files with compile errors, files being written and files the developer has taken over. `developerFix` hands failing files to the developer instead. `list_tickets` shows the submits and their outcomes. |
| `report_progress` | A short note for the files the agent is starting on; shown in review as *Agent working: note* until they're submitted. |
| `format_sql` | Formats SQL the way the project's SQL is synced. |
| `request_definition_work` | Asks the developer for App Designer steps. |

Every tool result can carry session news: `returnedFiles` (a failed apply sent back once, with the
error; or the developer's fix as a diff) and, from `status` / `check_files` / `submit_changes`,
`progressReminder` (changed files with no progress note, each named once). `format_sql` and
`layout_page` say when they rewrote a submitted file (it must be submitted again).

Concurrent tool calls queue one at a time for up to 60 seconds, then return "busy". A caller that
disconnects is never run.

The agent's own guide is generated by `AppRefiner/ProjectSync/SyncGuide.cs` (it includes
"Building a classic component"). The YAML JSON schemas are in `AppRefiner/ProjectSync/Schemas/`.
**Wording the agent sees lives in SyncGuide, the schema descriptions and the tool descriptions.
Keep all three in step.**

## 4. Feature list, in the order built

### Project sync (folder for agents) — `AppRefiner/ProjectSync/*`, `Handlers/*`

- It syncs these definitions, with JSON schemas for the YAML:
  - records, fields, PeopleCode, app classes, SQL and HTML;
  - components, menus, pages (with `at`/`size`), PS queries and query trees;
  - App Engine, job definitions, IB queues and messages, BI Publisher, style sheets;
  - content references and portal folders, permission lists.
- Live project items come through the hook (`998ee1c`), and project items are inserted by explicit
  object type.

### Project tools

- Recovery of unsaved App Designer project changes.
- Delta projects.
- The 1.4.0 highlight reel demo script.

### Code assist core — `AppRefiner/CodeAssist/*`

- The session, the agent round trip, tickets, and review as the agent works.
- Export and import zip.
- Open-editor apply for PeopleCode that's open in App Designer (`EditorApplier`, `OpenEditors`).
- Agent temp files aren't treated as changes. A file still being written reads as busy, not as a
  crash.

### Applying changes (`%Metadata`) — `AppRefiner/CodeAssist/Managed/*`, `ManagedApplier.cs`

Most of these work by create, update and delete from the synced file shapes:

- **PeopleCode** programs, saved through `%Metadata` with compile errors reported. Applies run in
  dependency rounds. Classes that import each other go in with a stub (`CycleApplier`,
  `ClassStub`, `StubJournal`). A deleted record, page or component program file deletes that one
  program (`ProgramDeletion`); page and component single-program deletes still need their live check
  (`LivePcDelGen`, `PD_LIVE_DIR`).
- **Declare Function** ordering: a program waits on a pending program that defines the function
  (`DeclaredFunctions.cs`).
- **Fields**, including translate values, format and owner id. **Records**, including tablespace;
  a record delete removes its PeopleCode first.
- **IB** documents, messages, services and operations; app classes; permission lists; roles.
- **Pages**: create, edit and delete, and label geometry. **Components**: toolbar, pagebar,
  folder tabs and multi-page navigation from `component.yaml`. **Menus.**
- **Content references**: create, update, move and delete; iScript targets. **Portal folders**.
- **Permission lists**: page access (Ait rows) and `web_libraries`.
- **SQL objects** through `SqlRepositoryDefn`. **HTML** through `ContentDefn`, CONTTYPE 4.
- **Read-back after Apply**:
  - a YAML read-back that only adds defaults still counts as the agent's version;
  - definitions whose derived keys the Apply changed are re-read;
  - a definition that self-committed before an Apply failed is re-baselined.

### Compile checks — `PeopleCodeParser.SelfHosted/Compilation/*`

All three are **errors** by the developer's decision, and `submit_changes` refuses them:

| Code | Name | What it catches |
|---|---|---|
| 30 | `NameArgumentRequired` | `All`/`None`/`AllOrNone`/`OnlyOne`/`OnlyOneOrNone` given a value rather than a field name. |
| 31 | `InvalidOutputArgument` | `SQLExec`/`Fetch` output into an instance variable, property or constant. It compiles but always fails at run time. |
| 32 | `UnparenthesizedBooleanValue` | A comparison used as a value without brackets, e.g. `&b = Not (...)` needs `(Not ...)`. |

## 5. Known rough edges (parked, UX-relevant first)

The full list is in the ledger: `.superpowers/sdd/2026-12-11-classic-ui-managed/progress.md`. It
is git-ignored and lives in the developer's working tree only.

**Review window**

- The tablespace dropdown shows the saved value during an Apply while a choice is pending
  (`CodeAssistReviewWindow.cs` ~460).
- `ChoosePendingTablespace` clears the pending value before a load that may be blocked, so the
  re-plan waits for the next refresh.

**Agent experience**

- Deleting a weblib is warned about noisily, even when the agent's own pending change removes the
  grant.
- A submit whose caller disconnected leaves its ticket open.
- When an App Designer save on a new definition is read back, AppRefiner can't tell a value the
  developer set from a default.

**Pages**

- A page with a hyperlink and a pre-`style:` baseline is refused as stale once.

**Applying**

- An HTML `UpdateDefn` that throws mid-commit isn't marked as saved.
- `ISPUBLIC=2` isn't covered by the folder security chain check.
- CONTTYPE for HTML names that also have an image hasn't been probed live.
- Huge record PeopleCode can hit the 500-row `RecordProgramKeys` cap and get a misleading refusal.
- The `portal_folder` search has a 50,000 cap with no truncation signal.

**Review gating (branch `review-submit-gating`)** — full list in that plan's ledger
(`.superpowers/sdd/2026-12-13-review-submit-gating/progress.md`, git-ignored)

- After a crash, continuing via "review the leftovers" (Project Recovery restored the project) applied
  creates weren't added to the project. Cause not found yet (the project was open).
- A lookup in flight when an Apply commits can re-cache a stale class answer (generation counter needed in
  `AppClassCatalogCache` / `TypeCache`); the data managers' record field cache is a plain `Dictionary`.
- Copy List with **Show applied** ticked copies applied items only (per spec; reads backwards).
- Subpackage project Qualify Path at depth ≥ 2 is inferred from PSPACKAGEDEFN, not verified.
- Harness `Program.cs` record tests need LF line endings in the working copy.

**Hook**

- PCMPROG leaks in `AppRefinerHook/PeopleCodeRunner.cpp`.

**Code 31 trade-off**

- A delivered program that already has such a call can't be submitted after an unrelated edit
  until the call is fixed. This is accepted.

## 6. Still to verify live (developer side)

- Rebuild and deploy the hook, rebuild AppRefiner, and restart App Designer.
- Re-apply the ZZ_CF_SETUP and ZZ_CF_ITEM_MAINT test components. Check the toolbar, the folder
  tabs and the stock-message cycle.
- Payment-method translate values; format 6 on free-text fields; the PIA drop-down.
- `get_signature` against the database.
- Folder visibility for a non-admin user.
- Review gating: a long agent run showing *Agent working…* until submitted; a compile failure that goes
  back once and then to the developer; zip import applies; Treat as Submitted on leftovers; Show applied
  and Copy list; restart mid-session and Continue; End Session vs X; an Update of a menu/component settles
  right after Apply (read-back cache fix); a class created by an Apply is found by later checks; a
  subpackage added to the project with Qualify Path `:`; Open in App Designer / Open Containing Folder;
  a long Apply confirmation on a 125%+ display.
- The HTML checklist: `.superpowers/sdd/2026-12-11-classic-ui-managed/html-report.md`.

## 7. Working rules for this repo

- **No direct SQL writes to the database.** SELECT only. Changes go through `%Metadata`.
- Never read or print decrypted password fields, and never store the sign-on password anywhere.
- Never commit `agent-assist-handoff.md`.
- Don't touch the developer's `ZZ_CF_*`, `ZZ_E2E_*` or `ZZ_D2_*` objects in the database.
- Tests:
  - `dotnet test PeopleCodeParser.SelfHosted.Tests` (959 pass);
  - `dotnet test PeopleCodeTypeInfo.Tests` (232 pass);
  - build `AppRefiner` and `AppRefiner.Mcp` (0 errors).
- **Managed-apply tests:** the scratch harness (pages, components, iScripts, folders,
  compile-argument cases, ...) is now in `AppRefiner.ApplyHarness/`. It's a console app with PASS/FAIL
  lines; see its README. It isn't xUnit and isn't in the solution yet. Moving the important checks
  into a real test project is still worth doing before large UX refactors of the apply or review code.
