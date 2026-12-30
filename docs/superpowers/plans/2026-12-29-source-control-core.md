# Source Control Core Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** List every definition in a database, map every sync file back to exactly one definition, answer "who uses this" from the database, and then take content that belongs to other definitions out of the sync files.

**Architecture:** Everything new lives in `AppRefiner.Core/ProjectSync` and has no UI. The catalog lists, the existing handlers export, and one two-way mapping joins files to definitions. Code Assist exposes the lookups as agent tools before the content they replace is removed.

**Tech Stack:** C# / .NET 8, the hook's SQL proxy, YamlDotNet, the console test harness `AppRefiner.ApplyHarness`.

**Spec:** `docs/superpowers/specs/2026-12-29-source-control-design.md` ("Listing a whole database", "Generated content leaves the sync files", "Files and project items", "Testing"; step 2 of "Order of work").

**Repositories:** PUB = `C:\Users\tslat\repos\GitHub\AppRefiner` (branch `project-exploration`). PRIV = `C:\Users\tslat\repos\GitHub\AppRefinerCodeAssist` (branch `main`). Both are moved forward to the worktrees' reviewed commits. Tests for both live in PRIV's harness, so most tasks commit to both.

## Global Constraints

- "A file holds only what its own definition stores." Read-only values that are stored, such as `owner_id` and undecoded codes, stay.
- Listing queries are written for `SqlProxyDataManager` only: static SQL, no direct-connection version, no new `IDataManager` member for listing. Table and column names are fixed literals; values are bound.
- One query returns at most 10,000 rows (`ImportProbe.RowCap`). A list is never silently cut short.
- One failed definition is reported and doesn't stop the rest.
- No reference from PUB, in code, comments or docs, to Code Assist types.
- No change to the generated database programs or to how `ManagedApplier` writes. Nothing here writes to a database.
- Never `MessageBox.Show()`. `Debug.Log()`, never `Debug.WriteLine()`.
- **Work only in the two worktrees** named in the dispatch (siblings called `AppRefiner` and `AppRefinerCodeAssist`), on branch `source-control-core`. AppRefiner is running from the main checkouts, and building the harness there would copy the plugin into it. Never build or edit in `C:\Users\tslat\repos\GitHub\*`, and never stop a running program. Paths below that start with those folders mean the worktrees.
- The harness needs LF line endings in the source files; the worktrees are checked out that way. Keep them.
- Tests are harness checks (`Check(condition, "what")`), one static class per file with `Run()` returning its failure count, called from `Program.cs` and from the shortcut argument `core-tests` (Task 1 adds it; every task that creates a test file also edits `Program.cs`).
- Focused run, from PRIV: `dotnet run --project AppRefiner.ApplyHarness -- core-tests`. Full suite: the same without the argument; it must exit 0 with no `FAIL` line. Baseline: 6,973 PASS. Send long output to a file.
- Commit locally with a descriptive message in the style of `git log`; no co-author line; never push. Never commit `agent-assist-handoff.md`.

## Review Focus

1. **A session synced before this change, with pending agent edits.** Its baselines still have the removed keys, `layout.txt` and old file names. Nothing may be reported stale or as a conflict, refused or deleted because of that. (Tasks 1, 7, 8, 9, 10, 11)
2. **Names with characters a file can't have, a dot, or a Windows device name** (`AUX`, `CON`). Written, read back and applied under the real name. (Tasks 1, 2)
3. **More than 10,000 rows, or more than a page sharing one paging value, or a database that sorts differently from how it compares.** All rows are returned, or the list says it is incomplete. (Task 3)
4. **Deleting something that gained parts since the sync.** Still refused, although the file no longer lists the parts. (Task 7)
5. **A lookup on something that doesn't exist, isn't used, or fails to read.** Three different answers; "not used" is never a guess. (Tasks 5, 6)

---

### Task 1: File names that can be turned back into names

**Files:**
- Modify: PUB `AppRefiner.Core/ProjectSync/SyncPaths.cs`, `SyncSchemas.cs`, `AppRefiner/Commands/BuiltIn/DebugImportProbeCommand.cs`, and each path builder listed below
- Modify: PRIV, the places that read a name out of a path (`NameOf`, `Parse` in `AppRefiner.CodeAssist.Engine/CodeAssist/Managed/*Changes.cs`, and `AccessGroupChanges.cs:74`) and those that build one (step 4)
- Test: PRIV `AppRefiner.ApplyHarness/SyncPathTests.cs`

**Interfaces:**
- Produces: `static string SyncPaths.Segment(string value)` (now escapes), `static string SyncPaths.Joined(IEnumerable<string> parts, string extension)` (one finished file or folder name: each part escaped, `.` included, then joined with `.`), `static string SyncPaths.Unescape(string segment)` (either hex case), `static string SyncPaths.Path(params string[] finished)` (joins finished segments with `/`, escaping nothing), and `static string SyncPaths.FolderName(string value)` (today's `Segment`, unchanged: `_` for a character not allowed). `Relative` still escapes each of its values with `Segment`.

Rules, exactly:
- Trim first, as now. `Segment` writes these as `%XX`, the character's code in two upper-case hex digits: `%`, `/`, `\`, every `Path.GetInvalidFileNameChars()` character, and a trailing `.` or space. A blank value stays `_`; the value `_` becomes `%5F`. `.` and `..` become `%2E` and `.%2E`.
- A segment whose text before the first `.` is a Windows device name (`CON PRN AUX NUL COM1`-`COM9 LPT1`-`LPT9`, any case) has its first character escaped: `AUX` is `%41UX`.
- `Joined` is for values joined with `.` in one name. It applies the device-name and trailing-dot rules to the finished name. Its result goes in `Path`, never in `Relative`, which would turn `%` into `%25`.
- **Session folders don't move.** `ProjectRoot`, `DebugImportProbeCommand.cs:55`, and PRIV `DebugDetachedApplyCommands.cs:22` and `SessionTransfer.cs:95` use `FolderName`. They never need turning back: the manifest has the real names.
- Fixed extensions and names (`.yaml`, `record.yaml`) are not values and are never escaped. BI Publisher user file names keep their dots.
- Use `Joined` wherever a builder joins values with `.`: `PeopleCodeSyncHandler.PathFor`, `ComponentSyncHandler.PathFor`, `AppEngineLayout`, `SqlSyncHandler.VariantFileName`, `MessageSchemaSyncHandler.PathFor`, `TreeSyncHandler.PathFor`, `BipLayout.DataSourceDir`, and the document and related content paths in `GenericDefinitions`.

Three paths don't identify their definition today and change:
- Trees with a blank SETID and a set control value: `trees/_/<SETCNTRLVALUE>/<TREE>.<EFFDT>.yaml`. The other shapes stay.
- BI Publisher data sources: `bi_publisher/data_sources/<DS_TYPE>/<DS_ID>[.<OPRID>]/`.
- BI Publisher files outside a template: `bi_publisher/files/<FILEID>/<user file name>`.

BI Publisher attachment and user file names go through `Segment` (`BipSyncHandlers.cs` joins them raw today). `SyncSchemas.cs:55` must match the new data source path.

**Files under an old name, with pending edits.** The engine keeps an edited old file and writes the new path beside it. So where PRIV compares `SyncPaths.Segment(synced)` with the file's name (`AccessGroupChanges.cs:74`, `QueryChanges.cs:349,362`, `QueryAccessTreeChanges.cs:923`, `JobDefinitionChanges.cs:132`, `ProcessDefinitionChanges.cs:155,295`, `RecurrenceChanges.cs:105`), it also accepts `FolderName(synced)`: the edit still applies to its real definition.

- [ ] **Step 1: Write the failing tests** in `SyncPathTests.cs`:

```csharp
foreach (var (name, expected) in new[] { ("ZZ_REC", "ZZ_REC"), ("A:B", "A%3AB"), ("50%", "50%25"), ("A/B", "A%2FB"), ("AUX", "%41UX"),
             ("aux.x", "%61ux.x"), ("END.", "END%2E"), ("_", "%5F"), ("..", ".%2E"), ("AUXILIARY", "AUXILIARY") })
{
    Check(SyncPaths.Segment(name) == expected, $"{name} is written {expected}");
    Check(SyncPaths.Unescape(SyncPaths.Segment(name)) == name, $"{name} reads back");
}
Check(SyncPaths.Joined(new[] { "A.B", "GBL" }, ".sql") == "A%2EB.GBL.sql" && SyncPaths.Unescape("A%2eB") == "A.B", "a dot inside a part is escaped");
Check(SyncPaths.Joined(new[] { "AUX", "GBL" }, "") == "%41UX.GBL", "a device name is escaped in a joined name");
Check(SyncPaths.ProjectRoot("B", "D:1", "O", "A:B").EndsWith(System.IO.Path.Combine("D_1", "O", "A_B")), "session folders keep their names");
Check(SyncPaths.Segment("A:B") != SyncPaths.Segment("A_B"), "names that used to share a file don't");
```

Also: one path per builder above with a value containing `.` and `:`; the three changed paths; an access group and a query whose names contain `:` go through their Code Assist type's `Plan` as edits with no "Make them the same" problem, from the new file name and from the old one; a data source file still gets its schema.

- [ ] **Step 2: Run** `core-tests`. Expected: FAIL, the new methods don't exist.
- [ ] **Step 3: Implement** the rules, then change the path builders.
- [ ] **Step 4: Fix PRIV's readers and builders.** Readers: every place that takes a name from a path unescapes it, after splitting on `.` and `/` and before upper-casing (`ManagedSql.cs:143-153`). Search for `Split('/')`, `Split('.')`, `GetFileNameWithoutExtension`, `NameOf` and `Parse(`; include `ProgramPaths.cs:163-226` and `AppEngineFiles.cs:87-96`. Builders: every path put together without PUB's builder calls it instead. Search for the folder names as text (`"records/`, `"app_engines`...); include `SaveResync.cs:347-349`, `PeopleCodeChanges.cs:44,413`, `SignatureLookup.cs:992`, `AppEngineSectionChanges.cs:414,455-456`, `AppEngineSectionText.cs:67,299`, `AppEngineSqlChanges.cs:180`, `QueryAccessTreeChanges.cs:802`, `WebLibraries.cs:48`, `IbDocuments.cs:166`, `SqlObjectChanges.cs:78`. List each one changed or left in the report.
- [ ] **Step 5: Update** the paths in `SyncGuide.cs`, with one sentence on `%XX`.
- [ ] **Step 6: Run** `core-tests`, then the full suite. Expected: exit 0. An existing test that pinned `_` for a replaced character, or one of the three old paths, is updated and named in the report.
- [ ] **Step 7: Commit** in both repositories.

---

### Task 2: The two-way mapping between files and definitions

**Files:**
- Create: PUB `AppRefiner.Core/ProjectSync/DefinitionId.cs`, `AppRefiner.Core/ProjectSync/DefinitionFiles.cs`
- Test: PRIV `AppRefiner.ApplyHarness/DefinitionFilesTests.cs`

**Interfaces:**
- Consumes: Task 1's `SyncPaths`.
- Produces:

```csharp
/// ObjectType is a ProjectObjectType value. Keys are trimmed, in the order each type's project item has them.
public sealed record DefinitionId(int ObjectType, IReadOnlyList<string> Keys); // equality compares the keys' values

public static class DefinitionFiles
{
    public static DefinitionId? FromPath(string relativePath);          // null: not a definition's file
    public static DefinitionId? FromItem(LiveProjectItem item);         // null: type not synced
    public static LiveProjectItem? ToItem(DefinitionId id);             // an item the handlers export
    public static bool Owns(DefinitionId id, string relativePath);
    /// Paths that differ only by case, each group once.
    public static IReadOnlyList<IReadOnlyList<string>> CaseCollisions(IEnumerable<string> paths);
}
```

Decisions:
- **Every file has one owner.** Files a handler writes beside its main file belong to the same definition: `records/R/view*.sql` to the record; a section's `.sql` and `.xsl` to the section; a template's files to the template; `queries/Q.sql` to the query; both style sheet extensions to the style sheet.
- **Contained items map to their owner.** `FromItem` returns the owner for the items `ProjectSyncEngine.IncludedIn` covers: indexes, translate values, view and App Engine SQL, service operation parts, and document formats. A BI Publisher file item (type 87) keeps its own id when it is under `files/`. In a template its file belongs to the template; `FromItem` can't tell without the database, so it returns the file's id, and the doc comment says so.
- **An application package item** has no file and maps to null. So does a service operation routing (its key names only the routing). App Engine action SQL maps to its program: its key doesn't say which section variant it is in.
- **`DefinitionId` keys are never packed.** Project items hold at most four keys and pack several values into one: an App Engine section is section (8) + market (3) + DBTYPE (9) + effective date, component record field PeopleCode is field (18) + event (`ProjectItem.ToProgramFields`; `AppEngineSyncHandlers.cs:228-241`). The ids are: type 34 = program, section, market, DBTYPE; type 43 = those and the step; type 48 = component, market, record, field, event. `FromItem` unpacks and `ToItem` packs.
- **Effective dates** aren't in a path, so they aren't in the id. A section item without one exports the latest, and `ToItem` writes market `GBL` rather than blank, because blank means every market. App Engine PeopleCode can't be exported without its date, so for type 43 `ToItem` returns null and the catalog supplies the item (Task 3); the doc comment says so.
- **Portal entries** use only the portal, the kind and the entry's own name: the folders above it are where it is, not what it is.
- Case is kept as given. Matching is ordinal: application classes are case sensitive.
- `FromPath` accepts only paths a handler can write. `AGENTS.md`, `.apprefiner/`, `.docs/`, `.refs/` and unknown folders are null.

- [ ] **Step 1: Write the failing tests**, table driven, one row or more per handler in `ProjectSyncEngine.DefaultHandlers` with the item, its main path and any side files. Assert for each: `FromPath(path)` equals `FromItem(item)`; `ToItem(id)`, where it isn't null, is accepted by exactly one handler's `CanHandle` and gives the same id again; PRIV's `ManagedDefinitions.For(path)?.ItemFor(path)` and `ProgramPaths.Find`, where they answer, name the same definition; and a section item with market `GBL` exports exactly one variant. Then:

```csharp
Check(ProjectSyncEngine.DefaultHandlers.All(h => rows.Any(r => h.CanHandle(r.Item))), "every handler has a row");
Check(rows.SelectMany(r => r.Paths).Distinct().Count() == rows.Sum(r => r.Paths.Count), "no path is two definitions'");
Check(DefinitionFiles.CaseCollisions(new[] { "app_packages/P/Foo.pcode", "app_packages/P/foo.pcode", "sql/A.sql" }).Count == 1, "case-only collisions are found");
```

Include these pairs, which must map to different ids: a tree under a SETID and one under a set control value of the same text; `MAIN.section.yaml`, `MAIN.ORACLE.section.yaml` and `MAIN.USA.section.yaml`; SQL `A.B` generic and SQL `A` in market `B`; a content reference and a folder with one name; two data sources with one id and different types; component PeopleCode at component, record and field level.

- [ ] **Step 2: Run** `core-tests`. Expected: FAIL, types missing.
- [ ] **Step 3: Implement.** Keep one table of shapes; don't add parsing to each handler. Market and platform suffixes are told apart by platform name (`SqlSyncHandler.PlatformName`), the way `VariantFileName` writes them.
- [ ] **Step 4: Run** `core-tests`, then the full suite. Expected: exit 0.
- [ ] **Step 5: Commit** in both repositories.

---

### Task 3: The definition catalog

**Files:**
- Create: PUB `AppRefiner.Core/ProjectSync/Catalog/DefinitionCatalog.cs`, `AppRefiner.Core/ProjectSync/Catalog/CatalogKinds.cs`
- Modify: PUB `AppRefiner.Core/Database/SqlProxyDataManager.cs` (add `ListCatalogRange` and `CountCatalog` beside `ListDefinitionKeys`)
- Test: PRIV `AppRefiner.ApplyHarness/DefinitionCatalogTests.cs`

**Interfaces:**
- Consumes: `DefinitionId`, `DefinitionFiles.ToItem`.
- Produces:

```csharp
/// Record: the record name %Table takes (no PS_). KeyColumns: the table's full key, so rows are unique. PageColumn: the key column
/// ranges are on. OpridColumn null: the table doesn't store who saved it. ToEntry: null for a row that isn't a definition of its own.
public sealed record CatalogKind(string Name, int ObjectType, string Record, IReadOnlyList<string> KeyColumns, string PageColumn,
    bool NumericPage, IReadOnlyList<string> DateColumns, string? OpridColumn, string? Filter, Func<string[], CatalogEntry?> ToEntry);

public sealed record CatalogEntry(DefinitionId Id, LiveProjectItem Item, string? LastUpdOprid);

/// Nothing set: everything. Set tests are alternatives: an entry matching any one is listed.
public sealed record CatalogFilter(IReadOnlyList<string> Prefixes, IReadOnlyList<(int Set, int From, int To)> Messages, bool Customized);

public sealed record CatalogList(string Kind, IReadOnlyList<CatalogEntry> Entries, string? Incomplete); // why, or null

public sealed class DefinitionCatalog
{
    /// range: rows with from <= page column < to (to null: no upper end; fromExclusive: >), in page column order, at most ImportProbe.RowCap.
    public DefinitionCatalog(Func<CatalogKind, string?, bool, string?, DataTable> range, Func<CatalogKind, int> count);
    public static DefinitionCatalog For(SqlProxyDataManager dataManager);
    public static IReadOnlyList<CatalogKind> Kinds { get; }
    public CatalogList List(CatalogKind kind, CatalogFilter filter, IProgress<SyncProgress>? progress, CancellationToken token);
    public IEnumerable<CatalogList> ListAll(CatalogFilter filter, IProgress<SyncProgress>? progress, CancellationToken token); // an id once
}
```

Decisions:
- **Reading in ranges,** correct even when the database sorts differently from how it compares: read `[from, to)`, starting with no ends. Fewer than 10,000 rows: done. Otherwise take the last row's page value as a pivot, and read `[from, pivot)` and `[pivot, to)`. A range can't be split when every row has one page value, or when splitting returned nothing below the pivot and the same rows above it; then keep those rows, continue just above that value, and set `Incomplete` naming it. Never compare page values in C# to decide what comes next. Rows are de-duplicated on the full key.
- **SQL:** `SELECT <keys>[, <oprid>] FROM %Table(<record>) [WHERE ...] ORDER BY <page column>`. A date column is selected as `%DateOut(<col>) AS <col>`, as `SearchDefinitions` does. A blank text value is bound as one space, and a numeric page column with a number bind. Every name goes through `RequireSafe`.
- **Completeness:** after an unfiltered listing, compare the unique rows (before `ToEntry`) with `SELECT COUNT(*)` under the same fixed filter. On a difference count again, since someone may have saved meanwhile; if it still differs set `Incomplete` with both numbers. A count that fails is reported the same way, not thrown.
- **PeopleCode** is listed from `PSPCMPROG` with `PROGSEQ = 0`, paged on `OBJECTVALUE1`, using `ImportProbe.ProgramFields` for the keys. App Engine PeopleCode keeps only the latest effective date for each section, market, platform and step. **App Engine sections** come from `PSAESECTDEFN`: many rows, one entry per section, market and platform. **Portal entries** page on `PORTAL_OBJNAME`, not the portal. **Messages** page on `MESSAGE_SET_NBR`, a number: page it as one.
- **`CatalogEntry.Item` is built from the row,** dates included, not with `ToItem`.
- **BI Publisher files:** every `PSFILEDEFN` row is listed. The template's handler writes only its YAML; its files come from their own items, and `FromPath` maps those files to the template.
- **Style sheets** are in two tables, so they are two kinds (free form and standard) with one object type. If a name is in both, the second is dropped when listing everything (`ListAll` below).
- **Trees:** all of them. `DefinitionSearchSource`'s tree filter is only for query access trees; don't copy it.
- **Never listed:** private queries (`OPRID = ' '` only), application packages, indexes and translate values.
- **Filters are applied in C#** on listed rows, with each handler's `Subject(entry.Item)` and `SyncFilter.Matches`, so both agree. A subject with `PrefixRule.Any` never matches `Prefixes` (it would let in the whole message catalog); messages match `Messages` only. `Customized` means `LastUpdOprid` is stored and isn't `PPLTOOLS`; a kind without the column matches `Customized` for nothing, and the doc comment says so.
- A table missing on an older PeopleTools release gives an empty list with `Incomplete` set to the error. It doesn't stop other kinds.
- Take tables, keys and fixed predicates from `IDataManager.DefinitionSearchSource` and `GenericDefinitions.*.Spec` where they exist. `C:\Users\tslat\repos\GitHub\Pivet\Pivet\Data\Definitions\DefinitionKinds.cs` is a read-only reference for the rest.

- [ ] **Step 1: Write the failing tests** with a fake `range` and `count` over in-memory rows: 25,001 rows come back once each; the same with a fake that orders differently from how it compares, and with one that treats case as equal; 10,000 rows sharing one page value followed by others gives `Incomplete` naming the value, still lists the others and ends; a count that differs twice gives `Incomplete` with both numbers, once doesn't; a throwing range gives `Incomplete` and no exception; cancelling returns what was listed with `Incomplete`; prefix `ZZ_` finds record `FUNCLIB_ZZ_X` and no message; `Customized` skips `PPLTOOLS`; a message range is inclusive at both ends; two dates of one App Engine step give one entry with the later. Then:

```csharp
var kinds = DefinitionCatalog.Kinds;
Check(ProjectSyncEngine.DefaultHandlers.All(h => kinds.Any(k => h.CanHandle(Sample(k).Item))), "every handler's definitions are listed");
Check(kinds.All(k => DefinitionFiles.FromItem(Sample(k).Item)!.Equals(Sample(k).Id)), "each kind's entries and items agree"); // Sample: ToEntry of a made-up row
```

- [ ] **Step 2: Run** `core-tests`. Expected: FAIL, types missing.
- [ ] **Step 3: Implement** the kinds, the listing and the two `SqlProxyDataManager` methods (`GenericDefinitionReader.RequireSafe` on every name). Test the SQL text and binds for a text, a number and a date-keyed kind, and one whose table is `PS_...`.
- [ ] **Step 4: Run** `core-tests`, then the full suite. Expected: exit 0.
- [ ] **Step 5: Commit** in both repositories. The report lists each kind with its table, keys and operator column, marking any column name that couldn't be confirmed from existing code, for the live check in Task 4.

---

### Task 4: Prove it on a whole database

The experiment's import timing command becomes the live check for this plan. It comes before any content is removed, so a wrong table or column shows up early. The developer runs it when they can; later tasks don't wait for it, and a kind it finds wrong is fixed when the results arrive.

**Files:**
- Modify: PUB `AppRefiner.Core/ProjectSync/Import/ImportProbe.cs`, `AppRefiner/Commands/BuiltIn/DebugImportProbeCommand.cs`, `AppRefiner.Core/Database/SqlProxyDataManager.cs` (drop `ListDefinitionKeys`), `docs/debug-only-code.md`
- Test: PRIV `AppRefiner.ApplyHarness/ImportProbeTests.cs`

**Interfaces:**
- Consumes: `DefinitionCatalog`, `DefinitionFiles`.

The command keeps its prompt for prefixes and sample size. It lists with the catalog (every kind, `ListAll`), exports each entry's `Item` with `ProjectSyncEngine.DefaultHandlers`, writes no definition files, and adds to the report, for each kind:
- `Incomplete` lists, with the reason;
- definitions where `FromPath` of any exported file isn't the listed id, with both, at most 20 per kind and the full count;
- a path two definitions wrote, and case-only collisions;
- a sample, at most 200 per kind, exported a second time and compared.

An empty prefix lists everything, and the prompt says so. It keeps what the review of the first version asked for: saving at most every 15 seconds, giving up after 20 failed reads in a row, estimating from good reads only.

A BI Publisher file inside a template is expected to map to its template: not a mismatch.

- [ ] **Step 1: Update the tests:** each line above from a fake catalog and fake handlers, including one mismatch, one shared path, one unstable export, and the existing give-up, saving and cancel tests.
- [ ] **Step 2: Run** `core-tests`. Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `core-tests`, then the full suite. Expected: exit 0. Building the harness also builds `AppRefiner.csproj`, so the command is compiled too.
- [ ] **Step 5: Commit** in both repositories.

---

### Task 5: Usage lookups

**Files:**
- Create: PUB `AppRefiner.Core/ProjectSync/Usage/DefinitionUsage.cs`, `ComponentStructure.cs`, `RecordFields.cs` (same folder)
- Modify: PUB `Handlers/PageSyncHandler.cs`, `ComponentSyncHandler.cs`, `RecordSyncHandler.cs` (move the lookup code out; output unchanged in this task)
- Test: PRIV `AppRefiner.ApplyHarness/UsageTests.cs`

**Interfaces:**
- Produces:

```csharp
public sealed record UsagePlacement(int Level, string? Scroll, string Rowset);
/// How: "page", "subpage", "secondary_page", "operation", "granted", "message", "tree", "field", "peoplecode", "section"
public sealed record DefinitionUse(string Kind, string Name, string File, string How, IReadOnlyList<UsagePlacement>? Placements = null);
/// Uses: at most 200, of Total. Problems: what couldn't be read.
public sealed record UsageResult(bool Exists, IReadOnlyList<DefinitionUse> Uses, int Total, IReadOnlyList<string> Problems);

public static class DefinitionUsage
{
    public static IReadOnlyList<string> Kinds { get; } // the table's first column
    public static UsageResult Find(IDataManager dataManager, string kind, string name);
}
public static class ComponentStructure { public static YamlMap? Read(IDataManager dataManager, string component, string market, List<string> warnings); }
public sealed record RecordFieldInfoRow(string Field, string Type, bool Key, bool Search, bool List);
public static class RecordFields { public static IReadOnlyList<RecordFieldInfoRow>? Read(IDataManager dataManager, string record); } // null: no such record
```

| Kind | Uses |
|---|---|
| `page` | Components, with scroll level and rowset, including through parent pages; pages that place it |
| `service` | Its operations |
| `service_operation` | Permission lists that grant it |
| `document` | Messages that use it |
| `access_group` | Trees it is in; permission lists granted it |
| `record` | Its record PeopleCode programs; pages with a control on it |
| `field` | Records it is on |
| `app_engine` | Its sections, each variant; its PeopleCode programs |

`ComponentStructure.Read` gives `structure`, `subpages` and `secondary_pages` as `component.yaml` shows them today. `RecordFieldInfoRow.Type` is spelled as `record.yaml` writes `type` today.

- [ ] **Step 1: Write the failing tests** over `FakeDb` tables: each kind with uses and without; a page reached through a subpage two levels up; an unknown name gives `Exists` false; a table read that throws gives a `Problems` entry and still returns the other uses; 250 uses gives 200 and `Total` 250; `ComponentStructure` equals what the handler writes for a component with a scroll and a subpage; `RecordFields` equals `record.yaml`'s types, including a subrecord's fields as it shows them.
- [ ] **Step 2: Run** `core-tests`. Expected: FAIL, types missing.
- [ ] **Step 3: Implement** by moving the existing code (`PageSyncHandler.Usage`, `Parents`, `CollectComponents`, `ComponentSyncHandler`'s structure builder), not copying it. The handlers call the moved code.
- [ ] **Step 4: Run** `core-tests`, then the full suite. Expected: exit 0, with no change to any file the handlers write.
- [ ] **Step 5: Commit** in both repositories.

---

### Task 6: The agent tools

**Files:**
- Modify: PRIV `CodeAssist/Connector/ConnectorProtocol.cs`, `ConnectorTools.cs`, `ConnectorDispatcher.cs` (all in `AppRefiner.CodeAssist.Engine`), and `AppRefiner.Mcp/ConnectorTools.cs`, `HeadlessDescriptions.cs`
- Modify: PUB `AppRefiner.Core/ProjectSync/SyncGuide.cs` (without naming Code Assist types)
- Test: PRIV `AppRefiner.ApplyHarness/UsageToolTests.cs`

**Interfaces:**
- Consumes: `DefinitionUsage.Find`, `ComponentStructure.Read`, `RecordFields.Read`.
- Produces three read-only tools: `find_usages` (`definition`: `kind:name`, as `get_definition` takes it), `get_component_structure` (`component`: `NAME.MARKET`), `get_record_fields` (`record`).

`get_record_fields` isn't in the spec's table. It replaces the removed `type`, which an agent writing SQL or PeopleCode needs constantly.

Decisions: the tools answer from the database, not the session's pending files, and their descriptions say so. A result shows `Total` when it is more than what is listed. `Problems` are always shown; "no uses" is only said when there are none.

- [ ] **Step 1: Write the failing tests:** each tool through `ConnectorDispatcher` with a result, a name that doesn't exist, and a failed read; `find_usages` with an unknown kind gives an error naming the kinds; each is in the headless list; `GuideTests` finds each in the guide.
- [ ] **Step 2: Run** `core-tests`. Expected: FAIL, unknown tool.
- [ ] **Step 3: Implement** the way `find_definitions` is wired in each file.
- [ ] **Step 4: Update `SyncGuide.cs`:** when to call each tool, in the page, component, record, App Engine, service and query access sections.
- [ ] **Step 5: Run** `core-tests`, then the full suite. Expected: exit 0.
- [ ] **Step 6: Commit** in both repositories.

---

### Task 7: Delete protections that don't read the lists

Deleting a record, or an App Engine program, is refused when it gained PeopleCode or sections since the sync. That compares the database with lists in `record.yaml` and `program.yaml` that Task 10 removes. This task comes first so there is never a version without the protection.

**Files:**
- Modify: PRIV `CodeAssist/Managed/ManagedDefinitions.cs` (`ManagedContext`), `RecordDefinitionChanges.cs`, `AppEngineProgramChanges.cs`, `CodeAssist/SessionRepository.cs`
- Test: PRIV `AppRefiner.ApplyHarness/DeleteGuardTests.cs`

**Interfaces:**
- Produces: `ManagedContext.BaselineText`, `Func<string, string?> { get; init; }`, default `_ => null`: the synced baseline's text of a file at this path in the project, else under `.refs/`; null when neither has it. The path's case doesn't matter (`SessionRepository.ReadBlob` is case sensitive today).

Rules:
- A program or section the database has is **known** when the old lists name it (a baseline from before Task 10) or `BaselineText` has its file.
- Deleting is refused while any isn't known, naming up to 10: "`<NAME>` also has `<parts>`, which aren't in the project or weren't there when it was synced. The delete would take them too: get them first, or insert them into the project and sync." The message gives the exact `get_definition` arguments for each part named, so the agent can do it in one call.
- For a section, a newer effective date than the synced file's own `effective_date` counts as not known. Read it from `BaselineText`, not `ReadFile`: the working copy may be edited or deleted in the same submission.
- `RecordDefinitionChanges`' fallback from the database's programs to `before.Peoplecode` (lines 274-275) goes. Real managers throw on a failed read, which must end as a problem and never a delete; only test fakes return null, so update those (`RecordStaleTests.cs:317`, `ReadOnlyCopiesTests.cs:1009`).

This is stricter than today for parts that were never in the project: they were listed in the file, so the delete went ahead; now the developer has to have them. Record it in the commit message.

- [ ] **Step 1: Write the failing tests:** for both types, each with an old-format baseline and with one that has no lists: all parts known (delete planned); one part added since (refused, named); a part known only through `.refs/` (delete planned); a section with a newer effective date (refused). Also a failed database read (a problem, no delete), and a detached restore (`DetachedApply.Prepare`) deleting a new record whose PeopleCode is also in the project (applies).
- [ ] **Step 2: Run** `core-tests`. Expected: the no-list cases FAIL.
- [ ] **Step 3: Implement**, setting `BaselineText` where `ManagedDefinitions.cs` builds a context (line 333), and passing it on where `PeopleCodeChanges.cs:104` builds one.
- [ ] **Step 4: Run** `core-tests`, then the full suite. Expected: exit 0.
- [ ] **Step 5: Commit** in PRIV.

---

### Task 8: Sessions synced before this change

`OwnedText` guards only `ManagedApplier.StaleMessage`. `submit_changes`, `sync_project` and the resync after a save compare whole files, so removing keys would report every pending edit as changed by someone else. `BaselineDrift` recognises only added keys.

**Files:**
- Modify: PRIV `CodeAssist/Connector/BaselineDrift.cs`, `Connector/ConnectorTools.cs` (sync result about line 104, submit about line 443), `ReviewResolver.cs` (279, 320), `SaveResync.cs` (317, 381, 490), `Managed/ManagedApplier.cs`
- Test: PRIV `AppRefiner.ApplyHarness/OldSessionTests.cs`

**Interfaces:**
- Produces: `static bool BaselineDrift.SameApartFromCopies(string path, byte[]? baseline, byte[]? database)`: both exist, and their type's `OwnedText` gives equal, non-null text. `StaleMessage` uses it too.

**The "Old sessions" rules, binding on Tasks 8 to 12:**
- Where `SameApartFromCopies` is true, the database hasn't changed: move the baseline to the database's version quietly, the way `ReviewResolver` already does it, keeping the agent's file and fixing the manifest's hash. Don't report a conflict, a drift or a stale file. In `sync_project`, do this before `conflicts` is built, and leave the file in `keptYourChanges`.
- `OwnedText` keeps leaving out the removed keys, so an old baseline and a new export compare equal.
- Document classes keep the removed properties, and schemas keep the keys, marked `"deprecated": true` with a description saying what replaced them. A file that still has them is accepted and they are ignored. There is no warning when they equal the synced baseline the edit was made on, or when the baseline no longer has them.
- A real change by someone else is still reported in every one of these places.

- [ ] **Step 1: Write the failing tests,** each with a real session folder, an old-format baseline, a pending edit, and a database export with the copies changed or removed (simulate the removal with a changed export until Task 9): `sync_project` doesn't list it under `conflicts`, now or on a second sync; `submit_changes` submits it with no conflict; the resync after a save doesn't mark it; Apply isn't stale; the agent's edit is still in the file. Then the same four with a real change as well: each still reports it.
- [ ] **Step 2: Run** `core-tests`. Expected: FAIL on `sync_project` and `submit_changes`.
- [ ] **Step 3: Implement.** Check each byte comparison listed above, and any other of `BaselineContent` against a database file; say in the report what each now does.
- [ ] **Step 4: Run** `core-tests`, then the full suite. Expected: exit 0.
- [ ] **Step 5: Commit** in PRIV.

---

### Task 9: Pages and components without copied content

**Files:**
- Modify: PUB `Handlers/PageSyncHandler.cs`, `ComponentSyncHandler.cs`, `PageLayoutSketch.cs`, `Schemas/page.schema.json`, `Schemas/component.schema.json`, `References/ReferenceScanner.cs`, `SyncGuide.cs`
- Modify: PRIV `CodeAssist/Managed/PageChanges.cs`, `ComponentChanges.cs`, `UiDocuments.cs`
- Test: PRIV `AppRefiner.ApplyHarness/OwnContentPageTests.cs`

**Interfaces:**
- Consumes: Task 5's lookups and Task 8's "Old sessions" rules. `PageLayoutSketch` stays, for `layout_page` and `preview_page`.

What goes: page `used_by` and `embedded_in`; component `structure`, `subpages` and `secondary_pages`; `layout.txt`; and label or static text read from the message catalog. The control keeps the message set and number, and its label type.

Label text stored on the page itself (`PSPNLFIELD.LBLTEXT`) stays, even where it started as a field's label: it is the page's own copy, and changing the field doesn't change it. Task 12's document records that.

For old sessions, besides Task 8's rules:
- `OwnedText` for a page also leaves out label text that came from a message.
- `layout.txt`: the next sync removes an unchanged one through the engine's existing stale-file handling. A pending add, edit or delete of one plans as nothing to do, not as a problem.

**`layout_page` and `preview_page`** measure and draw the label text that goes (`PageLayoutHelper.cs:138-145,190-191`, `PageFileSketch.cs:31`). Both now read a message's text from the database when a control names one and has no text.

**Load References** reads two of the removed keys (`ReferenceScanner.cs`): `used_by` leads from a page to its components, and `structure` leads from a component to its records. Both edges stay, now from Task 5's lookups; the scanner still reads the keys in old files.

Also: `AddRelated` and `AddRelatedPages` exist only because those keys changed with other definitions. Remove them if nothing else needs their re-baselining, and say what you checked.

- [ ] **Step 1: Write the failing tests:** the exported page and component don't have the keys, and no `layout.txt` is written; a label from a message keeps the set and number and has no text; changing the message's text, adding the page to a component, and adding a field to a page of a component each leave the other definition's export byte for byte the same; an old-format baseline with a new-format database isn't stale, and a real change with it is; a pending edit made on an old-format file applies; an unchanged `layout.txt` is removed by the next sync, and an added or edited one doesn't block Apply; a control labelled from a message measures and draws the same as before; Load References finds the same components and records as before.
- [ ] **Step 2: Run** `core-tests`. Expected: FAIL on the exports.
- [ ] **Step 3: Implement.** Correct the header comments the handlers write, and the guide's table rows and sections.
- [ ] **Step 4: Run** `core-tests`, then the full suite. Expected: exit 0. Existing tests that read the removed keys now test the lookups, or go if Task 5 already covers them; the report names each.
- [ ] **Step 5: Commit** in both repositories.

---

### Task 10: Records and App Engine programs without copied content

**Files:**
- Modify: PUB `Handlers/RecordSyncHandler.cs`, `AppEngineSyncHandlers.cs`, the matching files in `Schemas/`, `References/ReferenceScanner.cs`, `SyncGuide.cs`
- Modify: PRIV the matching `*Changes.cs` and document classes
- Test: PRIV `AppRefiner.ApplyHarness/OwnContentRecordTests.cs`

**Interfaces:**
- Consumes: Task 5's lookups, Task 7's `BaselineText` and Task 8's "Old sessions" rules. The rules in short: `OwnedText` keeps leaving out the removed keys; document classes and schemas keep them as deprecated; a file that has them is accepted and they are ignored.

What goes: record `peoplecode` and `fields[].type`; App Engine program `sections` and `peoplecode`.

What stays: everything a record stores about its fields (keys, edits, defaults, labels), and a section's own keys.

Load References keeps every edge these lists gave it, from Task 5's lookups.

- [ ] **Step 1: Write the failing tests:** none of the keys is exported; for each, the change to the other definition that used to alter this file leaves the export byte for byte the same; an old-format baseline with a pending edit goes through `sync_project`, `submit_changes` and Apply, and a real change is still refused; Task 7's delete protections hold with new-format exports; a new record whose fields have no `type` still plans; Load References still follows a record and a program to their PeopleCode where it does today.
- [ ] **Step 2: Run** `core-tests`. Expected: FAIL on the exports.
- [ ] **Step 3: Implement.** Search PRIV for every reader of each removed property first. One that needs the value reads the database; none may treat a missing list as "none".
- [ ] **Step 4: Run** `core-tests`, then the full suite. Expected: exit 0; the report names each existing test changed and why.
- [ ] **Step 5: Commit** in both repositories.

---

### Task 11: Integration Broker and query access without copied content

**Files:**
- Modify: PUB `Handlers/CuratedFormats.cs`, `TreeSyncHandlers.cs`, the matching files in `Schemas/`, `References/ReferenceScanner.cs`, `SyncGuide.cs`
- Modify: PRIV the matching `*Changes.cs` and document classes
- Test: PRIV `AppRefiner.ApplyHarness/OwnContentAccessTests.cs`

**Interfaces:**
- Consumes: Task 5's lookups, Task 7's `BaselineText` and Task 8's "Old sessions" rules. The rules in short: `OwnedText` keeps leaving out the removed keys; document classes and schemas keep them as deprecated; a file that has them is accepted and they are ignored.

What goes: service `operations`; service operation `security`; document `messages`; access group `trees`; and in query access trees each group's `description` and `granted_to`.

What stays: a tree's groups, their nesting and their records; a document's `formats` and `dependencies`.

Load References keeps service to operations, from Task 5's lookup. It drops service operation to permission lists: who may call an operation isn't something its code needs, and `find_usages` answers it. The guide says so.

- [ ] **Step 1: Write the failing tests:** none of the keys is exported; for each, the change to the other definition that used to alter this file leaves the export byte for byte the same; an old-format baseline with a pending edit goes through `sync_project`, `submit_changes` and Apply, and a real change is still refused; the permission list, access group and tree plans that read `granted_to` or `trees` get the same answer from the database; Load References goes from a service to its operations.
- [ ] **Step 2: Run** `core-tests`. Expected: FAIL on the exports.
- [ ] **Step 3: Implement.** Search PRIV for every reader of each removed property first. One that needs the value reads the database; none may treat a missing list as "none".
- [ ] **Step 4: Run** `core-tests`, then the full suite. Expected: exit 0; the report names each existing test changed and why.
- [ ] **Step 5: Commit** in both repositories.

---

### Task 12: Check every handler against the rule

**Files:**
- Create: PUB `docs/architecture/sync-file-ownership.md`
- Modify: PUB any handler that breaks the rule, its schema and `SyncGuide.cs`; PRIV the matching types
- Test: PRIV `AppRefiner.ApplyHarness/FileOwnershipTests.cs`

For each handler, list every table it reads and whose rows they are. A value from a table keyed by another definition breaks the rule.

Decisions:
- **Message and document generated schemas:** kept when PeopleTools stores them in the definition's own tables (`PSMSGSCHEMA`, `PSMSGNRSCHEMA` and the document equivalent). Dropped if AppRefiner builds them.
- **Query `.sql`** stays, as the spec says. If its text depends on record or field definitions, the document records that as the one known exception.
- **Page label text** stays where it is the page's stored copy (Task 9); say so.
- A portal entry's folder path stays: where it sits is its own parent key, though moving a folder also moves the files below it. The document says so.
- A value found here that a Code Assist plan or the guide depends on is removed only if a Task 5 lookup covers it. Otherwise leave it, record it in the document as open, and report it. Don't add tools.

- [ ] **Step 1: Write the document:** a table with one row per handler: tables read, owner of each, verdict.
- [ ] **Step 2: Write the tests:** exporting twice gives identical files for one definition of every handler `FakeDb` can serve; for each violation found, the failing test that shows another definition's change altering the file.
- [ ] **Step 3: Run** `core-tests`. Expected: FAIL for each violation. If there are none, say so in the report.
- [ ] **Step 4: Fix them**, following Task 8's "Old sessions" rules.
- [ ] **Step 5: Run** `core-tests`, then the full suite. Expected: exit 0.
- [ ] **Step 6: Commit** in both repositories.

---

## After the tasks

- Whole-branch review of both repositories, then move both branches forward.
- Live, by the developer: rebuild; run the command on EP92U058 with a prefix and then with none; re-sync a project that was synced before this change and check nothing is reported as changed; try the three new tools once.
- Tell whoever is changing Pivet's layout about the escaping, the three changed paths and the removed content.
