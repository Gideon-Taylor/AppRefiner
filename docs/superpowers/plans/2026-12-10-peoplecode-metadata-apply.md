# Applying PeopleCode through %Metadata: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Apply in the code assist review window saves PeopleCode programs through `%Metadata` (one Apply per change, in dependency order, cycles via a stub), falling back to the App Designer editor only when the code doesn't compile.

**Architecture:** A new non-path-owned managed type, `PeopleCodeChanges`, plans every added or edited PeopleCode file (except App Engine) the way `AppClassChanges`/`ProgramDeletion` plan theirs: it builds a `%Metadata` program around `PeopleCodeProgram_Manager.UpdateProgram`. `ManagedApplier` runs it (two runs for a new class), parses a compile failure out of the run log, and the review window then routes that item into `EditorApplier` with the error selected. `ReviewPlanner` adds review-only Waiting for programs open in an editor, and a cycle pass. The review window applies in rounds (apply Ready, re-plan, repeat).

**Tech Stack:** C# / .NET 8 WinForms (AppRefiner), PeopleCode `%Metadata` run through `SqlProxy.ExecPeopleCode`, the self-hosted PeopleCode parser (`PeopleCodeParser.SelfHosted`).

**Spec:** `docs/superpowers/specs/2026-12-10-peoplecode-metadata-apply-design.md`

## Global Constraints

- No direct SQL writes: generated PeopleCode may only `SELECT` (`SQLExec("SELECT ...")`); every change goes through `%Metadata` methods.
- Runs use `PeopleCodeRunFlags.CommitOnOk | PeopleCodeRunFlags.PatchMode`, one `ExecPeopleCode` per run, under `session.ResyncLock`.
- App Engine PeopleCode (`program.Root == PSCLASSID.AEAPPLICATIONID`) stays `Readiness.Manual` with today's reason text.
- Program deletes are unchanged (`ProgramDeletion`, `AppClassChanges` delete path).
- Never `MessageBox.Show`; use `MessageBoxDialog`/`TextViewDialog`. Log with AppRefiner's `Debug.Log` / `Debug.LogException`.
- Waiting caused by an open editor is review-only: it must never go into `ManagedPlan.Waiting` (the agent's submit tool, `ConnectorTools` ~line 282, refuses any `Waiting` whose `SatisfiedBy` isn't a changed file).
- Repo: `C:\Users\tslat\repos\GitHub\AppRefiner`, branch `project-exploration`. Commits are local only: never push. Never commit `agent-assist-handoff.md`.
- Offline tests live in the scratchpad harness `C:\Users\tslat\AppData\Local\Temp\claude\s\922351809226\scratchpad\rec2` (references the prebuilt `scratchpad\arbuild\AppRefiner.dll`). Anything a test calls must be `public` (the harness is another assembly).
- Test command (every task): 
  `dotnet build C:/Users/tslat/repos/GitHub/AppRefiner/AppRefiner/AppRefiner.csproj -c Debug -o C:/Users/tslat/AppData/Local/Temp/claude/s/922351809226/scratchpad/arbuild && dotnet run --project C:/Users/tslat/AppData/Local/Temp/claude/s/922351809226/scratchpad/rec2/rec2.csproj`
  Pass = last line `ALL PASS`.

## Review Focus

1. **Text that isn't plain ASCII on LF lines** (tabs, CRLF, non-ASCII letters, a 2,000-character line): what is saved is exactly the file's text, and compiler offsets land on the right characters in the editor. Today `MetadataTemplates.Str` drops tabs. Test in Task 2.
2. **The editor is opened between planning and Apply** (the item showed Ready, then the developer opens the class): Apply re-checks and refuses with "close it first" instead of saving under an open editor. Test in Task 4 (`IsOpenIn` re-used at apply time); manual check in Task 9.
3. **Wildcard imports** (`import ZZ_PKG:*;`, `import ZZ_PKG:Sub:*;`) of a package that only a pending change creates, or that nothing creates: Waiting and problem respectively, exactly like a single-class import. Test in Task 3.
4. **A class in a subpackage, project insert:** the class's own subpackage, its parent and the root all go into the project, and packages already there aren't added again. Test in Task 6.
5. **A cycle where one member also waits on something outside the cycle** (A ⇄ B, and B imports a pending-new C): the cycle is not Ready until C is applied, then it is. Test in Task 7.

---

### Task 1: Extend the live debug command (probes the later tasks rely on)

The developer runs this in App Designer; nothing later blocks on it except the choice in Task 8 Step 1, but no task is called done until its probe passes.

**Files:**
- Modify: `AppRefiner/Commands/BuiltIn/DebugMetadataPeopleCodeCommand.cs`

**Interfaces:**
- Produces: a report the developer pastes back, with lines prefixed `PROBE <name>: OK|ERR ...`.

- [ ] **Step 1: Add probes after the existing stage 5 (each its own `ExecPeopleCode` run, `CommitOnOk | PatchMode`, cleanup in the final stage):**
  - `stub`: in package `ZZ_ARPC`, create empty class `CycA` and `CycB`; save `CycB` stub = `import ZZ_ARPC:CycA; class CycB  method Get() Returns ZZ_ARPC:CycA; method Count() Returns integer; end-class; method Get end-method; method Count end-method;` (value-returning methods with empty bodies). Expect OK.
  - `cycle`: save `CycA` full (`import ZZ_ARPC:CycB; class CycA method Run() Returns integer; end-class; method Run Local ZZ_ARPC:CycB &b = create ZZ_ARPC:CycB(); Return &b.Count(); end-method;`), then `CycB` full (bodies that call `create ZZ_ARPC:CycA().Run()`). Expect OK, OK.
  - `onerun`: in ONE run, create class `OneA`, save `OneA` with a method `X`, then save `OneB` calling `create ZZ_ARPC:OneA().X()`. Report OK/ERR (ERR is an acceptable answer: it decides Task 8).
  - `subpkg`: create `ZZ_ARPC:Sub:Deep`, save its program (key 104 ZZ_ARPC, 105 Sub, 107 Deep, 12 OnExecute). Expect OK.
  - `record`: save then delete a new program on an existing delivered record's field event that has no program (find one with a `SELECT` against `PSRECFIELD` left-joined to `PSPCMPROG`; key 1 RECORD, 2 FIELD, 12 event). Expect OK, OK.
  - `component`: same for a component-level event on an existing component with no such program (key 10 COMPONENT, 39 MARKET, 12 event). Expect OK, OK.
  - `page`: same for `Activate` on an existing page with no page PeopleCode (key 9 PAGE, 12 Activate). Expect OK, OK.
  - Cleanup removes everything created (`PcLeft` reports nothing left).
- [ ] **Step 2:** Build (`dotnet build .../AppRefiner.csproj -c Debug`), confirm the generated program compiles offline with PcRun `--norun --nodump` (dump it with the harness `dumppc` arg).
- [ ] **Step 3:** Ask the developer to rebuild, restart App Designer, run `Debug: Metadata - PeopleCode Save Test` and paste the report. Record the `onerun` answer in the spec's "Verified facts" section; any other ERR stops the matching task.
- [ ] **Step 4: Commit**
```bash
git add AppRefiner/Commands/BuiltIn/DebugMetadataPeopleCodeCommand.cs docs/superpowers/specs/2026-12-10-peoplecode-metadata-apply-design.md
git commit -m "Probe stub, cycle, one-run and per-kind PeopleCode saves in the debug command"
```

### Task 2: The program-save %Metadata function

**Files:**
- Create: `AppRefiner/CodeAssist/Managed/PeopleCodeSave.cs`
- Modify: `AppRefiner/Metadata/MetadataTemplates.cs` (add `StrExact`)
- Test: `scratchpad/rec2/PeopleCodeApplyTests.cs` (new), `scratchpad/rec2/Program.cs` (add `fails += PeopleCodeApplyTests.Run();` before the ALL PASS line)

**Interfaces:**
- Produces:
  - `public static string MetadataTemplates.StrExact(string value)`: like `Str` but keeps every character: `\n` → `Char(10)`, `\t` → `Char(9)`, other control chars → `Char(n)`; text is first normalised to LF (`\r\n` and `\r` → `\n`).
  - `public static class PeopleCodeSave`
    - `public static string SaveFunction(string functionName, ProgramKeys program, string label, string text)`: a PeopleCode `Function <name>() Returns string` that counts the program in `PSPCMPROG` (same WHERE as `ProgramDeletion.DeleteFunction`, including the `OBJECTID{n+1} = 0` guard), uses `CreateDefn()` + `ObjectID#i#`/`ObjectValue#i#` for every pair (0-based) when new, else `GetDefnToUpdate(create %metadata:Key(id, value, ...))`, then `UpdateProgram(StrExact(text), &msg, &st, &en)`, then `SaveNewDefn()`/`UpdateDefn()`. Returns `"OK: saved <label>"`, `"ERR: compile: <msg> [<st>,<en>]"`, or `"ERR: ..."` for anything else (try/catch like `DeleteFunction`). Requires `%metadata:PeopleCodeProgram` imported.
    - `public static string NormalisedText(string fileText)`: LF line endings; what is submitted and what offsets refer to.
    - `public sealed record CompileError(string Message, int Start, int End)` (1-based, into `NormalisedText`).
    - `public static CompileError? ParseCompileError(string runLog)`: finds the first `ERR: compile: ... [s,e]` in the log; null if none.

- [ ] **Step 1: Write the failing tests** in `PeopleCodeApplyTests.Run()`:
```csharp
var rec = new ProgramKeys(new[] { (PSCLASSID.RECORD, "ZZ_REC"), (PSCLASSID.FIELD, "ZZ_FLD"), (PSCLASSID.METHOD, "FieldChange") });
string fn = PeopleCodeSave.SaveFunction("ArSave1", rec, "ZZ_REC.ZZ_FLD.FieldChange", "If\tTrue Then\r\n   WinMessage(\"é\");\r\nEnd-If;");
Check(fn.Contains("&d.ObjectID#0# = 1;") && fn.Contains("&d.ObjectID#2# = 12;"), "save: new key pairs 0-based");
Check(fn.Contains("create %metadata:Key(1, \"ZZ_REC\", 2, \"ZZ_FLD\", 12, \"FieldChange\")"), "save: existing key");
Check(fn.Contains("OBJECTID4 = 0"), "save: shorter key guard");
Check(fn.Contains("Char(9)") && !fn.Contains("\r"), "save: tab kept, CR dropped");
Check(!System.Text.RegularExpressions.Regex.IsMatch(fn, @"\b(INSERT|UPDATE|DELETE)\b"), "save: SELECT only");
var sub = new ProgramKeys(new[] { (PSCLASSID.APPLICATION_PACKAGE, "ZZ_P"), (PSCLASSID.APPLICATION_PACKAGE1, "Sub"), (PSCLASSID.APPLICATION_CLASS, "C"), (PSCLASSID.METHOD, "OnExecute") });
Check(PeopleCodeSave.SaveFunction("ArSave2", sub, "ZZ_P:Sub:C", "class C end-class;").Contains("&d.ObjectID#1# = 105;"), "save: subpackage id 105");
Check(PeopleCodeSave.NormalisedText("a\r\nb\rc") == "a\nb\nc", "normalised text LF");
var err = PeopleCodeSave.ParseCompileError("1 save (expect OK): ERR: compile: Package ZZ_ARPC:Missing not found. (2,90) [8,22]\n");
Check(err is { Start: 8, End: 22 } && err.Message == "Package ZZ_ARPC:Missing not found. (2,90)", "compile error parsed");
Check(PeopleCodeSave.ParseCompileError("1 save (expect OK): OK: saved X\n") == null, "no compile error");
Check(MetadataTemplates.StrExact(new string('x', 450) + "\t\"q\"") .Contains("Char(9)"), "StrExact long + tab + quote");
```
(Use the exact enum member names `PSCLASSID` has for 105; check `Database/PSCLASSID` and adjust the test, not the meaning.)
- [ ] **Step 2:** Run the test command. Expected: build error (types don't exist).
- [ ] **Step 3:** Implement `StrExact` and `PeopleCodeSave` as specified.
- [ ] **Step 4:** Run the test command. Expected: `ALL PASS`.
- [ ] **Step 5: Commit**
```bash
git add AppRefiner/CodeAssist/Managed/PeopleCodeSave.cs AppRefiner/Metadata/MetadataTemplates.cs
git commit -m "Build %Metadata PeopleCode program saves with compile error reporting"
```

### Task 3: `PeopleCodeChanges`: plan an added or edited program

**Files:**
- Create: `AppRefiner/CodeAssist/Managed/PeopleCodeChanges.cs`
- Modify: `AppRefiner/CodeAssist/Managed/ManagedDefinitions.cs` (`ManagedPlan` fields; `ManagedDefinitions.For(session, change)`)
- Test: `scratchpad/rec2/PeopleCodeApplyTests.cs`

**Interfaces:**
- Consumes: `PeopleCodeSave.SaveFunction`, `PeopleCodeSave.NormalisedText` (Task 2); `AppClassChanges.Supports/Packages/ClassExists/ClassQualifyPath/PackageExists/PackageQualifyPath` and its Create plan (`new AppClassChanges(program).Plan(context)`); `ReferenceScanner.ScanPeopleCode` (`References` of kind `AppClass`, `WildcardPackages`).
- Produces:
  - On `ManagedPlan`: `public string? SecondProgram { get; set; }` (run after `Program` committed; null = one run), `public ProgramKeys? SavesProgram { get; set; }`, `public string? SubmittedText { get; set; }`, `public List<string> CycleWith { get; } = new()` (filled in Task 7).
  - `public sealed class PeopleCodeChanges : IManagedDefinition` with `public PeopleCodeChanges(ProgramKeys program)`, `Kind => "PeopleCode"`, `Owns => false`, `ItemFor => null` (project insert is Task 6), `public static bool Supports(ProgramKeys program)` (root isn't `AEAPPLICATIONID`, 1–7 pairs), `Plan(ManagedContext)`.
  - `public static string ClassPath(string qualifiedClass)` → `app_packages/PKG/SUB/Class.pcode` (the sync path for `PKG:SUB:Class`).
  - `ManagedDefinitions.For(session, change)`: Added or Modified `.pcode` that isn't a reference and `PeopleCodeChanges.Supports(program)` → `new PeopleCodeChanges(program)`; Deleted → unchanged (`AppClassChanges` / `ProgramDeletion`).

`Plan` behaviour (Create = file added, Update = edited):
- Name = `program.Display`; `PatchMode = true`; `SavesProgram = program`; `SubmittedText = NormalisedText(context.Proposed)`.
- New class (app class whose class doesn't exist): `Program` = the `AppClassChanges` create program (its `Operations` copied first), `SecondProgram` = the save. Otherwise `Program` = the save, `SecondProgram` = null.
- Operations gets `"Save the PeopleCode <Display> (compiled; if it doesn't compile it goes into the editor instead)"`.
- For each `AppClass` reference (and each wildcard package) the proposed text has that the baseline text didn't, plus every one that names a class with a pending change:
  - class (or package) not in the database and `context.IsChanged(ClassPath(...))` (for a package: `context.ListFiles("app_packages/PKG[/SUB]")` has a changed `.pcode`) → `Waiting.Add(new ManagedDependency("application class", name, $"Apply {name} first.", path))`;
  - not in the database and nothing pending → `Problems.Add($"Refers to {name}, which doesn't exist and isn't among the changes. PeopleCode doesn't compile with a missing class.")`;
  - in the database and `context.IsChanged(path)` → the same Waiting (`$"Apply the change to {name} first: this code may use what it adds."`).
  - Skip the program's own class.
- Missing record/page/component containers: not here (the review keeps `MissingContainer`; Task 4).

- [ ] **Step 1: Write failing tests** with a `FakeDb` holding `ZZ_HAS` / `ZZ_HAS:Foo` (copy the tables from `AppClassTests`) and a `files` map like `RestTests`:
  - edit of `app_packages/ZZ_HAS/Foo.pcode` (baseline exists, class exists): `CanApply`, `SecondProgram == null`, `Program` contains `UpdateProgram`.
  - new `app_packages/ZZ_NEW/Bar.pcode`: `Program` contains `ApEnsurePackage`, `SecondProgram` contains `SaveNewDefn`.
  - `Foo` importing `ZZ_HAS:Missing` with no such file → 1 problem naming `ZZ_HAS:Missing`.
  - `Foo` importing `ZZ_NEW:Bar` with `app_packages/ZZ_NEW/Bar.pcode` changed → 1 Waiting with `SatisfiedBy == "app_packages/ZZ_NEW/Bar.pcode"`.
  - `Foo` with `import ZZ_NEW:*;` and that folder holding a changed `.pcode` → Waiting; with no files → problem.
  - `Foo` importing existing `ZZ_HAS:Sub:Only` while `app_packages/ZZ_HAS/Sub/Only.pcode` is changed → Waiting whose message starts "Apply the change to".
  - record program `records/ZZ_REC/ZZ_FLD/FieldChange.pcode`: `ManagedDefinitions.For` gives `PeopleCodeChanges` (use the record path layout `ProgramPaths` expects; build `ChangedFile` via the public ctor), App Engine path → `For` returns null.
- [ ] **Step 2:** Run. Expected: build errors.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run. Expected: `ALL PASS` (the existing AppClassTests still pass: the delete path is untouched).
- [ ] **Step 5: Commit** `git commit -am "Plan PeopleCode changes as %Metadata saves"` (add the new file first).

### Task 4: Review readiness

**Files:**
- Modify: `AppRefiner/CodeAssist/ReviewItems.cs` (`ReviewPlanner.Plan`, `PlanOne`)
- Create: `AppRefiner/CodeAssist/OpenEditors.cs`
- Test: `scratchpad/rec2/PeopleCodeApplyTests.cs`

**Interfaces:**
- Consumes: `PeopleCodeChanges` (Task 3); `AppDesignerProcess.GetOpenDefinitions(false, out string? failure)`; `LiveProject.OpenDefinition.Keys` (`LiveProjectKey.ClassId/Value`).
- Produces: `public static class OpenEditors { public static bool IsOpenIn(ProgramKeys program, IEnumerable<LiveProject.OpenDefinition> open); }`: true when some open definition's non-blank key values are a case-insensitive prefix of the program's values (so an open record, component, class, package or the exact program all count); for app classes the trailing `OnExecute` is ignored.

`PlanOne` for an added/edited, non-reference, non-App-Engine program, after the too-long-name check and `MissingContainer` (unchanged: a missing record/page/component still Waits, a missing *class* is now `PeopleCodeChanges`' job):
- `item.Managed = ManagedDefinitions.Plan(...)`; `SetManagedReadiness(item, plan)`; then `CheckCode` warnings as today but drop the "It can go in now" wording for classes (classes are now planned; other kinds keep the warning).
- If `OpenEditors.IsOpenIn(program, open)`: `Readiness = Waiting`, `Reason = $"{program.Display} is open in App Designer. Close it there (save or discard your edits first), then check again."`. Not added to `Managed.Waiting`.
- `open` is read once per `ReviewPlanner.Plan` call; if it fails (null), Ready items stay Ready (Apply re-checks, Task 5).
- Remove the "New program: it opens as an empty event..." note; a new program is now saved.
- Review window: re-plan on `Activated` when any pending item is Waiting because it's open (keep the existing `busy` guard).

- [ ] **Step 1: Failing tests** for `IsOpenIn`: record open (keys RECORD=ZZ_REC) vs program ZZ_REC.ZZ_FLD.FieldChange → true; other record → false; class open without OnExecute → true; package ZZ_HAS open vs class ZZ_HAS:Foo → true; component ZZ_C.GBL vs program ZZ_C.GBL.PreBuild → true; lowercase values match.
- [ ] **Step 2:** Run → fail. **Step 3:** Implement `OpenEditors` and the `PlanOne` / window changes. **Step 4:** Run → `ALL PASS`.
- [ ] **Step 5: Commit** `git commit -m "Wait on open editors; PeopleCode items planned as %Metadata saves"`.

### Task 5: Apply, and the editor fallback

**Files:**
- Modify: `AppRefiner/CodeAssist/Managed/ManagedApplier.cs`
- Modify: `AppRefiner/CodeAssist/EditorApplier.cs` (add `SelectCompileError`)
- Modify: `AppRefiner/Dialogs/CodeAssistReviewWindow.cs` (`ApplyManagedAsync`; factor the "record an editor apply" block out of `ApplyAsync`)
- Test: `scratchpad/rec2/PeopleCodeApplyTests.cs`

**Interfaces:**
- Consumes: `ManagedPlan.SecondProgram/SavesProgram/SubmittedText`, `PeopleCodeSave.ParseCompileError`, `OpenEditors.IsOpenIn`.
- Produces:
  - `ManagedApplyResult` gains `public PeopleCodeSave.CompileError? Compile { get; init; }`.
  - `public static (int Line, int Column) EditorApplier.LineColumn(string normalisedText, int oneBasedOffset)` (0-based line and column).
  - `public static void EditorApplier.SelectCompileError(ScintillaEditor editor, string normalisedText, PeopleCodeSave.CompileError error)`: maps start/end through `LineColumn` and `ScintillaManager.GetLineStartIndex` + column, then `ScintillaManager.SetSelection`, scrolls to it.
  - Window: `private async Task<string?> RecordEditorApplyAsync(ReviewItem item, ApplyResult result, ReviewState state)` (the state mark + stamp + `AppliedChangeHandler` block, unchanged behaviour).

Behaviour:
- `ManagedApplier.ApplyAsync`: when `plan.SavesProgram != null`, re-check `OpenEditors.IsOpenIn` first (refuse: "close it in App Designer first"). Run `Program`; if it committed and `SecondProgram != null`, run `SecondProgram` (same flags, same lock). Log both. If the save run's log has a compile error → `ManagedApplyResult(false, $"{Display} doesn't compile: {msg}. It's in the editor to fix.", log) { Compile = err }` (the class-create run, if any, stays committed). Otherwise as today (success → project insert, open target, `MarkDoneAsync`).
- Window `ApplyManagedAsync`: a result with `Compile != null` → `EditorApplier.ApplyAsync(session, item, Confirm)`, then `SelectCompileError`, then `RecordEditorApplyAsync`; the item becomes Applied; the message shows the compiler text. It does not stop the batch (Task 7 skips only dependants). Other failures keep today's stop.
- Confirmation text: "Apply these N changes to the database now?" and, for PeopleCode, list each program; drop "definition" from the singular/plural wording.

- [ ] **Step 1: Failing tests:** `LineColumn("ab\ncd", 1) == (0,0)`, `(…, 4) == (1,0)`, `(…, 5) == (1,1)`; offset past the end clamps to the last character.
- [ ] **Step 2:** Run → fail. **Step 3:** Implement. **Step 4:** Run → `ALL PASS`, and build the whole solution clean (`dotnet build "App Refiner.sln" -c Debug`).
- [ ] **Step 5: Commit** `git commit -am "Save PeopleCode through %Metadata on Apply; compile failures go to the editor"`.

### Task 6: Project insert with the package chain

**Files:**
- Modify: `AppRefiner/LiveProject/AppPackagePathCompleter.cs` (expose the chain)
- Modify: `AppRefiner/CodeAssist/Managed/ManagedApplier.cs` (insert after a create)
- Test: `scratchpad/rec2/PeopleCodeApplyTests.cs`

**Interfaces:**
- Consumes: `AppPackagePathCompleter.PackageKeys` (now public), `AppDesignerProcess.GetLiveProjectState(out failure)`, `RestoreProjectItemAsync(objectType, keys)`, `ProgramPaths(session.Root).ItemFor(path)`.
- Produces: `public static List<(string Path, IReadOnlyList<LiveProjectKey> Keys)> AppPackagePathCompleter.MissingPackagesFor(LiveProjectState snap, IReadOnlyList<string> packages)`: root first, each level whose `PackageKeys` no type-57 item in `snap` has (`HasKeys`); `FindMissingPackages` re-uses it.

Behaviour: after a successful Apply whose action is Create (new program or new class): insert `ProgramPaths.ItemFor(path)` (type 58 for a class), then for an app class every entry of `MissingPackagesFor(snapshot, packages)` with type 57, root first, stopping at the first failure. Notes: "Added to the project with its packages (save the project in App Designer)." or which insert failed. No project open → one note, not an error.

- [ ] **Step 1: Failing tests:** snapshot with root `ZZ_P` present, class `ZZ_P:Sub:Sub2:C` → missing `ZZ_P:Sub`, `ZZ_P:Sub:Sub2` in that order with qualify paths `ZZ_P` and `ZZ_P:Sub` (as `PackageKeys` builds them); snapshot with all three → empty; empty snapshot → three, root first. (Build `LiveProjectState`/`LiveProjectItem` with their public constructors or `init` setters.)
- [ ] **Step 2:** Run → fail. **Step 3:** Implement. **Step 4:** Run → `ALL PASS`.
- [ ] **Step 5:** Live check folds into Task 9 (the subpackage qualify path in project keys is only live-confirmed for a root package; if App Designer refuses the subpackage insert, log the collateral and fix `PackageKeys`).
- [ ] **Step 6: Commit** `git commit -am "Add a new class's packages to the project with it"`.

### Task 7: Apply in rounds, and cycles become Ready together

**Files:**
- Create: `AppRefiner/CodeAssist/ApplyOrder.cs`
- Modify: `AppRefiner/CodeAssist/ReviewItems.cs` (cycle pass at the end of `ReviewPlanner.Plan`)
- Modify: `AppRefiner/Dialogs/CodeAssistReviewWindow.cs` (`ApplyAsync` / `ApplyManagedAsync` loop)
- Test: `scratchpad/rec2/PeopleCodeApplyTests.cs`

**Interfaces:**
- Produces:
  - `public static List<List<string>> ApplyOrder.Cycles(IReadOnlyList<ReviewItem> items)`: strongly connected groups (size ≥ 2) of pending items whose `Managed.Waiting` edges (`SatisfiedBy`) point at each other, each group sorted by path.
  - `public static void ApplyOrder.MarkCycles(IReadOnlyList<ReviewItem> items)`: for each group where every member's other Waiting (outside the group) is empty and nothing else stops it: drop the in-group Waiting from each member's `Managed.Waiting`, fill `Managed.CycleWith` with the other members' paths, set Ready, `Notes.Add("Applied together with X, Y (they import each other): one is saved as a stub first.")`.
  - `public static IReadOnlyList<ReviewItem> ApplyOrder.NextRound(IReadOnlyList<ReviewItem> items, ISet<string> scope, ISet<string> failed)`: pending `CanApply` items in `scope` whose Waiting isn't satisfied by a path in `failed`; a cycle's members come together.
  - `public static IReadOnlyList<ReviewItem> ApplyOrder.WillFollow(IReadOnlyList<ReviewItem> items, ISet<string> scope)`: Waiting items in scope whose every `SatisfiedBy` is in scope (for the confirmation's "will follow" list).

Window behaviour: scope = the selection, or for Apply All Ready all pending items that are Ready or in `WillFollow`. One confirmation lists Ready-now and will-follow. Loop: `NextRound` → apply each (managed path; a cycle group goes to Task 8's applier) → `LoadAsync` → repeat until a round is empty. A failure adds to `failed`; a compile failure counts as failed for dependants only. Non-managed items in scope (SQL/HTML text definitions) go through `EditorApplier` after the loop, as today.

- [ ] **Step 1: Failing tests** with hand-built `ReviewItem`s (`ChangedFile` + `Managed` plans with Waiting/`SatisfiedBy`): A⇄B → one cycle, both Ready after `MarkCycles`; A⇄B with B waiting on pending-new C → not Ready, `NextRound` returns C only; after C is applied (remove its Waiting edge) → A and B; chain A waits on B, B waits on C → `NextRound` gives C, then (after C's edge is removed) B, then A; failed C → A and B never returned.
- [ ] **Step 2:** Run → fail. **Step 3:** Implement. **Step 4:** Run → `ALL PASS`.
- [ ] **Step 5: Commit** `git commit -am "Apply in dependency rounds; import cycles become Ready together"`.

### Task 8: Stub and cycle apply

**Files:**
- Create: `AppRefiner/CodeAssist/Managed/ClassStub.cs`
- Create: `AppRefiner/CodeAssist/Managed/CycleApplier.cs`
- Test: `scratchpad/rec2/PeopleCodeApplyTests.cs`

**Interfaces:**
- Consumes: `PeopleCodeSave.SaveFunction`, `ProgramDeletion.DeleteFunction`, the self-hosted parser (`AppClassNode.Methods`, `MethodNode.Implementation.BodyStartToken/BodyEndToken`, `PropertyNode.Getter/Setter` bodies), `ManagedApplier`'s run/log helpers (extract a shared `RunAsync(session, proxy, program, label)` if needed).
- Produces:
  - `public static string? ClassStub.Build(string classText)`: the text with every method, get and set body emptied (everything between the body's start and end tokens removed; headers, `end-method`/`end-get`/`end-set`, imports and the declaration section kept). Null if the parser reports errors.
  - `public static async Task<ManagedApplyResult> CycleApplier.ApplyAsync(CodeAssistSession session, IReadOnlyList<ReviewItem> cycle)`.

Order (spec "Cycles"): create every new class empty (its `Program`), stub all members but the one with the fewest uses of the others' members (tie-break: path order), save that one in full, then the rest in full. Each member then settles as in `ManagedApplier` (project insert, `MarkDoneAsync`).

- [ ] **Step 1: Decide one run vs. separate runs from Task 1's `onerun` probe.** OK → build the whole cycle as one program (no restore needed: a failure rolls everything back, then the failing member goes to the editor). ERR → separate runs, and on failure restore every stubbed member: an existing class gets its pre-Apply database text saved back (`ReviewResolver.DatabaseFile`, which equals the baseline after the stale check), a new class gets its program deleted (`ProgramDeletion.DeleteFunction`, `missingIsOk: true`) leaving the empty class. A stub that doesn't compile: that member goes to the editor, the rest of the cycle isn't attempted.
- [ ] **Step 2: Failing tests** for `ClassStub.Build`: a class with two methods (one `Returns integer` with a body), a property with get/set → result parses with 0 errors, contains every method header and `end-method`, contains no statement from the bodies; text with a parse error → null. For the cycle program text (one-run variant or per-run list): stub save precedes the full save of the chosen class, which precedes the other full saves.
- [ ] **Step 3:** Run → fail. **Step 4:** Implement; hook `CycleApplier` into Task 7's loop for items with `Managed.CycleWith.Count > 0`. **Step 5:** Run → `ALL PASS`.
- [ ] **Step 6: Commit** `git commit -am "Apply classes that import each other with a stub"`.

### Task 9: Live run in App Designer

**Files:** none (fixes found here go to the owning task's files).

- [ ] **Step 1:** Build, ask the developer to restart App Designer and open a scratch project, then run a session where the agent writes: new `ZZ_ARPC:Sub:A` importing new `ZZ_ARPC:Sub:B` and B importing A (cycle); an edit to an existing record field program; a class with a deliberate syntax error; a class importing a non-existent class.
- [ ] **Step 2:** Expected, in one Apply All Ready: the missing-import class is a problem (not applied); the cycle applies (A, B saved; report says which was stubbed); the record program saves and settles Done; the syntax-error class goes into the editor with the error selected and the message in the review window; the project gains A, B, `ZZ_ARPC:Sub` and `ZZ_ARPC`. Then open the record program in App Designer and check the item shows Waiting until it's closed.
- [ ] **Step 3:** Clean up the test definitions through the review window (agent deletes the files, Apply).

---

## Self-review notes

- Spec coverage: Apply (Tasks 3, 5), two-run new class (3, 5), project + package chain (6), editor fallback with selection (5), open-editor Waiting (4, 5), missing/pending class rules (3), pending-edit Waiting (3), cycles (7, 8), rounds and one confirmation (7), App Engine stays Manual (Global Constraints, 3), stale-baseline check (kept in `ManagedApplier`, Task 5), live verification of component/page/subpackage (1, 9).
- Names used across tasks: `PeopleCodeSave.{SaveFunction, NormalisedText, ParseCompileError, CompileError}`, `ManagedPlan.{SecondProgram, SavesProgram, SubmittedText, CycleWith}`, `PeopleCodeChanges.{Supports, ClassPath}`, `OpenEditors.IsOpenIn`, `EditorApplier.{LineColumn, SelectCompileError}`, `AppPackagePathCompleter.MissingPackagesFor`, `ApplyOrder.{Cycles, MarkCycles, NextRound, WillFollow}`, `ClassStub.Build`, `CycleApplier.ApplyAsync`.
