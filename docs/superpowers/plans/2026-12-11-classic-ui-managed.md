# Pages, components, menus and content references: implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or
> superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Review Apply creates, edits and deletes classic pages, components, menus, content references and permission
list page access from the files sync writes, so the agent can build a working page-with-a-button chain in one go.

**Architecture:** One `IManagedDefinition` per kind in `AppRefiner/CodeAssist/Managed/` (`PageChanges`,
`ComponentChanges`, `MenuChanges`, `ContentReferenceChanges`), each planning one generated %Metadata program, plus
`pages` support in `PermissionListChanges`. Page sync gains `at`/`size`; typed YAML documents are added for the four
kinds. Shared apply code gains a read-back success test for pages and a re-baseline after a self-committed failure.

**Tech Stack:** C# (.NET 8, WinForms), PeopleCode `%Metadata` via `SqlProxy.ExecPeopleCode`, PcRun for offline
compiles and live probes, the scratchpad `rec2` harness for offline tests.

**Spec:** `docs/superpowers/specs/2026-12-11-classic-ui-managed-design.md`

## Global Constraints

- No direct SQL writes. Generated programs may only SELECT (for checks and read-back); every change goes through
  %Metadata managers.
- Existence checks use SQL filtered on key columns (`ManagedSql.Exists` / `Rows`), never `GetDefn` (caches misses);
  the SQL proxy returns one phantom empty row for no match.
- Generated programs use `MetadataTemplates.ScriptBuilder`; functions are declared before main-line statements;
  never name a local `&f`/`&F` etc. that collides with a global (PeopleCode names are case-insensitive).
- `PageDefn` SaveNewDefn / UpdateDefn always return False: a page step's OK comes from read-back, never the return.
- Page and content reference saves commit the open transaction: all checks and lookups run before the save.
- Editing an existing component page row (`Pgt`) or menu item (`Mit`) sets that row's `Status` (2 = changed; Task 1
  confirms the value) or the edit is dropped.
- Content reference create sets: `LanguageCd` ENG, `CntPrvName` LOCAL_NODE, `CrefUsageType` TARG,
  `CrefTemplateType` HTML, `CrefStorageType` RMTE, `CrefURLType` UPGE, `TemplateName` DEFAULT_TEMPLATE,
  `EffectiveDate`/`CreationDate` %Date, `IsVisible` True, URI segments menu/component/market,
  `URLLogical` `c/MENU.COMP.MKT`.
- New component defaults: `LanguageCd` ENG, `DeferProcMode` True, `InclNavigation` True, `AllowActModeSel` True,
  `ShowTbar` 1, `Use` 1. New menu defaults: `LanguageCd` ENG, `Installed` True, `GroupOrder`/`MenuOrder` 9999.
- Manager keys: PageDefn `Key(9,name)` rows `Pft`; ComponentDefn `Key(10,name,39,market)` rows `Pgt`;
  MenuDefn `Key(3,name)` rows `Mit`; PortalRegStructDefn `Key(98,portal,100,"C",101,objname)` children `Attr`,
  `Permission` (PermName, PermType "P" for a permission list); PermissionListDefn rows `Ait` (MenuName, BarName,
  BarItemName, PnlItemName, DisplayOnly, AuthorizedActions).
- Generic row access: `GetFieldIndex("Field.left")`, `SetFieldValue`, `GetFieldValue`; `Append_X(n)` inserts after
  n (0 = first) and returns the row, `Get_X(i)` is 1-based, `Delete_X(i)`, `Count_X`.
- Tools version: verified on 8.63 only; result messages don't claim more.
- Offline tests: scratchpad harness `C:\Users\tslat\AppData\Local\Temp\claude\s\922351809226\scratchpad\rec2`
  (references `scratchpad\arbuild\AppRefiner.dll`; anything a test calls must be `public`). Command:
  `dotnet build C:/Users/tslat/repos/GitHub/AppRefiner/AppRefiner/AppRefiner.csproj -c Debug -o C:/Users/tslat/AppData/Local/Temp/claude/s/922351809226/scratchpad/arbuild && dotnet run --project C:/Users/tslat/AppData/Local/Temp/claude/s/922351809226/scratchpad/rec2/rec2.csproj`
  — expected last line `ALL PASS`. Each kind gets its own `scratchpad/rec2/<Kind>Tests.cs`, registered in
  `rec2/Program.cs` with `fails += <Kind>Tests.Run();` before the ALL PASS line.
- Every generated program compiles offline: dump it from the harness and run
  `D:\Work\ihub\App Designer\861\PcRun\bin\Release\net8.0-windows7.0\PcRun.exe <863 tools dir> --file gen.pcode --norun --nodump`.
- Commit locally after each task; never push; never commit `agent-assist-handoff.md`. In AppRefiner never use
  `MessageBox.Show`; log with AppRefiner's `Debug.Log`.

## Review Focus

1. Editing one control on a delivered page (e.g. relabel a button) must leave every other `Pft` row and every
   property not behind a changed key exactly as stored — the program touches only matched-and-changed rows.
2. A page file whose baseline predates `at`/`size` (synced before Task 2) must not read as "every control moved":
   a control with no `at`/`size` in the baseline keeps its stored position unless the agent's file gives one.
3. Two controls bound to the same `REC.FIELD` (e.g. a field shown twice) match by occurrence; deleting the first
   must delete the first stored row, not the second.
4. Deleting a component that a menu outside the agent's changes still opens is refused (the manager would silently
   delete that menu's items and their page access).
5. A new content reference whose URL `c/MENU.COMP.MKT` already exists in the portal is refused at planning, not
   left to a modal error box.

---

### Task 1: Live probes (controller runs, PcRun + PIA)

**Files:** scratchpad `pgm/probe-*.pcode` (not in the repo). Results: a "Probe results" section appended to the spec,
and `AppRefiner/CodeAssist/Managed/PageControlDefaults.cs` data the later tasks consume.

**Produces:** `PageControlDefaults` — `public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, object>> ByType`
keyed by the page.yaml type names (`edit_box`, `push_button`, ...), values are `Pft` field name → value to set on a new
control; and `public static (int Width, int Height) DefaultSize(string type, int fieldLength)`.

- [ ] For each creatable type (`static_text`, `frame`, `group_box`, `edit_box`, `drop_down`, `long_edit`,
      `check_box`, `radio_button`, `push_button`, `horizontal_rule`, `grid` + columns, `scroll_area`, `subpage`,
      `secondary_page`): dump a delivered page that has one (generic dumper `861/docs/metadata/templates/ui-defn-dump.pcode`)
      and take its non-positional `Pft` values.
- [ ] Build one probe page with every type through `PageDefn`, commit, read back, and load it in PIA (curl, as in the
      spike). Record which types save and render; a type that can't is marked "create refused" in the spec.
- [ ] Probe: menu item relabel without and with `Status`; component page relabel with Status 1 vs 2. Record which
      value works.
- [ ] Probe: page in-place edit of label, position and size via `Get_Pft(i)`; record that other properties stay.
- [ ] Write `PageControlDefaults.cs` from the results; commit with the spec update.

### Task 2: Page sync writes layout; typed page document

**Files:**
- Modify: `AppRefiner/ProjectSync/Handlers/PageSyncHandler.cs` (`ToYaml`: add `at`, `size`; grid columns `size` width only)
- Modify: `AppRefiner/ProjectSync/Schemas/page.schema.json` (add `at`, `size`; drop "Layout isn't included")
- Create: `AppRefiner/CodeAssist/Managed/UiDocuments.cs` (typed YAML models)
- Test: `scratchpad/rec2/PageTests.cs`

**Interfaces — Produces:**
- `PageDocument { string Page; string? Type; string? Description; string? LongDescription; string? StyleSheet; PageSizeDocument? Size; List<PageControlDocument>? Controls; }` (plus the read-only keys as pass-through properties so parsing a synced file never fails).
- `PageControlDocument` with one string property per control type key (`StaticText`, `EditBox`, ... `AnalyticGrid`),
  `string? Name, Label, Record, RelatedTo, Value, OnValue, OffValue, Action...` (every key in the schema),
  `int[]? At`, `int[]? Size`, `List<PageControlDocument>? Controls, Columns`, and
  `(string Type, string Value) TypeAndValue()` returning the single type key that is set.
- `ComponentDocument`, `MenuDocument` (+ `MenuBarDocument`, `MenuItemDocument`), `ContentReferenceDocument`
  (+ target/security sub-documents) mirroring their schemas, with underscore YAML naming as the existing documents use.

- [ ] Failing test: export a FakeDb page (PSPNLDEFN + two PSPNLFIELD rows: edit box at 20,36–420,56; push button
      20,72–140,96) and assert the YAML contains `at: [20, 36]`, `size: [400, 20]`, `at: [20, 72]`, `size: [120, 24]`.
- [ ] Failing test: parse every schema example in this plan's spec (the page.yaml example) and a synced
      component/menu/cref YAML from the harness fixtures into the typed documents without error; `TypeAndValue()` on
      the edit box gives `("edit_box", "ZZ_DEMO_WRK.DESCR100")`.
- [ ] Implement; run harness → ALL PASS; commit.

### Task 3: Permission list page access

**Files:** Modify `AppRefiner/CodeAssist/Managed/PermissionListChanges.cs`; test `scratchpad/rec2/PermissionPagesTests.cs`.

**Interfaces — Consumes:** menu file path `SyncPaths.Relative("menus", menu, "menu.yaml")` and
`ComponentSyncHandler.PathFor(name, market)`.

- Remove `NotYet(plan, "pages", ...)`. Rows keyed by (menu, bar, component, page) upper-cased; diff add / remove /
  change (`display_only`, `authorized_actions`; `actions` decoded must agree with `authorized_actions`, else a problem).
- Added row: the menu item (PSMENUITEM menu/bar/item) must exist, or the agent's menu file must create it → Waiting;
  the page must be on the component (PSPNLGROUP) or the agent's component file adds it → Waiting; else a problem.
- Program: `Append_Ait`/`Delete_Ait`/in-place edit on `PermissionListDefn`, then `UpdateDefn`.

- [ ] Failing tests: add one row for an existing menu item → one op "Give access to page ..."; add for a menu item the
      agent's menu file creates → Waiting on that path; `actions: [add]` with `authorized_actions: 2` → problem;
      reordering rows only → NothingToDo.
- [ ] Implement; compile the generated program offline; ALL PASS; commit.

### Task 4: Menus

**Files:** Create `AppRefiner/CodeAssist/Managed/MenuChanges.cs`; register in `ManagedDefinitions.All`;
test `scratchpad/rec2/MenuTests.cs`.

**Interfaces — Produces:** `MenuChanges : IManagedDefinition` (Kind "menu", owns `menus/<MENU>/menu.yaml`,
`ItemFor` → ProjectObjectType.Menu, `OpenTarget` → "MENU.<name>"), `public static string PathFor(string menu)`.

- Writable keys and defaults per spec "Menus". Items keyed by (bar, item); add → `Append_Mit`, remove → `Delete_Mit`,
  change → in-place with `Status` (Task 1 value).
- An item's component must exist (PSPNLGRPDEFN name+market) or be created by the agent's component file → Waiting.
- Delete menu / remove item: refused while PSAUTHITEM or PSPRSMDEFN (URL `c/MENU.COMP.MKT` or URI segments) outside
  the agent's changes names that item. "Outside the agent's changes" = not in a file the agent changed in the same
  submission whose new version drops it.

- [ ] Failing tests: new menu with one item whose component is in the agent's files → Waiting; existing component →
      ops "Create menu", "Add item USE.ZZ_X"; relabel item → op with Status in program text; remove an item that
      PSAUTHITEM names (not in agent's changes) → problem; the same with the agent's permission list dropping it → OK.
- [ ] Implement; compile offline; ALL PASS; commit.

### Task 5: Content references

**Files:** Create `AppRefiner/CodeAssist/Managed/ContentReferenceChanges.cs`; register; test `scratchpad/rec2/CrefTests.cs`.

**Interfaces — Produces:** `ContentReferenceChanges : IManagedDefinition` (Kind "content reference", owns
`portal_registry/<PORTAL>/.../<CREF>.yaml` except `_folder.yaml`; `public static string PathFor(string portal, IReadOnlyList<string> folders, string cref)` consistent with `PortalRegistryLayout`).

- Create: component targets only (other target types refused with a message). Parent folder from the path's last
  folder segment (or `parent`; must agree) must exist in PSPRSMDEFN (RefType F). URL `c/MENU.COMP.MKT` must not exist
  in the portal (PSPRSMDEFN.PORTAL_URLTEXT or URI columns — use whatever the spike's duplicate error checked). Security
  must name at least one permission list or role. Menu item / component must exist or be created by the agent → Waiting.
- Update: label, description, sequence, hidden, public, security (Permission rows), attributes (Attr rows), target.
  A folder move (file deleted under one folder, added under another, same object name, same submission) is applied
  by the added file's plan as an update of `PrntObjName`; the deleted file's plan becomes NothingToDo with
  "moved to <path>".
- Delete: DeleteDefn.

- [ ] Failing tests: create under existing folder → ops incl. "Create content reference"; missing folder → problem;
      URL taken → problem naming the other cref; no security → problem; move pair → one update op + one NothingToDo.
- [ ] Implement (program sets every Global Constraints cref field); compile offline; ALL PASS; commit.

### Task 6: Components

**Files:** Create `AppRefiner/CodeAssist/Managed/ComponentChanges.cs`; register; test `scratchpad/rec2/ComponentTests.cs`.

**Interfaces — Produces:** `ComponentChanges : IManagedDefinition` (Kind "component", owns
`components/<COMP>.<MKT>/component.yaml`, `OpenTarget` "COMPONENT.<name>.<market>" or what App Designer's Results list uses).

- Writable / read-only keys per spec "Components"; edits to `structure`, `subpages`, `secondary_pages`, `fluid` are
  problems ("change the pages instead"). New component with no pages / no search record / no actions → problem.
- Pages: each page must exist or be created by the agent → Waiting. Rows keyed by item name; add `Append_Pgt`
  (ItemName, ItemLabel, PnlName), remove `Delete_Pgt`, change in place with Status.
- Delete: refused while PSMENUITEM, PSAUTHITEM or PSPRSMDEFN rows outside the agent's changes point at it (the
  manager deletes menu items and their page access itself).

- [ ] Failing tests: new component with page from agent's files → Waiting; with existing page → ops; delete while a
      menu not in agent's changes opens it → problem; delete when the agent's menu file removes that item → OK and
      the plan's dependency puts the menu first (Waiting on the menu path until it is applied).
- [ ] Implement; compile offline; ALL PASS; commit.

### Task 7: Pages — create and delete

**Files:** Create `AppRefiner/CodeAssist/Managed/PageChanges.cs`; register; test `scratchpad/rec2/PageTests.cs`.

**Interfaces — Consumes:** `PageDocument` (Task 2), `PageControlDefaults` (Task 1).
**Produces:** `PageChanges : IManagedDefinition` (Kind "page", owns `pages/<PAGE>/page.yaml`; `layout.txt` edits are
problems "edit page.yaml"), `public static IReadOnlyList<FlatControl> Flatten(PageDocument doc)` giving controls in
file depth-first order with `Level` (grid/scroll area children = container level + 1).

- Create: header (PnlUse 11, GridHorz/GridVert 4, LanguageCd ENG, Rect from `size` or the controls' extent + 8,
  DeferProcMode 1, MaxPnlFldID), then each control: defaults for its type, then type, binding, label, position.
  Missing `size` → `PageControlDefaults.DefaultSize`; missing `at` → previous control's left, previous bottom + 8
  (first control 8,8). Bound fields must exist on their record (PSRECFIELD) or the agent's record file adds them →
  Waiting. Types Task 1 marked unsupported → problem.
- Read-back: after the save, the program SELECTs PSPNLFIELD for the page and compares count, FIELDTYPE, RECNAME,
  FIELDNAME and the four position columns in order with what it wrote; the step's OK/ERR comes from that.
- Delete: refused while PSPNLGROUP (component) or PSPNLFIELD subpage/secondary references outside the agent's changes
  use it.

- [ ] Failing tests: the spec's example page.yaml as a new file → ops list each control; generated program contains
      `Append_Pft`, the defaults for `edit_box`, and the read-back SELECT; a control with no `at` gets top = previous
      bottom + 8; binding to a missing field → problem; delete while a component uses it → problem.
- [ ] Implement; compile offline; ALL PASS; commit.

### Task 8: Pages — edit

**Files:** Modify `PageChanges.cs`; test `scratchpad/rec2/PageEditTests.cs`.

- Match baseline and agent controls per spec: bound controls by (type, binding|name, occurrence); unbound by (type,
  occurrence among unbound of that type). Stored row index for each baseline control: the i-th PSPNLFIELD row with
  that identity in FIELDNUM order.
- Unchanged → untouched. Changed keys → `Get_Pft(i)` and set only the properties behind those keys. Unmatched agent
  control → insert after the stored row of its depth-first predecessor in the file (level per spec). Unmatched
  baseline control → `Delete_Pft`. Binding change → delete + add. Deletes run highest index first.
- Relative order of matched controls differs from baseline order → problem "delete the control and add it where it
  should go".
- Baseline control with no `at`/`size` (old sync): keep stored position unless the agent's file gives one.
- Control inside a group box's `controls` but outside its rectangle → warning.

- [ ] Failing tests: relabel one button → exactly one `Get_Pft` edit setting the label only; same binding twice, delete
      the first → `Delete_Pft` of the first stored index; add after a control → inserted at predecessor index + 1;
      swap two existing controls → problem; old baseline without `at` + agent adds nothing → NothingToDo;
      static text text change → in-place label edit, not delete + add.
- [ ] Implement; compile offline; ALL PASS; commit.

### Task 9: Shared apply: page read-back and re-baseline

**Files:** Modify `AppRefiner/CodeAssist/Managed/ManagedApplier.cs`, `ManagedDefinitions.cs` (`ManagedPlan.SelfCommits` bool),
and the review window's handling of `ChangedDatabase` (`CodeAssistReviewWindow.cs` around the existing reload).

- `ManagedPlan.SelfCommits` (true for pages and content references): the applier reports a failed self-committing
  run with `ChangedDatabase = true` and the run log.
- After a `ChangedDatabase` failure, the item's baseline is re-read from the database (the sync export) while the
  agent's version is kept; the item is re-planned against it.

- [ ] Failing test: a ManagedApplyResult with ChangedDatabase for a page item → the item's baseline is replaced by
      the fresh export and the proposed text is unchanged (test the re-baseline function directly; make it public).
- [ ] Implement; ALL PASS; full solution build `dotnet build "App Refiner.sln" -c Debug` clean; commit.

### Task 10: What the agent is told

**Files:** `AppRefiner/ProjectSync/Schemas/{page,component,menu,portal_content_reference,permission_list}.schema.json`
descriptions; `SyncGuide` (find it with `grep -rn "Building a REST service" AppRefiner`).

- Schema descriptions: which keys are writable, `at`/`size` units and defaults, dependency order.
- New guide section "Building a classic component": derived work record with the button field, page.yaml,
  `records/<REC>/<FIELD>/FieldChange.pcode` (use the path layout `ProgramPaths` expects), component, menu item,
  content reference under an existing folder with security, permission list page access. It does not say what to build.

- [ ] Test: harness asserts the guide text contains "Building a classic component" and each schema still parses as JSON.
- [ ] Implement; ALL PASS; commit.

### Task 10b: Page layout tools (`layout_page`, `preview_page`) and submit-time layout warnings

**Files:** Create `AppRefiner/CodeAssist/Managed/PageLayoutHelper.cs` (pure layout and checks over `PageDocument`);
register the two tools where `find_definitions` is defined (`AppRefiner/CodeAssist/Connector/ConnectorTools.cs`,
`ConnectorProtocol.cs`, and `AppRefiner.Mcp/ConnectorTools.cs` — follow the existing tool's full path);
modify `PageChanges.cs` (warnings) and `PageLayoutSketch.cs` (render from a `PageDocument`). Test:
`scratchpad/rec2/PageLayoutTests.cs`.

**Interfaces — Produces:**
- `public static PageDocument PageLayoutHelper.Layout(PageDocument doc, Func<string, int> textWidthPx, Func<string, int?> fieldLength)`
  — fills `at`/`size` only where missing, per spec "Layout help from AppRefiner".
- `public static IReadOnlyList<string> PageLayoutHelper.Check(PageDocument doc, Func<string, int> textWidthPx)` —
  overlap, out-of-page, label collision, outside-group-box messages, naming controls by type and value.
- `public static int PageLayoutHelper.MeasureText(string text, string? styleSheet)` — GDI measurement
  (`TextRenderer.MeasureText`) with the page font, MS Sans Serif 8 pt fallback.
- `public static byte[] PageLayoutHelper.RenderPng(PageDocument doc, IReadOnlyList<string> problems)` — 1:1 pixel
  picture of the page (boxes, labels in the page font, group boxes / grids outlined, problem controls in red);
  `preview_page` returns it as MCP image content (ModelContextProtocol 2.2.0 `ImageContentBlock`, image/png) plus the
  problem list and the ASCII sketch as text.

- [ ] Failing tests (fake `textWidthPx` = 6 px per char): three edit boxes with labels "Name", "Description",
      "ID" and no `at` → all three share one left edge = 8 + 6*len("Description") + gap, tops increase by
      row height, no overlaps; a control that has `at` is kept and the others avoid it; a group box with two
      children grows to contain them; `Check` reports two controls at the same rectangle as an overlap and a
      control at x = page width as outside the page.
- [ ] Implement; wire the tools (input: page file path; `layout_page` writes the agent's file through the same
      path the agent's edits take and returns summary + sketch; `preview_page` returns sketch + `Check` list);
      PageChanges adds `Check` results as warnings.
- [ ] ALL PASS; full solution build clean; commit.

### Task 10c: SQL objects create / variant / delete

**Files:** Create `AppRefiner/CodeAssist/Managed/SqlObjectChanges.cs`; register in `ManagedDefinitions.All`;
modify `AppRefiner/CodeAssist/EditorTargets.cs` (stop routing `sql/*.sql` to the SQL editor — user decision: all SQL
object edits go through %Metadata); test `scratchpad/rec2/SqlObjectTests.cs`.

**Interfaces — Produces:** `SqlObjectChanges : IManagedDefinition` (Kind "SQL object", owns every `sql/*.sql`; `OpenTarget` as the SQL editor target uses).

- Per spec "SQL objects". Manager `SqlRepositoryDefn`, SQLTYPE "0"; statement rows `StmtT` (Market, DbType, EffDt,
  SqlText). Find the DbType code for each platform suffix the sync writes (`SqlSyncHandler.VariantFileName`) — generic
  is 32 (as view SQL uses); probe the others live if a variant is involved.
- Delete refusal: references in stored PeopleCode (PSPCMNAME rows naming the SQL id — find the reference type code)
  and App Engine (PSAESTMTDEFN uses SQLID for its own statements, not SQL objects — check for a real reference
  table) outside the agent's changes.
- Read-back via PSSQLTEXTDEFN.

- [ ] Failing tests: new `sql/ZZ_X.sql` → op "Create SQL object ZZ_X"; new `sql/ZZ_X.ORACLE.sql` for an existing
      object → op "Add ORACLE variant"; base file deleted with a variant file left → problem; base edit of an existing
      object → op "Update SQL object ZZ_X" (GetDefnToUpdate, StmtT row SqlText) and EditorTargets no longer claims it; delete while PSPCMNAME references it → problem.
- [ ] Implement; offline compile; live create / variant / delete on EP92U058 (authorized; ZZ_ names; clean up);
      ALL PASS; commit.

### Task 11: End to end (needs the developer)

- [ ] Build; ask the developer to restart App Designer with the new AppRefiner, then run a session where the agent
      builds a new `ZZ_E2E_*` chain (record, page with edit box + button, FieldChange, component, menu, cref,
      permission list access). Apply all from review. Check in PIA with curl: page renders, button POST changes the
      field.
- [ ] Have the agent move the button and add a field; apply; re-check in PIA.
- [ ] Have the agent delete the whole chain; apply; confirm with SQL counts that every row is gone.
- [ ] Record results in the spec's status line.
