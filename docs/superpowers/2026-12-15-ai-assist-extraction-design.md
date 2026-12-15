# AI Assist extraction — design

Date: 2026-12-15. Branch: project-exploration.

## Goal

Ship AppRefiner open source with Project Sync, Project Recovery and (later) source control, but keep AI
Code Assist in a private codebase — without a long-lived fork. The private code builds against a pinned
copy of the public code and never patches it; every seam lives on the public side.

A second consumer drives the same design: a **headless** MCP server that signs on to SAM itself (PcRun
logic), works on a project without App Designer, and applies submitted changes automatically. Inside
AppRefiner, assist keeps the review window and never auto-applies.

Decisions taken:
- The AI code already published on the (now deleted) remote `project-exploration` branch is accepted as is;
  no history rewrite.
- PcRun (owned by Tim) may be integrated into the private pieces.
- LibGit2Sharp stays public (future source-control work).

## Public / private split

**Public**
- AppRefiner (WinForms app) and AppRefinerHook.
- SQL over SAM: `SqlProxyIpc`, `SqlProxySam`, `SqlProxySqlPolicy` (native); `SqlProxy`, `SqlProxyDataManager`,
  protocol (C#).
- ProjectSync, including `PageLayoutSketch` (layout.txt) and `PageControlDefaults`, which moves out of
  `CodeAssist/Managed` because the sketch needs `LabelSideOf`.
- LiveProject, Recovery, `ProjectState`/`PsProjectState`, OPRID.
- `DefinitionCaches.Evict` (+ `ChangedDefinition`/`ChangedKind`) — general type-cache eviction.
- Editor change baselines (`CodeAssistBaselines` → `ExternalChangeBaselines`) and the applied-change styler,
  generalised to "text changed outside the editor".
- `SavedDefinition.SplitSqlCaption`, `SyncTarget` (out of `DebugSyncProjectCommand`).
- LibGit2Sharp.
- The plugin contract (below).

**Private**
- `AppRefiner/CodeAssist/**` (engine, Connector, Managed appliers), the assist dialogs
  (`CodeAssistReviewWindow`, `CodeAssistSessionWindow`, `DefinitionRequestsWindow`, `ReviewDetailsPanel`,
  `SessionContinueDialog`), the assist commands, the `CodeAssist*` settings.
- PeopleCode execution: native `PeopleCodeRunner`, the C# `SqlProxy.ExecPeopleCode` path,
  `MetadataRunner`/`MetadataTemplates`, and the debug commands built on them
  (`DebugMetadataFieldCommands`, `DebugMetadataPeopleCodeCommand`).
- `AppRefiner.Mcp`, `AppRefiner.ApplyHarness`.
- Headless host: `ArPcHost.exe` (PcRun-style init + sign-on) and the %Metadata project source.

## C# structure

Public:
- **AppRefiner.Core** (new class library, no WinForms): ProjectSync, LiveProject models, Recovery non-UI,
  Database (`IDataManager`, SQL proxy client), `Debug`, cache eviction, `IProjectSource`, plugin contracts.
- **AppRefiner**: references Core; hosts plugins; implements the services below over `AppDesignerProcess`.

Private:
- **CodeAssist.Engine**: sessions, tickets, review state, Managed appliers, Connector dispatcher/tools,
  PeopleCode templating. References Core only, plus:
  ```
  ICodeAssistHost
      IDataManager DataManager
      IPeopleCodeRunner PeopleCode       // ExecPeopleCode over the ARSQ pipe
      IProjectSource Project
      IOpenEditors? Editors              // null when headless
      ApplyPolicy Policy                 // Review (AppRefiner) | Auto (headless)
  ```
- **CodeAssist.AppRefiner**: the plugin DLL — windows, commands, settings panel, `ICodeAssistHost` over the
  AppRefiner plugin services.
- **AppRefiner.Mcp**: *attached* mode (current pipe client to AppRefiner) and *headless* mode (Engine
  in-process, `ApplyPolicy.Auto`, `ArPcHost` for SQL/PeopleCode, %Metadata project source).

## Plugin contract (public)

Generic, not assist-shaped. Discovered by the existing `PluginManager` alongside linters/stylers/commands.

```
interface IAppRefinerPlugin
    string Name
    void Initialize(IPluginServices services)
    Control? CreateSettingsPanel()          // plugin reads/persists its own settings
    // events
    void OnProcessAttached(IAppDesignerContext)
    void OnProcessExited(IAppDesignerContext)
    Task OnDefinitionSaved(IAppDesignerContext, SavedDefinitionInfo)
    void OnEditorOpened/OnEditorClosed(IEditorContext)

interface IPluginServices
    EvictCaches(IAppDesignerContext, ChangedDefinition)
    IProjectSource ProjectFor(IAppDesignerContext)   // snapshot, open defs, OPRID, insert/remove/restore, watch
    IDataManager? DataManagerFor(IAppDesignerContext)
    SqlProxy? SqlProxyFor(IAppDesignerContext)
    editor text / editor list / ExternalChangeBaselines
    dialog + owner-window helpers (MessageBoxDialog pattern)
```

AppRefiner adds each plugin's settings panel to its settings tab. After this, `MainForm` and
`ScintillaEditor` no longer name CodeAssist.

## Live project contract

```
interface IProjectSource
    ProjectIdentity Identity              // DB, OPRID, project name
    Task<IReadOnlyList<ProjectItem>> ListItems()
    Task AddItem(ProjectItemKey) / RemoveItem(ProjectItemKey) / RestoreItem(ProjectItemKey)
    IReadOnlyList<OpenDefinition>? OpenDefinitions   // null when headless
    event Changed
```

- Public implementation over the hook calls in `AppDesignerProcess`.
- Private headless implementation over %Metadata. Startup: sign on → choose project (prompt, or
  `.apprefiner/*` in the working folder) → serve.
- `ProjectSyncEngine` takes `IProjectSource` instead of `LiveProjectState`, so headless uses the public sync.

## Native structure

- **SqlProxyCore** (public static lib): `SqlProxyIpc` pipe + work queue + pump, `SqlProxySam`, `SqlPolicy`,
  protocol header. The pump trigger is injected (the hook posts `WM_AR_SQLPROXY_PUMP` to AD's UI thread; the
  helper posts to its own loop).
- **AppRefinerHook** (public): links SqlProxyCore; keeps ProjectState/PsProjectState/OPRID. On
  ExecPeopleCode (type 7) it loads `ArPcExec.dll` next to itself if present and forwards; otherwise replies
  Error "PeopleCode execution not available". Hello reports the capability.
- **ArPcExec.dll** (private): `PeopleCodeRunner`, one flat C export.
- **ArPcHost.exe** (private): ToolsLoader DLL setup, `GenLoadParms`/`PcmInit`, PeopleSoft sign-on dialog,
  message loop; links SqlProxyCore and loads ArPcExec. Takes pipe handles inherited at spawn (no
  DuplicateHandle/window-message attach).

## Repository mechanics

- Private repo includes the public repo as a pinned git submodule; never patches it.
- Public CI builds and runs with no private code present.
- Changes to Core / plugin contract public surface are versioned breaks.

## Phases

1. **Public seams in place** (this repo): move `DefinitionCaches.Evict`, `PageControlDefaults`,
   `SplitSqlCaption`, `SyncTarget`, baselines + styler to public homes; add `IAppRefinerPlugin` /
   `IPluginServices` / plugin settings panels; route MainForm/ScintillaEditor touch points through them.
2. **AppRefiner.Core**: extract ProjectSync, LiveProject, Database, Recovery non-UI; introduce
   `IProjectSource`; sync engine on it.
3. **CodeAssist as a plugin** (still in this repo): CodeAssist.Engine + CodeAssist.AppRefiner projects; move
   Metadata + ExecPeopleCode C# into them; AppRefiner works with and without the plugin DLL.
4. **Native split**: SqlProxyCore lib, ArPcExec.dll, hook loads it optionally.
5. **Cut the repos**: private repo with submodule; public repo without private projects.
6. **Headless**: ArPcHost, %Metadata project source, MCP headless mode, auto-apply.

Phases 1–3 are testable in the current repo before anything is split.
