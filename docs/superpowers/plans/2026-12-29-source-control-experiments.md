# Source Control Experiments Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Find out whether old definitions can be applied without a Code Assist session, and how long a full import through the SQL proxy takes, before the rest of source control is planned.

**Architecture:** Two debug commands. The first gives the existing headless applier a throwaway session folder: the database's current version is the baseline, and the old version is the submitted change. The second lists definitions by prefix through the SQL proxy, exports them with the existing sync handlers, and measures time and App Designer's responsiveness.

**Tech Stack:** C# / .NET 8, WinForms, LibGit2Sharp (through `SessionRepository`), the console harness `AppRefiner.ApplyHarness`.

**Spec:** `docs/superpowers/specs/2026-12-29-source-control-design.md` ("Order of work", step 1)

PUB = `C:\Users\tslat\repos\GitHub\AppRefiner`, PRIV = `C:\Users\tslat\repos\GitHub\AppRefinerCodeAssist`.

## Global Constraints

- SQL proxy only. Nothing may use or prefer a direct database connection.
- The database is changed only by %Metadata programs run by the existing applier. All other access is SELECT.
- Experiment 1 changes only definitions whose names start with `ZZ_SC_`. Never touch `ZZ_CF_*`, `ZZ_E2E_*` or `ZZ_D2_*`.
- Public code never references PRIV.
- `Debug.Log()`, never `Debug.WriteLine()`. Never `MessageBox.Show()`; use `DebugProjectUi`.
- `Debug: Source Control - Time an Import` must work in a signed Release build with no Code Assist plugin installed, because Tim runs it on an RDP server. No `#if DEBUG` around any of this code.
- Probe files go under `%LOCALAPPDATA%\AppRefiner\sc-probe`, not `%TEMP%`: an RDP server can clear the session's temp folder at sign-out.
- Mark both commands `// DEBUG-ONLY:` and add the public one to `docs/debug-only-code.md`.
- Commit on the current branch of each repository. Don't push. Never add `agent-assist-handoff.md`.
- The implementer builds only the harness. Tim builds AppRefiner and the plugin, and runs every live step.

## Review Focus

1. A definition was added to the project after the snapshot but isn't new in the database: it must never be deleted. Only `ZZ_SC_` files may change (Task 1).
2. Some changes apply and others fail: the report names each file with its outcome, never one overall "done" (Task 1).
3. A type has more than 10,000 rows (the hook's `kMaxRows`): it is reported as cut off, never as a complete count (Task 2).
4. `_` in a prefix is a LIKE wildcard: `IS_AW` must not pick up `ISXAW` (Task 2).
5. The user stops the import probe: results so far are still reported and marked as stopped (Task 2).

---

### Task 1: Apply without a session

**Files:**
- Create: `PRIV\AppRefiner.CodeAssist.Engine\Headless\DetachedApply.cs`
- Create: `PRIV\AppRefiner.CodeAssist\Commands\DebugDetachedApplyCommands.cs`
- Create: `PRIV\AppRefiner.ApplyHarness\DetachedApplyTests.cs`
- Modify: `PRIV\AppRefiner.ApplyHarness\Program.cs` (add the `sc-tests` argument next to `sg-tests`)

**Interfaces:**
- Consumes: `CodeAssistSession`, `SessionRepository.Ensure/CommitBaseline/Changes`, `SubmissionGate.TreatAsSubmitted`, `ReviewPlanner.Plan`, `HeadlessApply.RunAsync` and its `ApplyOverride`, `TicketStore.LatestFor`, `SyncManifest.Load`.
- Produces, in namespace `AppRefiner.CodeAssist.Headless`:

```csharp
public sealed record DetachedResult(string Path, bool Applied, string Detail);

public sealed class DetachedApply
{
    // root: a folder just synced from the database, with its manifest.
    // target: every definition file wanted, by relative path. A synced file missing from it is to be deleted.
    // Throws InvalidOperationException naming the first changed path that fails mayChange; nothing is written then.
    public static DetachedApply Prepare(string root, string name, ICodeAssistHost host,
        IReadOnlyDictionary<string, byte[]> target, Func<string, bool> mayChange);
    public IReadOnlyList<ReviewItem> Items { get; }      // the plan, to show before applying
    public Task<IReadOnlyList<DetachedResult>> ApplyAsync();
    // The definition files the manifest lists (not .refs, .docs or the metadata folder).
    public static IReadOnlyDictionary<string, byte[]> ReadDefinitions(string root);
}
```

- [ ] **Step 1: Write the failing tests** in `DetachedApplyTests.Run()`, using the `Check`, `WithRoot`, `FakeDb` and `DbHost` patterns of `HeadlessApplyTests.cs`. Use field files `fields/ZZ_SC_A.yaml`, `fields/ZZ_SC_B.yaml` and `fields/OTHER.yaml`, listed in the manifest. Fake the database run with `HeadlessApply.ApplyOverride`.

| Test | Setup | Assertions |
|---|---|---|
| `RestoresOldVersion` | A is length 10; target length 5 | `Items.Single().Path` is A; the result is `Applied`; the fake row's `LENGTH` is `"5"` |
| `UnchangedDoesNothing` | target equals the folder | `Items.Count == 0`; `ApplyAsync()` returns no results |
| `MissingFromTargetIsDelete` | B synced, not in target | `Items.Single().File.Change == FileChange.Deleted` |
| `RefusesOtherNames` | `OTHER` differs; `mayChange` accepts `ZZ_SC_` | throws, message contains `fields/OTHER.yaml`; every file in the folder is byte-identical to before |
| `ReportsEachOutcome` | the override applies A and returns `ManagedApplyResult(false, "no")` for B | two results; A `Applied`; B not `Applied` and `Detail` contains `no` |
| `ReadDefinitionsSkipsOtherFolders` | files also exist under `.refs/` and `.docs/` | keys are exactly the manifest's paths |

- [ ] **Step 2: Run them and see them fail**

Run in PRIV: `dotnet run --project AppRefiner.ApplyHarness -- sc-tests`
Expected: a build error, `DetachedApply` not found.

- [ ] **Step 3: Implement `DetachedApply`.** Order in `Prepare`: compare and check `mayChange`; create the session; `Ensure`; `CommitBaseline` with the synced files; write or delete the target files; `TreatAsSubmitted(..., TicketOrigin.Developer, name)`; `ReviewPlanner.Plan`. `ApplyAsync` awaits `HeadlessApply.RunAsync(session)`, then makes one result per planned item. An item is applied only when `Repository.Changes()` no longer lists its path; `Detail` comes from `Tickets.LatestFor(path)`. Don't change `ManagedApplier` or `HeadlessApply`: needing to is itself a finding, so stop and report it.

- [ ] **Step 4: Run the tests**

Run: `dotnet run --project AppRefiner.ApplyHarness -- sc-tests`, then again with no argument.
Expected: every line starts with `PASS`; exit code 0 both times.

- [ ] **Step 5: Add the two commands**, both working on the open project and following `DebugMetadataPeopleCodeCommand.cs`:
  - `Debug: Source Control - Snapshot Project` syncs the project and saves `ReadDefinitions` to `%LOCALAPPDATA%\AppRefiner\sc-probe\<DB>\<project>\snapshot`, replacing an earlier snapshot.
  - `Debug: Source Control - Restore Snapshot` syncs into a new sibling folder `restore-<yyyyMMdd-HHmmss>`, calls `Prepare`, shows each item's path and `Details()` in `DebugProjectUi.Confirm`, applies on approval, and shows one line per result with the total time. The folder is kept so a failure can be examined.

  Both sync with `new ProjectSyncEngine().Sync(target.State, target.DataManager, target.Context with { Filter = SyncFilter.None, RootDirectory = folder })`. `mayChange` is true when any `/`, `.` or `:` separated part of the path starts with `ZZ_SC_`. The host is `AppDesignerHost.For(appDesigner)`.

- [ ] **Step 6: Commit in PRIV**

```bash
git add AppRefiner.CodeAssist.Engine/Headless/DetachedApply.cs AppRefiner.CodeAssist/Commands/DebugDetachedApplyCommands.cs AppRefiner.ApplyHarness/DetachedApplyTests.cs AppRefiner.ApplyHarness/Program.cs
git commit -m "Debug: apply a project snapshot without a code assist session"
```

---

### Task 2: Time an import through the SQL proxy

**Files:**
- Create: `PUB\AppRefiner.Core\ProjectSync\Import\ImportProbe.cs`
- Create: `PUB\AppRefiner\Commands\BuiltIn\DebugImportProbeCommand.cs`
- Modify: `PUB\AppRefiner.Core\Database\SqlProxyDataManager.cs` (after `GetDefinitionUpdateChanges`)
- Modify: `PUB\docs\debug-only-code.md`
- Create: `PRIV\AppRefiner.ApplyHarness\ImportProbeTests.cs` (the public repository has no test project for `AppRefiner.Core`)
- Modify: `PRIV\AppRefiner.ApplyHarness\Program.cs` (`sc-tests` also runs these)

**Interfaces:**
- Produces, on `SqlProxyDataManager` only, not `IDataManager`:

```csharp
// SELECT DISTINCT <keys> FROM %Table(<table>) WHERE <keys[0]> LIKE :1 ORDER BY <keys>, at most 10000 rows
public DataTable ListDefinitionKeys(string table, IReadOnlyList<string> keyColumns, string prefix);
```

- Produces, in namespace `AppRefiner.ProjectSync.Import`:

```csharp
public sealed record ProbeType(string Name, string Table, IReadOnlyList<string> KeyColumns,
    Func<string[], bool> Include, Func<string[], IDataManager, IReadOnlyList<SyncFile>> Export);

public sealed record ProbeResult(string Type, int Found, bool CutOff, int Exported, int Empty,
    IReadOnlyList<string> Failures, long Bytes, TimeSpan ListTime, TimeSpan ExportTime, TimeSpan Slowest, string SlowestName);

public static class ImportProbe
{
    public const int RowCap = 10000;
    public static IReadOnlyList<ProbeType> Types { get; }
    // sample: the most definitions to export of each type; 0 = all
    public static (IReadOnlyList<ProbeResult> Results, bool Stopped) Run(IDataManager dataManager,
        Func<ProbeType, string, DataTable> list, IReadOnlyList<ProbeType> types, IReadOnlyList<string> prefixes,
        int sample, IProgress<SyncProgress>? progress, CancellationToken token);
    // One line per type, then the estimated full time: sum of ListTime + ExportTime / attempted * Found
    public static string Report(IReadOnlyList<ProbeResult> results, bool stopped);
}
```

`Types`:

| Name | Table | Keys | Export |
|---|---|---|---|
| Record | PSRECDEFN | RECNAME | `RecordSyncHandler.ExportRecord` |
| Field | PSDBFIELD | FIELDNAME | `FieldSyncHandler.ExportField` |
| Page | PSPNLDEFN | PNLNAME | `new PageSyncHandler().Export(name, dm)` |
| SQL | PSSQLDEFN | SQLID, SQLTYPE; include only SQLTYPE 0, since view SQL is in the record's files | `SqlSyncHandler.ExportSql` |
| App Engine | PSAEAPPLDEFN | AE_APPLID | `AppEngineLayout.ExportAll` |
| PeopleCode | PSPCMPROG | OBJECTVALUE1, OBJECTID1, then OBJECTID2, OBJECTVALUE2 through OBJECTID7, OBJECTVALUE7 | `PeopleCodeSyncHandler.ExportProgram`, leaving out pairs whose ID is 0 or blank |

These are the most numerous and the slowest types. The rest reuse the same handlers and can be estimated from them.

- [ ] **Step 1: Write the failing tests** in `ImportProbeTests.Run()`, with a stub `list` and stub `ProbeType`s:

| Test | Setup | Assertions |
|---|---|---|
| `UnderscoreIsNotAWildcard` | prefix `IS_AW`; list returns `IS_AW_A`, `ISXAW_B` | `Found == 1` |
| `OverlappingPrefixesCountOnce` | prefixes `IS_`, `IS_AW`; both return `IS_AW_A` | `Found == 1` |
| `CutOffAtTheCap` | list returns 10,000 rows | `CutOff`; `Report` contains `cut off at 10,000 rows` |
| `OneFailureDoesNotStop` | 3 definitions; the second throws `"bad"` | `Exported == 2`; `Failures.Single()` contains its name and `bad` |
| `SampleLimitsExportNotCount` | 20 found; `sample` 5 | `Found == 20`; `Exported == 5` |
| `EstimateScales` | list 1 s; 5 of 20 exported in 10 s (build the `ProbeResult` directly) | `Report` contains `Estimated full import: 41 s` |
| `StopKeepsResults` | the token is cancelled during the second export | `Stopped`; `Exported == 2`; `Report` contains `Stopped early` |
| `PeopleCodeDropsBlankPairs` | row with IDs 1, 2, 12 and the rest 0 or blank | the fields passed on number 3, in ID order as stored |

For the last test, expose `internal static List<Tuple<int, string>> ProgramFields(string[] row)` on `ImportProbe` and call it by reflection, as `ConnectorGateTests.cs` does.

- [ ] **Step 2: Run them and see them fail**

Run in PRIV: `dotnet run --project AppRefiner.ApplyHarness -- sc-tests`
Expected: a build error, `ImportProbe` not found.

- [ ] **Step 3: Implement `ListDefinitionKeys` and `ImportProbe`.** Guard names with `GenericDefinitionReader.RequireSafe`, as `QueryRecordRows` does, and bind `prefix + "%"`. `Run` filters again with `StartsWith(prefix, OrdinalIgnoreCase)`. Check the token between definitions, never during a query.

- [ ] **Step 4: Run the tests**

Run: `dotnet run --project AppRefiner.ApplyHarness -- sc-tests`, then again with no argument.
Expected: every line starts with `PASS`; exit code 0 both times.

- [ ] **Step 5: Add `Debug: Source Control - Time an Import`.** It prompts for comma-separated prefixes, then for a sample size (default 50, 0 = all). If the data manager isn't a `SqlProxyDataManager` it says `Connect through the SQL proxy first.` and stops. It runs in an `OperationProgressDialog`, using its `Token` and `Progress`. Meanwhile a background loop sends `WM_NULL` to App Designer's main window every 250 ms with `SendMessageTimeout` (30 s limit) and times each reply. The report adds:
  - AppRefiner version, database name, total elapsed time
  - App Designer's longest unresponsive time, and the share of the run spent in replies over 1 s
  - App Designer's private memory before and after

  Save the report to `%LOCALAPPDATA%\AppRefiner\sc-probe\<DB>\import-<yyyyMMdd-HHmmss>.txt` as well as showing it.

- [ ] **Step 6: Commit in both repositories**

```bash
# PUB
git add AppRefiner.Core/ProjectSync/Import/ImportProbe.cs AppRefiner.Core/Database/SqlProxyDataManager.cs AppRefiner/Commands/BuiltIn/DebugImportProbeCommand.cs docs/debug-only-code.md
git commit -m "Debug: time a full import through the SQL proxy"
# PRIV
git add AppRefiner.ApplyHarness/ImportProbeTests.cs AppRefiner.ApplyHarness/Program.cs
git commit -m "Harness: import probe tests"
```

---

### Changes made after the review (2026-12-29)

- Restore deletes only definitions that are in the database now and weren't when the snapshot was taken. Snapshot records which existed. Both commands now need the SQL proxy.
- Snapshot refuses when a project item can't be read or isn't in the database.
- `HeadlessApply` gained an `OnResult` callback so the report can show the applier's notes. `ManagedApplier` is unchanged.
- A result says so when it was applied but the database differs from the snapshot.
- The import probe gives up after 20 failed reads in a row, saves its report every 15 seconds, and leaves failed reads out of the estimate.

### Task 3: Run both live and record the answers

**Files:**
- Create: `PUB\docs\superpowers\notes\2026-12-29-source-control-experiments.md`
- Modify: `PUB\docs\superpowers\specs\2026-12-29-source-control-design.md`

- [ ] **Step 1 (Tim): Build** AppRefiner and the Code Assist plugin locally, for steps 2 and 3. Start App Designer with no Code Assist session open.

- [ ] **Step 2 (Tim): Make the test project** `ZZ_SC_TEST` with a field, a record using it (with FieldChange PeopleCode), a SQL definition, a page showing the record, and an application package `ZZ_SC_PKG` with two classes, one using the other. Save it and run **Snapshot Project**.

- [ ] **Step 3 (Tim): Restore, five times.** Before each, make the change, save, and close the editors unless told otherwise. Afterwards run **Restore Snapshot** a second time: it must find nothing to do (except the refused class in #5).

| # | Change | Expected |
|---|---|---|
| 1 | Edit the PeopleCode, the SQL and both classes | All go back |
| 2 | Change the field's length, add a field to the record, move a control on the page | All go back; the report mentions any table that needs altering |
| 3 | Add a new class and a new SQL definition | Both are deleted |
| 4 | Delete the SQL definition | It is created again and is in the project |
| 5 | Edit a class and leave its editor open | Refused, saying it's open; the others still apply |

- [ ] **Step 4 (Tim): Time the import on the RDP server.** Make a signed Release build of AppRefiner (the plugin isn't needed), copy it over and connect through the SQL proxy. Run **Time an Import** on ISDEV1 with the real product prefixes: sample 50 first, then 0 if the estimate is under an hour. Use **Stop** once during the sample run.

- [ ] **Step 5 (Tim): Two databases, also on the RDP server.** With App Designers open on ISDEV1 and the released-code database, run the sample on each. Each report must name its own database.

- [ ] **Step 6: Record the results** in the notes file: each restore's outcome and time, both import reports, and anything unexpected.

- [ ] **Step 7: Update the spec** using these rules:

| Result | What the spec says next |
|---|---|
| Restores 1 to 5 behave as expected | `IDefinitionApplier` wraps `DetachedApply`; no change to the applier |
| Some types fail | Those types use "load into the editor or by hand"; list them |
| The applier itself had to change | Going back with Code Assist gets its own plan |
| Full import takes 30 minutes or less and App Designer survives | Import one definition at a time, as probed |
| Longer than 30 minutes | Add batched reads for the slowest types before building the wizard |
| Any type is cut off at 10,000 | The catalog reads that type in key ranges |
| App Designer crashes, or its memory keeps growing | The import runs in restartable portions; settle their size before the wizard |

- [ ] **Step 8: Commit in PUB**

```bash
git add docs/superpowers/notes/2026-12-29-source-control-experiments.md docs/superpowers/specs/2026-12-29-source-control-design.md
git commit -m "Source control: experiment results"
```
