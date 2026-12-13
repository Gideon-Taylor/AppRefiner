# Review: Apply Only What's Submitted, Readable Names, Short Details, Session History — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** In the review window, only files the agent has submitted can be applied. A failed Apply goes
back to the agent once, then to the developer. The list shows readable names grouped by type. The
details pane leads with one headline. Changes applied in this session stay visible with their diffs.

**Architecture:** The new state lives in two places in the session folder:

- **`TicketStore` (`.apprefiner/tickets.json`)** gains a content hash per submitted file, where each
  ticket came from, a `Returned` outcome, and per-file reporting.
- **A new `SessionLedger` (`.apprefiner/session.json`)** holds the session's lifecycle, the agent's
  progress notes, failure counts, developer holds, and the settled history.

The other pieces:

- **`ReviewPlanner`** stamps each `ReviewItem` with a submission state, and `ReviewItem.CanApply`
  requires a submitted or held file.
- **Apply failures** are classified, and pure functions route them.
- **The connector and the MCP tools** expose `report_progress` and a hand-off to the developer, and
  report returned files.
- **The review window** builds its list, details and history from pure helpers (`ReviewNaming`,
  `ReviewHeadline`), which the harness tests.

**Tech Stack:** C# / .NET 8 WinForms (`AppRefiner`), LibGit2Sharp (session repository), DiffPlex,
System.Text.Json, the MCP server (`AppRefiner.Mcp`). Tests run in `AppRefiner.ApplyHarness`, a console
harness of PASS/FAIL lines.

**Spec:** `docs/superpowers/specs/2026-12-13-review-submit-gating-design.md`. Read it before any task:
the plan argues from it. Mockups: claude.ai artifact `14b1dc4e-5719-4070-862b-94d46be10ee5` (artboard A
and the Details artboard).

## Global Constraints

- **AppRefiner never writes to the database directly.** Use SELECTs only. Changes go through
  `%Metadata` or App Designer's editor.
- **Never call `MessageBox.Show`.** Use `MessageBoxDialog`, owned by App Designer (see CLAUDE.md).
- **Log with AppRefiner's `Debug.Log` / `Debug.LogException`,** never `System.Diagnostics.Debug`.
- **Work on the UI thread through `Invoke`/`BeginInvoke`.** Stores that connector threads and the UI
  both touch take a lock, as `TicketStore` does.
- **The agent's wording lives in three places:** `AppRefiner/ProjectSync/SyncGuide.cs`, the tool
  descriptions in `AppRefiner.Mcp/ConnectorTools.cs`, and the result JSON in
  `AppRefiner/CodeAssist/Connector/ConnectorTools.cs`. A behaviour change updates all three in the
  same task, and `GuideTests` keeps checking them.
- **The new session state survives closing the window and crashes.** It's written to `.apprefiner/`
  on every change, as `TicketStore.SaveLocked` does.
- **Old `tickets.json` files must still load.** New fields are optional and take safe defaults: no
  hash means not submitted, and a missing origin means `Agent`.
- **Tests go in `AppRefiner.ApplyHarness`.** Each task adds a `static class XxxTests { public static int Run() }`
  file in the style of `TempFileTests.cs` and registers it in `Program.cs` next to the other
  `fails += ….Run();` lines.
- **How to verify:**
  - `dotnet build AppRefiner/AppRefiner.csproj` and `dotnet build AppRefiner.Mcp/AppRefiner.Mcp.csproj`
    finish with 0 errors;
  - `dotnet run --project AppRefiner.ApplyHarness` prints no `FAIL` beyond the 5 baseline failures,
    which predate this work and are listed by name in the SDD ledger;
  - `dotnet test PeopleCodeParser.SelfHosted.Tests` passes 959 at the start (parser untouched).
- **Commits:** one per task, on the worktree branch, with a message saying what changed and why. Don't
  push.
- **Wording shown to the developer** comes from the spec (§7.3 and §7.4): "Agent working…",
  "Sent back to the agent", "You're fixing this", "Treat as Submitted", "Fix It Myself", "Show applied",
  "Copy list", "Full plan", "Continue this session", "Start fresh".

## Review Focus

These are the failure modes most likely to bite, each pinned by a test in the task that owns the code:

1. **The agent rewrites a submitted file with identical bytes** (for example, an editor save with no
   change). It must stay Submitted, because the hash matches. Pinned in Task 3,
   `SubmitGateTests` "same bytes rewritten stay submitted".
2. **The agent is still writing a file (busy) when review plans.** It must read as Agent working…, not
   Submitted, and planning must not throw. Pinned in Task 3, "busy file is not submitted".
3. **A ticket from before this change has no hash.** It must load, and the file must read as not
   submitted. Pinned in Task 1, "old tickets.json loads, no hash → not submitted".
4. **Apply All Ready while some waiting items are unsubmitted.** Unsubmitted items must not be applied,
   and the confirmation must not list them as "will follow". Pinned in Task 3, "WillFollow excludes
   unsubmitted".
5. **A file is settled, then the agent changes and resubmits it.** History keeps its first "before" and
   shows the file once. Pinned in Task 7, "resettle keeps first before".

---

## Phase 1: State and gating (no UI)

### Task 1: Ticket hashes, origin, Returned outcome, per-file reporting

**Files:**
- Modify: `AppRefiner/CodeAssist/Tickets.cs`
- Modify: `AppRefiner/CodeAssist/Connector/ConnectorTools.cs` (the `Tickets.Create` call in
  `SubmitChangesAsync` ~line 350, and `TicketJson`)
- Create: `AppRefiner.ApplyHarness/TicketStoreTests.cs`, and register it in `AppRefiner.ApplyHarness/Program.cs`

**Interfaces:**
- Produces:
  - `enum TicketOrigin { Agent = 0, Import, Developer }`.
  - `Ticket.Origin : TicketOrigin`.
  - `TicketFile.Sha256 : string?`, the content hash at submit; null for old tickets.
  - `TicketFile.Reported : bool`, whether this file's outcome has been reported on its own.
  - `TicketOutcome.Returned`, added after `Superseded`.
  - `Ticket TicketStore.Create(string summary, IReadOnlyList<(string Path, string Sha256)> files, TicketOrigin origin = TicketOrigin.Agent)`.
    It replaces `Create(string, IReadOnlyList<string>)`. Superseding works as today.
  - `(Ticket Ticket, TicketFile File)? TicketStore.LatestFor(string path)`: the newest ticket entry for
    the path, open or closed, settled or not.
  - `List<(int TicketId, TicketFile File)> TicketStore.TakeReturnedUnreported()`: files with outcome
    `Returned` and `Reported == false`. It marks them reported and saves.
  - `TicketStore.Settle(path, TicketOutcome.Returned, detail)` reuses `Settle`. A returned file counts
    as settled when closing a ticket.
- Hash function: `ReviewState.HashOf(root, relativePath)`. It returns `"deleted"` for a missing file
  and throws `AgentFileBusyException` while the file is being written.

**Plan-review amendments (binding; where they differ from the text above, they win):**

- **Existing harness call sites.** `ReBaselineTests.cs:152` and `:166` call `Tickets.Create("…", new[] { path })`. Update them to the new signature.
- **Non-agent tickets are never reported.** `Create` sets `Reported = true` on a ticket, and on each file, when the origin isn't `Agent`. That keeps "Imported from…" and "Treated as submitted…" tickets out of `ticketsClosed`, `returnedFiles` and `list_tickets`.
- **A return reaches the agent straight away and only once.**
  - `Settle(path, Returned, …)` completes the ticket's waiter even while the ticket stays open, so a waiting `submit_changes` wakes. Add `bool Ticket.AnyReturned` (JsonIgnore) and make `IsAnswered` include it.
  - `MarkReported(id)` and `TakeClosedUnreported()` also set `File.Reported = true` on that ticket's returned files.
  - Add `void TicketStore.MarkFilesReported(int id)`, which sets `Reported` on the ticket's returned files.
- Tests to add:
  - "non-agent ticket not reported";
  - "returned wakes the waiter": `WaitAsync` with a 5 s timeout returns within 1 s after `Settle(Returned)` on one file of a two-file ticket;
  - "closing marks returned files reported": after `TakeClosedUnreported`, `TakeReturnedUnreported` is empty.

- [ ] **Step 1: Write the failing tests in `TicketStoreTests.Run()`.** Each uses a temp root (as
  `E2eFixBTests` does) and deletes it in `finally`:
  - "create stores hash and origin": `Create("s", [("a.pcode","h1")], TicketOrigin.Import)`, then
    `LatestFor("a.pcode")` has `File.Sha256 == "h1"` and `Ticket.Origin == Import`.
  - "resubmit supersedes": create `a` with h1, then create `a` with h2. The first entry's outcome is
    `Superseded`, `LatestFor` returns h2, and `OpenFor("a")` is the second ticket.
  - "returned reported per file while ticket open": a ticket with `a` and `b`; `Settle("a", Returned, "err")`.
    The ticket is still open, `TakeReturnedUnreported()` returns one entry with path `a` and detail
    `err`, and a second call returns none.
  - "returned counts toward closing": settle `a` Returned and `b` Accepted, and the ticket closes.
  - "old tickets.json loads, no hash → not submitted": write the JSON a current build writes (a ticket
    with files `{ "Path": "a.pcode" }`, with no Sha256 or Origin), construct `TicketStore`, and
    `LatestFor("a.pcode")!.Value.File.Sha256 == null` and `Origin == Agent`.
- [ ] **Step 2: Run `dotnet run --project AppRefiner.ApplyHarness`.** Expect a compile failure on
  the missing members.
- [ ] **Step 3: Implement the members above.** Then update `SubmitChangesAsync` to pass
  `(path, ReviewState.HashOf(session.Root, path))` for each path, with origin Agent. `TicketJson`
  writes each file's outcome as today, plus `"returned"` for the new outcome.
- [ ] **Step 4: Run the harness.** All `TicketStoreTests` lines PASS and no other test FAILs.
- [ ] **Step 5: Commit.** "Tickets record each submitted file's hash and origin, and a Returned
  outcome reported per file".

### Task 2: SessionLedger and repository reads

**Files:**
- Create: `AppRefiner/CodeAssist/SessionLedger.cs`
- Modify: `AppRefiner/CodeAssist/SessionRepository.cs` (add two reads)
- Modify: `AppRefiner/CodeAssist/CodeAssistSession.cs` (add a `Ledger` property, created in the
  constructor next to `Tickets`)
- Create: `AppRefiner.ApplyHarness/SessionLedgerTests.cs`, and register it

**Interfaces:**
- Produces (`AppRefiner.CodeAssist`):
  - `sealed class SessionLedger`. It's thread-safe (one lock), stored at
    `SyncPaths.MetaDir + "/session.json"`, and saved on every change. Its constructor is
    `SessionLedger(string root)`.
  - Lifecycle:
    - `string? StartCommit`
    - `DateTime? StartedUtc`
    - `bool IsActive` (StartCommit set and not ended)
    - `void Begin(string startCommit)`: clears everything and starts a session
    - `void End()`: clears everything and marks it ended
  - Progress:
    - `void SetProgress(IEnumerable<string> paths, string note)`
    - `(string Note, DateTime AtUtc)? ProgressFor(string path)`
    - `void ClearProgress(string path)`
  - Failures:
    - `int FailureCount(string path)`
    - `int RecordFailure(string path)`, which returns the new count
    - `void ClearFailures(string path)`
  - Holds:
    - `sealed record Hold(string Reason, string? AgentText, DateTime SinceUtc, bool HandedOffByAgent)`
    - `void SetHold(string path, Hold hold)`
    - `Hold? HoldFor(string path)`
    - `Hold? ReleaseHold(string path)`
  - History:
    - `sealed record SettledEntry(string Path, string? BeforeCommit, string AfterCommit, TicketOutcome Outcome, DateTime AtUtc)`
    - `void RecordSettled(string path, string? beforeCommit, string afterCommit, TicketOutcome outcome)`.
      If an entry for the path exists, it keeps its `BeforeCommit` and updates `AfterCommit`,
      `Outcome` and `AtUtc`.
    - `IReadOnlyList<SettledEntry> History()`, ordered by first settle.
  - All path keys are case-insensitive and normalised to `/`, as `TicketStore.SamePath` does.
- Repository reads (`SessionRepository`):
  - `string? HeadSha()`: null if there's no commit yet.
  - `byte[]? ContentAt(string commitSha, string path)`: null if the path isn't in that commit.

**Plan-review amendments (binding; where they differ from the text above, they win):**

- **Don't add `HeadSha()`.** `SessionRepository` already has `BaselineId` (`SessionRepository.cs:37-45`). Use it everywhere the plan says `HeadSha()`, and add only `ContentAt`.
- **`SettledEntry` gains fields:** `SettledEntry(string Path, string? BeforeCommit, string AfterCommit, TicketOutcome Outcome, DateTime AtUtc, int? TicketId, IReadOnlyList<SettledEntry>? Earlier)`. `RecordSettled` gains an `int? ticketId` parameter.
  - When a path is settled again after it had become a change again (a resettle), the previous entry is pushed into `Earlier` (most recent first).
  - The new entry keeps the very first `BeforeCommit`, as before. That way the earlier applied history stays reachable (spec §7.5).
- **`FileChange SessionLedger.ChangeKind(SessionRepository repo, SettledEntry e)`** derives new, changed or deleted from `ContentAt(before)` and `ContentAt(after)` being null. Put it in `SessionLedger`.
- **`void Prune(IEnumerable<string> changedPaths)`** drops holds, failure counts and progress for paths that aren't changes any more. History is never pruned.
- **`event Action? Changed`** is raised (on any thread) after every save, like `TicketStore.Changed`.
- Tests to add: "earlier history kept on resettle", "prune drops hold/progress/failures but not history", "ChangeKind new/changed/deleted".

- [ ] **Step 1: Write failing tests in `SessionLedgerTests.Run()`:**
  - "begin/end lifecycle": `Begin("abc")` gives `IsActive` and `StartCommit == "abc"`. `End()` makes
    `IsActive` false and clears progress, history, holds and failures.
  - "survives reload": set progress, a hold, a failure and a settled entry, construct a new
    `SessionLedger(root)`, and all four read back.
  - "resettle keeps first before": `RecordSettled("a","c1","c2",Accepted)`, then
    `RecordSettled("a","c3","c4",AcceptedWithChanges)`. There's one entry, with `BeforeCommit == "c1"`,
    `AfterCommit == "c4"` and outcome AcceptedWithChanges.
  - "failure count": `RecordFailure` returns 1, then 2. `ClearFailures` makes `FailureCount` 0.
  - "repository reads": in a temp repo (`Ensure`, write a file, `CommitBaseline`), `HeadSha()` is
    non-null and `ContentAt(head, "x.txt")` equals the bytes. A path that isn't in the commit gives null.
- [ ] **Step 2: Run the harness.** Expect a compile failure.
- [ ] **Step 3: Implement.** Use System.Text.Json with `JsonStringEnumConverter`, as `TicketStore`
  does. A file that can't be read loads empty, with a `Debug.Log` line. `ContentAt` uses LibGit2Sharp
  `repo.Lookup<Commit>(sha)?[path]?.Target as Blob`.
- [ ] **Step 4: Run the harness.** It must PASS.
- [ ] **Step 5: Commit.** "SessionLedger: session lifecycle, progress notes, failure counts, developer
  holds and settled history".

### Task 3: Submission gating in review planning

**Files:**
- Create: `AppRefiner/CodeAssist/SubmissionGate.cs`
- Modify: `AppRefiner/CodeAssist/ReviewItems.cs` (`ReviewItem` members and `CanApply`; `ReviewPlanner.Plan`
  stamps each item)
- Modify: `AppRefiner/CodeAssist/ApplyOrder.cs` (`WillFollow` candidates)
- Create: `AppRefiner.ApplyHarness/SubmitGateTests.cs`, and register it

**Interfaces:**
- Consumes: from Task 1, `TicketStore.LatestFor` and `OpenFor`; from Task 2,
  `SessionLedger.HoldFor` and `ProgressFor`.
- Produces:
  - `enum Submission { NotSubmitted, Submitted, ChangedSinceSubmit, Returned, Held }`.
  - `static Submission SubmissionGate.Evaluate(CodeAssistSession session, string path)`. The rules:
    1. A hold → `Held`.
    2. An open ticket entry for the path (`OpenFor`) whose `Sha256` equals the current hash →
       `Submitted`. If the hash differs, or the entry has no hash → `ChangedSinceSubmit`.
    3. Otherwise the latest entry (`LatestFor`) has outcome `Returned` and its `Sha256` equals the
       current hash → `Returned`.
    4. Otherwise → `NotSubmitted`.
    5. A busy file (`AgentFileBusyException`) → `NotSubmitted`.
  - `ReviewItem.Submission : Submission` (default NotSubmitted).
  - `ReviewItem.ProgressNote : (string Note, DateTime AtUtc)?`.
  - `ReviewItem.ReturnedDetail : string?`.
  - `ReviewItem.Hold : SessionLedger.Hold?`.
  - `ReviewItem.CanApply` adds `&& (Submission is Submitted or Held)`.
  - `ReviewItem.StatusText` returns:
    - "Agent working…" for NotSubmitted or ChangedSinceSubmit;
    - "Agent working: {note}" when there's a progress note, cut to 40 characters with "…";
    - "Sent back" for Returned;
    - "You're fixing this" for Held;
    - otherwise today's text.
    - Applied and Done keep their text whatever the submission state.
  - `ReviewPlanner.Plan` sets these four members on every item after `PlanOne`, from
    `SubmissionGate.Evaluate`, `Ledger.ProgressFor`, the latest Returned detail and `Ledger.HoldFor`.
    `Readiness` itself is unchanged.
  - `ApplyOrder.WillFollow` only takes candidates whose `Submission is Submitted or Held`.

**Plan-review amendments (binding; where they differ from the text above, they win):**

- **Stale stamps (blocker).**
  - Add `static bool ReviewPlanner.Restamp(CodeAssistSession session, IReadOnlyList<ReviewItem> items)`. It re-evaluates the four stamped members with no database reads and returns true if any changed.
  - `CodeAssistReviewWindow.OnFolderChanged` runs it off the UI thread on every tick, then re-`Populate`s (keeping the selection) when it returns true.
  - Also hook `session.Ledger.Changed` and `session.Tickets.Changed` to the same restamp. Marshal with `BeginInvoke`, and skip it while `Blocked`; the next tick catches up.
- **Re-check at Apply (blocker).**
  - Inside `ManagedApplier.ApplyAsync` and `CycleApplier.ApplyAsync`, take `ResyncLock`. Inside `EditorApplier.ApplyAsync`, at the start.
  - Re-run `SubmissionGate.Evaluate` for each path. If it isn't `Submitted` or `Held`, return a failure: "{display}: the agent changed it after submitting it; it can be applied once the agent submits it again". For `ManagedApplyResult`, leave `Cause` at Environment.
  - Add a test: "edited after submit is refused at Apply". Call the gate check helper you extract, for example `SubmissionGate.RefuseUnlessSubmitted(session, path) -> string?`, since the appliers need App Designer.
- **Waiting on an unsubmitted file.**
  - Add `ReviewItem.WaitsOnUnsubmitted : string?`, the path of the first `Managed.Waiting[i].SatisfiedBy` that is planned but not Submitted or Held.
  - A cycle (`Managed.CycleWith`) with any member not Submitted or Held sets every member to `Readiness.Waiting`, with `Reason` "applied together with {name}, which the agent is still working on".
  - Add a test: "cycle with an unsubmitted member waits".
- **Planner stamping and the developer-only "Agent working" tests.** In `ReviewPlanner.Plan`, the stamping must not call `session.AppDesigner` for anything new.
- **Harness fallout.** These files plan or assert on items that go through `ApplyOrder` or `CanApply`, and need `Submission = Submitted` where they expect an item to apply: `ContainerWaitTests`, `DeclaredFunctionWaitTests`, `PeopleCodeApplyTests`, `E2eFixTests`, `ReBaselineTests`, `CrefTests`, `HtmlObjectTests` and `PortalFolderChangesTests`. The baseline FAIL list (5 named in the ledger) must not grow.
- **Don't prune the ledger in `ReviewPlanner.Plan`.** It's also called with subsets (`ConnectorTools.cs:272`, `ManagedApplier.cs:641`).

- [ ] **Step 1: Write failing tests in `SubmitGateTests.Run()`.** Each uses a temp root with a real
  `CodeAssistSession(root, "ZZ_G", null!)` and files written under it. Call `SubmissionGate.Evaluate`
  directly, without the planner:
  - "no ticket → NotSubmitted".
  - "submitted, same content → Submitted".
  - "same bytes rewritten stay submitted": rewrite the file with identical bytes → `Submitted`.
  - "edited after submit → ChangedSinceSubmit".
  - "returned, untouched → Returned; touched → NotSubmitted".
  - "held → Held", even with no ticket.
  - "busy file is not submitted": hold the file open with `FileShare.None` while calling, and the
    result is `NotSubmitted` with no exception.
  - "CanApply requires submission": build a `ReviewItem` (Category Code, Readiness Ready, Status
    Pending). It's false with Submission NotSubmitted, true with Submitted, and true with Held.
  - "WillFollow excludes unsubmitted": two managed items, where B waits on A and is NotSubmitted.
    `ApplyOrder.WillFollow(items, {A})` doesn't contain B. With B Submitted, it does.
    - If building `ManagedPlan` items is awkward, reuse the pattern in `ContainerWaitTests.cs`.
- [ ] **Step 2: Run the harness.** Expect a compile failure.
- [ ] **Step 3: Implement** `SubmissionGate`, the `ReviewItem` members, the planner stamping and the
  `WillFollow` filter.
- [ ] **Step 4: Run the harness.** PASS. Check that the existing tests still pass: their items had no
  tickets and are now unappliable. Fix any harness test that asserted `CanApply` on an unsubmitted item
  by giving it `Submission = Submitted`. Don't weaken the rule.
- [ ] **Step 5: Commit.** "Review applies only files the agent submitted: the ticket's hash must match
  the file".

**Phase 1 boundary:** run the build of `AppRefiner` and `AppRefiner.Mcp`, then the harness.

---

## Phase 2: Agent side and other entry points

### Task 4: Connector: submit gating, hand-off, report_progress, returned files

**Files:**
- Modify: `AppRefiner/CodeAssist/Connector/ConnectorProtocol.cs` (a `ReportProgress = "report_progress"`
  constant, added to `Tools`)
- Modify: `AppRefiner/CodeAssist/Connector/ConnectorDispatcher.cs` (the `IConnectorBackend` method,
  dispatch, and a `returnedFiles` list on every result)
- Modify: `AppRefiner/CodeAssist/Connector/ConnectorTools.cs` (`SubmitChangesAsync`, a new
  `ReportProgressAsync`, `ListTicketsAsync`)
- Modify: `AppRefiner.Mcp/ConnectorTools.cs` (a `report_progress` tool, a `developerFix` parameter on
  `submit_changes`, and descriptions)
- Modify: `AppRefiner/ProjectSync/SyncGuide.cs` (the tools list and the review section)
- Modify: `AppRefiner.ApplyHarness/GuideTests.cs` (assertions for the new wording)
- Create: `AppRefiner.ApplyHarness/ConnectorGateTests.cs`, and register it

**Interfaces:**
- Consumes: Tasks 1 to 3.
- Produces:
  - `IConnectorBackend.SubmitChangesAsync(CodeAssistSession session, IReadOnlyList<string> files, string summary, string? developerFix, CancellationToken cancellation)`.
    It gains `developerFix`.
  - `IConnectorBackend.ReportProgressAsync(CodeAssistSession session, IReadOnlyList<string> files, string note, CancellationToken cancellation)`.
  - `report_progress` stores `Ledger.SetProgress`. The note is trimmed and at most 200 characters;
    longer is refused with `ErrorInvalid`. Paths are made relative by `SessionPaths.Relative`. The
    result is `{ "recorded": n }`.
  - `submit_changes`:
    - **Held files:** a path held without `HandedOffByAgent` refuses the whole call:
      `submitted: false`, why "The developer is fixing <path> in App Designer. Don't edit it: you'll
      get their fix when they save."
    - **Progress notes:** each submitted path's note is cleared (`Ledger.ClearProgress`).
    - **With `developerFix` (a non-empty explanation, at most 1000 characters):** skip the
      `check_files` refusal and the definition-problem refusal. Create the ticket as usual (origin
      Agent, with hashes). For each file, `Ledger.SetHold(path, new Hold(developerFix, fileText, now, HandedOffByAgent: true))`.
      Return `submitted: true` and `handedToDeveloper: [paths]` without waiting for the answer.
    - **Wording when there are no `developerFix` errors:** the existing refusal gains this sentence:
      "If you can't tell how to fix it, submit it again with developerFix explaining what you tried:
      the developer fixes it in App Designer."
  - Every connector result carries `returnedFiles`: an array of
    `{ "ticket": id, "path": p, "error": detail }` from `Tickets.TakeReturnedUnreported()`, next to
    `ticketsClosed`. It's omitted when empty.

**Plan-review amendments (binding; where they differ from the text above, they win):**

- **Make the connector testable without App Designer.** Change `session.AppDesigner.DataManager` to `session.AppDesigner?.DataManager` at `ReviewItems.cs:162` (`ReviewPlanner.Plan`) and `ConnectorTools.cs:315`.
- **Session news on every result.** Extract the block at `ConnectorDispatcher.cs:108-116` into `internal static void ConnectorDispatcher.AttachSessionNews(CodeAssistSession session, JsonObject result)`.
  - It adds `changedByAppRefiner`, `ticketsClosed`, `ticketsDeferred`, then `returnedFiles` (`TakeReturnedUnreported`, called after `TakeClosedUnreported`).
  - Test "returnedFiles rides on the next call" through `AttachSessionNews`, not the pipe.
- **Submit waits on a short, injectable time.** `SubmitChangesAsync` waits for `ConnectorTools.SubmitWait`; make it an `internal static TimeSpan` property the test can set to 200 ms. Don't use a cancellation trick: `WaitAsync` lets `OperationCanceledException` escape.
- **`SubmitChangesAsync` treats any returned file as answered.** After the wait, it calls `Tickets.MarkFilesReported(ticket.Id)` for the returned files it reports in its own result.
- **`ListTicketsAsync`** marks returned files reported, like closed tickets.
- **Hash timing (spec: "hash the same bytes the planner reads").**
  1. Hash each path before `ReviewPlanner.Plan`.
  2. Re-hash right before `Tickets.Create`.
  3. A mismatch, or `AgentFileBusyException` at either point, returns `submitted: false` with why "{path} changed (or is still being written) while AppRefiner checked it; submit again when you're done writing it."
- **`developerFix` holds only the files that fail a check** (compile errors or definition problems). Files that pass are submitted normally. With `developerFix` and no failing file, it's ignored, and the result says so in a `note`.
- **Resubmitting a handed-off file.** A path whose hold has `HandedOffByAgent` and is resubmitted without `developerFix` releases the hold (ruling R2).
- **`KnownArgs`.** `ConnectorDispatcher.cs:44-58` rejects unknown arguments. Add `developerFix` to `submit_changes` and add a `report_progress` entry (`files`, `note`).
  - In `AppRefiner.Mcp/ConnectorTools.cs:25-30`, add `returnedFiles` to `ChangedNote`.
- **`ReportProgressAsync`** relies on `Ledger.Changed` (Task 2) for the window refresh. There's nothing extra to call.
- **GuideTests and the MCP descriptions.** The harness references only `AppRefiner`, so read `AppRefiner.Mcp/ConnectorTools.cs` as text, located through `HarnessPaths` from the repo root, for the `developerFix` description check. Don't add a project reference.

- [ ] **Step 1: Write failing tests in `ConnectorGateTests.Run()`.** Call
  `new ConnectorTools()` directly as `E2eFixBTests` does, with a temp root, `Repository.Ensure()` and a
  baseline commit. Then write a non-PeopleCode file (`.docs/x.md`) so the submit needs no database:
  - "report_progress records the note": `ReportProgressAsync(session, ["a.md"], "doing a")`, then
    `Ledger.ProgressFor("a.md")?.Note == "doing a"`.
  - "report_progress refuses a long note": 201 characters → `ConnectorRefusal` with kind invalid.
  - "submit clears progress and stores hash": `SubmitChangesAsync(..., developerFix: null, ...)` with
    a cancellation token cancelled after 200 ms, so it doesn't wait 60 s. Then
    `LatestFor` has a hash equal to `ReviewState.HashOf`, and `ProgressFor` is null.
  - "held by developer refuses submit": `Ledger.SetHold("a.md", new Hold("x", null, now, false))`, and
    the submit result has `submitted == false` and `why` contains "The developer is fixing".
  - "developerFix holds and returns immediately": the result has `handedToDeveloper` containing the
    path, and `Ledger.HoldFor(path)!.HandedOffByAgent` is true.
  - "returnedFiles rides on the next call": settle a submitted file Returned with "boom". Call
    `ConnectorDispatcher` with any tool, as `E2eFixE5` exercises `ConnectorPipeServer` (or through the
    dispatcher's public entry), and the result's `returnedFiles[0].error == "boom"`. The next call has
    no `returnedFiles`.
- [ ] **Step 2: Run the harness.** Expect FAIL or a compile failure.
- [ ] **Step 3: Implement the connector, dispatcher and protocol changes.**
- [ ] **Step 4: Update the agent's wording in all three places.** It must say:
  - "only files you submit can be applied";
  - "submit a file as soon as you're done with it";
  - "changing a submitted file takes it back until you submit it again";
  - "a file that fails to apply comes back once in returnedFiles with the error: fix it and submit it
    again; if it fails again, the developer fixes it";
  - "use report_progress to say what you're working on (optional)";
  - "if you can't fix an error, submit with developerFix".

  In `GuideTests`, add PASS checks that `SyncGuide` contains `report_progress`, `developerFix` and
  `returnedFiles`, and that the MCP `submit_changes` description mentions `developerFix`.
- [ ] **Step 5: Run the harness, build `AppRefiner.Mcp`, and commit.** "Connector: report_progress,
  hand-off to the developer, held files refused, returned files reported per file".

### Task 5: Zip import and Treat as Submitted create tickets

**Files:**
- Modify: `AppRefiner/CodeAssist/SubmissionGate.cs` (add `TreatAsSubmitted`)
- Modify: `AppRefiner/Commands/BuiltIn/CodeAssistTransferCommands.cs` (after `SessionTransfer.Apply`)
- Create: `AppRefiner.ApplyHarness/TreatAsSubmittedTests.cs`, and register it

**Interfaces:**
- Produces: `static Ticket SubmissionGate.TreatAsSubmitted(TicketStore tickets, string root, IReadOnlyList<string> paths, TicketOrigin origin, string summary)`.
  It hashes each path with `ReviewState.HashOf` and skips busy files. It calls `tickets.Create(summary, files, origin)`
  and returns the ticket.
- After a zip import, `CodeAssistTransferCommands` calls it with the imported paths
  (`plan.ToImport`), `TicketOrigin.Import`, and summary `$"Imported from {Path.GetFileName(zipPath)}"`.
  It uses `CodeAssistSession.Find(root)?.Tickets ?? new TicketStore(root)`.
- The review window's Treat as Submitted action (Task 8) calls it with `TicketOrigin.Developer` and
  summary "Treated as submitted by the developer".

**Plan-review amendments (binding; where they differ from the text above, they win):**

- **`AlreadyThere` imports.** Imported files that were already identical (`CodeAssistTransferCommands.cs:129-137`) get no ticket. That's fine: they aren't changes. Files that conflicted aren't imported, so they get no ticket either.

- [ ] **Step 1: Write failing tests:**
  - "treat as submitted makes files Submitted": two files, call it, and `SubmissionGate.Evaluate` gives
    `Submitted` for both, with ticket origin Developer.
  - "import origin": with origin Import, `LatestFor(p).Ticket.Origin == Import`.
  - "busy file skipped": a held-open file isn't in the ticket.
- [ ] **Step 2: Run the harness, expecting failure. Implement. Run the harness again, expecting PASS.**
- [ ] **Step 3: Commit.** "Zip imports and Treat as Submitted open tickets, so their files can be
  applied".

**Phase 2 boundary:** run the builds and the harness.

---

## Phase 3: Apply failures and history

### Task 6: Classify and route a failed Apply

**Files:**
- Modify: `AppRefiner/CodeAssist/Managed/ManagedApplier.cs` (add `ApplyFailureCause` and
  `ManagedApplyResult.Cause`, and set `Cause = Content` where the agent's content is at fault)
- Modify: `AppRefiner/CodeAssist/Managed/CycleApplier.cs` (the same)
- Create: `AppRefiner/CodeAssist/FailureRouting.cs`
- Modify: `AppRefiner/Dialogs/CodeAssistReviewWindow.cs` (`ApplyManagedAsync`: route each failed
  item; add the Fix It Myself action)
- Create: `AppRefiner.ApplyHarness/FailureRoutingTests.cs`, and register it

**Interfaces:**
- Produces:
  - `enum ApplyFailureCause { Environment = 0, Content, Partial }`.
  - `ManagedApplyResult.Cause : ApplyFailureCause { get; init; }`.
  - **Set `Content` at these sites:**
    - the `%Metadata` program failed (`!first.Ok`, and `second` failing when nothing was committed);
    - the plan has `Problems` at Apply time;
    - compile errors.
  - **Leave `Environment` (the default) at these sites:**
    - no database connection or proxy;
    - `StaleMessage` (saved since the sync);
    - open-editor refusals;
    - plan `Waiting` at Apply time;
    - "already exists" conflicts;
    - exceptions.
  - `static ApplyFailureCause FailureRouting.Classify(ManagedApplyResult result, bool cycleChangedDatabase)`:
    1. `SelfCommitted`, `ChangedDatabase` or `cycleChangedDatabase` → `Partial`.
    2. `Compile != null` → `Partial` if `NoSelection` (a stub), else `Content`.
    3. Otherwise → `result.Cause`.
  - `enum FailureRoute { Developer, Agent, None }`.
  - `static FailureRoute FailureRouting.Route(ApplyFailureCause cause, TicketOrigin origin, int failuresSoFar)`:
    1. `Environment` → `None`.
    2. `Partial` → `Developer`.
    3. Origin not `Agent` → `Developer`.
    4. `failuresSoFar == 0` → `Agent`.
    5. Otherwise → `Developer`.
  - `static void FailureRouting.SendBack(CodeAssistSession session, string path, string error)`: it
    calls `Ledger.RecordFailure(path)` and `Tickets.Settle(path, TicketOutcome.Returned, error)`.
  - `static void FailureRouting.HandToDeveloper(CodeAssistSession session, string path, string reason, string? agentText)`:
    it calls `Ledger.RecordFailure(path)` and
    `Ledger.SetHold(path, new Hold(reason, agentText, now, HandedOffByAgent: false))`, then
    `session.Notice(new FileNotice(path, "the developer is fixing this in App Designer after it failed to apply: don't edit it; you'll get their fix when they save"))`.
  - **In `ApplyManagedAsync`, for each failed item or cycle member,** compute the cause and route:
    - `Agent` → `SendBack`. **Don't** call `ApplyToEditorAfterCompileErrorAsync`. The message line
      reads "{display}: didn't apply, sent back to the agent ({error})".
    - `Developer` → `HandToDeveloper`. Then, for a compile error, call `ApplyToEditorAfterCompileErrorAsync`
      as today. A definition shows "{display}: yours to fix in App Designer, then Mark Done".
    - `None` → today's message.
  - The origin comes from `Tickets.OpenFor(path)?.Origin ?? Tickets.LatestFor(path)?.Ticket.Origin ?? TicketOrigin.Developer`.
    The failure count is `Ledger.FailureCount(path)`.
  - **Fix It Myself** is a review-window action, enabled for `Submission is Returned`:
    1. `HandToDeveloper(session, path, item.ReturnedDetail ?? "taken over by the developer", agentText)`.
    2. Then, if `item.Program != null`, put the file into the editor with `EditorApplier.ApplyAsync` +
       `RecordEditorApplyAsync`, as `ApplyCoreAsync` does.
    3. Then reload.
    - It's reachable from the details pane link (Task 9) and the list's context menu.

**Plan-review amendments (binding; where they differ from the text above, they win):**

- **Classification order (blocker; a new class that fails to compile is the common case).** `Classify`:
  1. `SelfCommitted` or `cycleChangedDatabase` → Partial.
  2. `Compile != null` → Partial if `NoSelection`, else Content.
  3. `ChangedDatabase` → Partial.
  4. Otherwise → `result.Cause`.
  - Add a test: "Compile + ChangedDatabase (new class) → Content".
- **Where `Content` is set (replaces the list above).**
  - **Content:**
    - a `%Metadata` failure where the steps ran but one didn't return OK (`RunOutcome.StepsRan && !CommitFailed`, `ManagedApplier.cs:446`, `:524-527`);
    - plan `Problems` at Apply time. Split `ManagedApplier.cs:73-75`: Problems → Content, Waiting → Environment.
  - **Environment:** a run that failed at a stage (time-out, proxy, execute), and a commit failure.
  - **Cycle pre-check failures with no `Members`** (`CycleApplier.cs:341-381`): the Content cause attaches only to the member whose plan had Problems. The other members aren't routed (Environment).
- **Holds win (blocker).**
  - `Route(ApplyFailureCause cause, TicketOrigin origin, int failuresSoFar, bool held)`: held → Developer first, before any other rule. The window passes `Ledger.HoldFor(path) != null`.
  - **Fix It Myself** is enabled for `Returned` items, and for `Held` items with `Program != null` whose `Status` isn't Applied (in the editor already).
  - Before the editor apply, set `item.Submission = Submission.Held`, so the `CanApply` check in `EditorApplier` passes. For a Held item, skip `HandToDeveloper` (it's already held), and don't count a failure.
- **The compiler's line and text (spec §7.2).**
  - Add `static string FailureRouting.DescribeCompile(string? submittedText, CompileError compile, bool noSelection)`. It returns "line N: {message}\n{source line}", with the line from `compile.Start` in `submittedText`, or just the message when `noSelection` is set or there's no text.
  - Use it for `SendBack` and for the hold reason. Test it.
- **SelfCommitted ordering.** `ApplyManagedAsync` rebaselines a SelfCommitted item before routing. Route it only if its path is still in `session.Repository.Changes()` afterwards. If it was settled, nothing is held.
- **Reload after routing.** Set `reload = true` whenever the route is Agent or Developer (`CodeAssistReviewWindow.cs:1060`, `:1077`), so the row stops showing Ready.
- **R1.** Task 6 implements `FixItMyselfAsync(ReviewItem)` and adds its context-menu entry. Tasks 8 and 9 reuse it.

- [ ] **Step 1: Write failing tests in `FailureRoutingTests.Run()`, on the pure functions:**
  - The `Classify` cases: SelfCommitted → Partial; ChangedDatabase → Partial; a cycle that changed the
    database → Partial; Compile with NoSelection → Partial; Compile → Content; `Cause=Content` →
    Content; the default → Environment.
  - The `Route` cases: Environment → None; Partial (Agent origin, 0 failures) → Developer; Content
    Agent 0 → Agent; Content Agent 1 → Developer; Content Import 0 → Developer; Content Developer 0
    → Developer.
  - "send back then hand over": on a temp session with a submitted file, `SendBack` makes `Evaluate`
    `Returned` and `FailureCount` 1. `HandToDeveloper` makes it `Held`, `FailureCount` 2, and adds a
    notice.
- [ ] **Step 2: Run the harness, expecting failure. Implement the enum, the sites, `FailureRouting`
  and the wiring in the review window. Run the harness again, expecting PASS.**
- [ ] **Step 3: Commit.** "A failed Apply goes back to the agent once, then to the developer; failures
  caused by the environment don't count".

### Task 7: Record settled history; the developer's fix goes back as a diff

**Files:**
- Create: `AppRefiner/CodeAssist/SessionHistory.cs`
- Modify: `AppRefiner/CodeAssist/SaveResync.cs` (`Commit`)
- Modify: `AppRefiner/CodeAssist/ReviewResolver.cs` (`Accept`, and the accept branch of `MarkDoneManyAsync`)
- Create: `AppRefiner.ApplyHarness/SessionHistoryTests.cs`, and register it

**Interfaces:**
- Consumes: from Task 2, `Ledger.RecordSettled`, `ReleaseHold`, `ClearFailures`, `ClearProgress`,
  `Repository.HeadSha` and `ContentAt`.
- Produces:
  - `static void SessionHistory.CommitSettled(CodeAssistSession session, IReadOnlyList<string> paths, Func<string, TicketOutcome> outcomeOf, string message)`.
    It replaces the direct `Repository.CommitPaths` call at the three settle sites. In order:
    1. `before = Repository.HeadSha()`.
    2. `Repository.CommitPaths(paths, message)`.
    3. `after = HeadSha()`.
    4. For each path:
       - `Ledger.RecordSettled(path, before, after, outcomeOf(path))`;
       - `ClearFailures`;
       - `ClearProgress`;
       - if `ReleaseHold(path)` returned a hold with `AgentText != null`, add a notice:
         `session.Notice(new FileNotice(path, "the developer fixed it in App Designer; their changes to your version:\n" + UnifiedDiff(hold.AgentText, savedText)))`.
         Here `savedText` is the file's content after the commit.
    - It isn't called from `ProjectRefresh` or `DefinitionRequests` commits, or on Reject.
  - `static string SessionHistory.UnifiedDiff(string before, string after)`: `-`/`+` lines from DiffPlex
    `InlineDiffBuilder`, changed lines only, at most 200 lines, then "… (N more lines)".
  - `static (string Before, string After) SessionHistory.DiffTexts(CodeAssistSession session, SessionLedger.SettledEntry entry)`:
    decoded with `ReviewPlanner.Decode`. A missing side is an empty string.
  - Outcomes:
    - `SaveResync.Commit` passes Accepted for `AgentVersionSaved`, else AcceptedWithChanges, as its
      ticket settle does now.
    - `ReviewResolver.Accept` passes Accepted.

**Plan-review amendments (binding; where they differ from the text above, they win):**

- **Every way out of a hold or a return clears state.** Add `static void SessionHistory.Released(CodeAssistSession session, string path)`, which calls `Ledger.ReleaseHold`, `ClearFailures` and `ClearProgress`. Call it from:
  - `CodeAssistReviewWindow.Reject()`, after its `Tickets.Settle(Declined)`. Reject records no history.
  - The settle branch of `ReviewResolver.Rebaseline` (`ReviewResolver.cs:194-214`). That branch also records history: capture `BaselineId` before `CommitContent` and `RecordSettled` after, with outcome Accepted and the open ticket's id.
- **Only the agent's files go into history.** `CommitSettled` takes outcomes per path, and `SaveResync.Commit` passes `null` for files of kind `ChangedInAppDesigner` (siblings the agent never touched). `CommitSettled` skips null outcomes for `RecordSettled`, but still commits them. Change `outcomeOf` to `Func<string, TicketOutcome?>`.
- **Ticket id** for `RecordSettled`: `Tickets.OpenFor(path)?.Id`, read before the ticket is settled.
- **Safety net.** `CodeAssistReviewWindow.LoadCoreAsync` (a full load only) calls `session.Ledger.Prune(changedPaths)`. `ReviewPlanner.Plan` must not.
- Tests to add:
  - "reject releases hold";
  - "ChangedInAppDesigner sibling not in history";
  - "rebaseline settle records history".

- [ ] **Step 1: Write failing tests in `SessionHistoryTests.Run()`.** Each uses a temp session with
  `Repository.Ensure()` + `CommitBaseline` and `Ledger.Begin(HeadSha())`:
  - "settle records before/after": change `a.md`, then `CommitSettled(["a.md"], _ => Accepted, "m")`.
    One history entry, and `DiffTexts` gives (the baseline text, the new text).
  - "resettle keeps first before": change and settle again. `DiffTexts.Before` is still the original
    baseline text.
  - "new file before is empty": a file created by the agent has `Before == ""`.
  - "held file sends diff": set a hold with `AgentText = "x = 1;"`, write `"x = 2;"` and settle.
    `session.TakeNotices()` has a notice for the path containing `-x = 1;` and `+x = 2;`, and the
    hold is gone.
  - "settle clears failures and progress".
- [ ] **Step 2: Run the harness, expecting failure. Implement it and swap the three call sites. Run
  the harness again, expecting PASS. Also check that `ReBaselineTests` and `E2eFix*` still pass.**
- [ ] **Step 3: Commit.** "Settled changes are kept in the session's history; a developer's fix goes
  back to the agent as a diff".

**Phase 3 boundary:** run the builds and the harness.

---

## Phase 4: Review window and session lifecycle

### Task 8: List grouped by type, readable names, applied history, Treat as Submitted, Copy list

**Files:**
- Create: `AppRefiner/CodeAssist/ReviewNaming.cs`
- Modify: `AppRefiner/Dialogs/CodeAssistReviewWindow.cs` (`InitializeComponent` list setup,
  `Populate`, the summary, the context menu, a Show applied checkbox, a Copy list button, and history
  rows)
- Create: `AppRefiner.ApplyHarness/ReviewNamingTests.cs`, and register it

**Interfaces:**
- Consumes: Task 3 (`Submission`, `StatusText`), Task 5 (`TreatAsSubmitted`), Task 7 (`History()`,
  `DiffTexts`).
- Produces:
  - `enum ReviewGroup`, in display order: `AppClasses, RecordPeopleCode, ComponentPeopleCode, PagePeopleCode, OtherPeopleCode, Records, Fields, SqlObjects, Html, Pages, Components, Menus, Portal, Security, IntegrationBroker, OtherDefinitions, Notes`.
  - `static string ReviewNaming.GroupTitle(ReviewGroup g)`. The titles are "App Classes",
    "Record PeopleCode", "Component PeopleCode", "Page PeopleCode", "Other PeopleCode", "Records",
    "Fields", "SQL Objects", "HTML", "Pages", "Components", "Menus", "Portal",
    "Permission Lists and Roles", "Integration Broker", "Other Definitions" and "Notes".
  - `static (ReviewGroup Group, string Name) ReviewNaming.Describe(string root, string path, ReviewItem? item)`:
    - **Group:** from the path's top folder. The folders are `app_packages`, `records` (a `.pcode`
      under it → RecordPeopleCode), `fields`, `sql`, `html`, `pages`, `components`, `menus`,
      `portal_registry`, `permission_lists` and `roles` (both → Security), `integration_broker`,
      `.docs` (→ Notes). A `.pcode` under components or pages → that kind's PeopleCode. Any other
      `.pcode` → OtherPeopleCode, any other folder → OtherDefinitions, and anything else → Notes.
      Check each folder name against `SyncPaths` and the sync handlers' `PathFor`, and fix this
      mapping where they differ.
    - **Name:**
      1. `item.Program.Display`, or else `item.TextDefinition.Display`, or else `item.Managed.Name`.
      2. When there's no item (history), the same from `new ProgramPaths(root)` for `.pcode` files.
      3. Otherwise the key folder or file name (for example `records/FOO/record.yaml` → `FOO`).
      4. Notes use the path relative to `.docs/`.
      - Record PeopleCode is shown as `RECORD.FIELD  Event`, with two spaces.
  - `static string ReviewNaming.GroupHeader(ReviewGroup g, IEnumerable<string> statusKinds)`: for
    example "App Classes · 24 · 6 ready · 3 waiting · 14 working · 1 applied". The kinds are counted in
    the order ready, warning (counted with ready), waiting, working (NotSubmitted, ChangedSinceSubmit
    or Returned), fixing, applied, to read. A zero is left out.
  - `static string ReviewNaming.Summary(...)`: for example "50 changes · 14 ready to apply · 5 waiting
    · 29 the agent is still working on · 2 applied". Zero parts are left out.
  - `static string ReviewNaming.CopyList(IEnumerable<(ReviewGroup Group, string Name, FileChange Change)> rows)`:
    one block per group, with the title then `  new|changed|deleted  Name` lines.
- **Window changes:**
  - **Columns:** Name (270) and Status (150). The `+/~/-` column goes.
  - **Groups:** one `ListViewGroup` per `ReviewGroup` that has rows, with
    `CollapsedState = ListViewGroupCollapsedState.Expanded` and the header from `GroupHeader`.
    "Select All in This Group" stays.
  - **Row tooltip:** the path.
  - **Row colours:** ForeColor by status, as in spec §7.3:
    - Ready green (0,128,0);
    - warning amber (138,83,0);
    - Waiting red (179,38,30);
    - Agent working grey (95,99,104), with the row text grey and italic;
    - Sent back grey;
    - You're fixing this amber;
    - Applied blue (0,90,200).
  - **Show applied checkbox:** in the summary row, default checked, and remembered in settings
    (`CodeAssistShowApplied`).
    - When checked, add one row per `Ledger.History()` entry whose path isn't among the current changes.
      Its Tag is a `SessionLedger.SettledEntry` and its status "Applied". It goes in its group, after
      that group's items.
    - Selecting it shows `DiffTexts` in the diff box (through the same `BuildDiffRtf`).
    - Apply, Reject and Mark Done are disabled for it.
  - **Context menu:** add "Treat as Submitted" for selected items whose `Submission is NotSubmitted or ChangedSinceSubmit`.
    It calls `TreatAsSubmitted(..., TicketOrigin.Developer, "Treated as submitted by the developer")`
    and reloads. Add "Fix It Myself" (from Task 6) for `Returned` items.
  - **"Copy list" button:** next to Check Again. It copies `CopyList` of the history rows to the
    clipboard, plus the pending rows when Show applied is unchecked. The tooltip says which.
  - **Summary label:** `ReviewNaming.Summary`.
  - **Apply and Apply All Ready** respect the new `CanApply` (already gated). The Apply All Ready text
    shows the count: "Apply All Ready (14)".

**Plan-review amendments (binding; where they differ from the text above, they win):**

- **History rows aren't `ReviewItem`s (code mismatch).** Every cast changes:
  - `SelectedAll` (`CodeAssistReviewWindow.cs:321`) becomes `OfType<ReviewItem>()`;
  - `Populate`'s reselect (`:538`) matches by path whether the tag is a `ReviewItem` or a `SettledEntry`;
  - the `list.MouseUp` and `DoubleClick` handlers check the tag type.
  - History rows are excluded from the Apply and Mark Done counts, and from Select All in This Group actions that apply.
- **"Applied" means one thing.** The status for `ReviewStatus.Applied` (put into the editor, unsaved) is renamed **"In editor, unsaved"**, in blue with a lighter shade (0,120,215). Only history rows read **Applied**, in blue (0,90,200). `GroupHeader` counts "in editor" separately from "applied".
- **"To read".** `StatusText` returns "To read" for `ReviewCategory.Other` items in Readiness `Review` that are submitted, or that came from `.docs/`. Notes don't need submitting: a `.docs/` note shows "To read" whatever its submission state, and Mark Done settles it as today.
- **Waiting on an unsubmitted file shows its status as "Waiting"** (the headline gives the detail in Task 9).

- [ ] **Step 1: Write failing tests in `ReviewNamingTests.Run()`** for `Describe` with `item == null`
  over representative paths, one per group, including record PeopleCode → "REC.FIELD  FieldChange",
  `.docs/plan.md` → Notes "plan.md", and an app class → "PKG:SUB:Class". Also test `GroupHeader`'s
  zero-omission and `CopyList` formatting.
- [ ] **Step 2: Run the harness, expecting failure. Implement `ReviewNaming`. Run the harness again,
  expecting PASS.**
- [ ] **Step 3: Rework the list in the window.** Build `AppRefiner`. Then construct the window in a
  harness smoke check if practical. Otherwise state in the report that the layout was checked by
  reading it, and list the controls touched.
- [ ] **Step 4: Commit.** "Review lists changes by type with readable names, keeps this session's
  applied changes, and adds Treat as Submitted and Copy list".

### Task 9: Details pane with one headline per state

**Files:**
- Create: `AppRefiner/CodeAssist/ReviewHeadline.cs`
- Create: `AppRefiner/Dialogs/ReviewDetailsPanel.cs` (a `UserControl`)
- Modify: `AppRefiner/Dialogs/CodeAssistReviewWindow.cs` (replace `detailsBox` with the panel; the
  right column's row 0 height becomes `AutoSize` with a minimum of 84 and a maximum of 200)
- Create: `AppRefiner.ApplyHarness/ReviewHeadlineTests.cs`, and register it

**Interfaces:**
- Produces:
  - `enum HeadlineTone { Ready, Warning, Waiting, Working, Fixing, Applied, Neutral }`.
  - `sealed record HeadlineLink(string Text, string Action, string? Argument)`. `Action` is one of
    `"fullPlan"`, `"select"`, `"fixItMyself"`, `"treatAsSubmitted"`, `"checkAgain"` or `"showInAppDesigner"`.
  - `sealed record Headline(string TypeTag, string Name, string? Badge, string Text, HeadlineTone Tone, IReadOnlyList<string> Lines, string? Footer, IReadOnlyList<HeadlineLink> Links)`.
  - `static Headline ReviewHeadline.For(ReviewItem item, string typeTag, string name, Ticket? ticket, Func<string, string?> displayOfPath)`.
    Exactly one headline, by priority:
    1. **Held** → "You're fixing this". Lines: the hold reason, plus "Save it in App Designer. The agent
       gets your fix as a diff." Tone Fixing.
    2. **Returned** → "Sent back to the agent". Lines: the returned detail, plus "The agent gets one
       try to fix it. If it fails again, it comes to you." Link fixItMyself.
    3. **NotSubmitted or ChangedSinceSubmit** → "The agent is still working on this". Lines: the
       progress note with "updated N min ago", plus "It can be applied once the agent submits it." If
       there's no ticket, add the link treatAsSubmitted. Tone Working.
    4. **Status Applied** → "In App Designer's editor, unsaved: save it there and AppRefiner reads it
       back". Tone Applied.
    5. **Waiting on an open editor** (`WaitingOnEditor`) → the first sentence of `Reason`, plus link
       checkAgain. Tone Waiting.
    6. **Waiting** → "Waiting on {name}". The name is the first `Managed.Waiting[i].Name`, or else the
       first sentence of `Reason`. Add a select link when `displayOfPath(SatisfiedBy)` is non-null.
       Tone Waiting.
    7. **ReadyWithWarnings** → the first warning, with "+N more" in Lines when there are more. Tone
       Warning.
    8. **Ready** → "Apply will {first operation, lower-cased first letter}". Up to 3 operations go in
       Lines as "• op". With no managed plan (an editor apply): "Apply puts it into App Designer's
       editor, unsaved". Tone Ready.
    9. Otherwise (notes, Review, Manual) → `item.Reason`, or "Read it, then mark it done". Tone Neutral.

    In every case:
    - The footer is `$"#{ticket.Id} “{ticket.Summary}”"` when a ticket is given, else null.
    - Links always end with fullPlan.
    - The badge is "new" or "deleted" from `File.Change`.
  - `static Headline ReviewHeadline.ForHistory(SessionLedger.SettledEntry entry, string typeTag, string name)`:
    "Applied {local time:HH:mm}". Its line is "as the agent wrote it" for Accepted, else "saved with
    changes". Tone Applied.
  - The `ReviewDetailsPanel.Show(Headline h)` control:
    - top row: the type tag in a small grey-filled label, then the name bold, then the badge grey;
    - then the headline, bold at 11pt, coloured by tone with the §7.3 colours (Ready green, Warning
      amber, Waiting red, Working and Neutral grey (85,90,96), Fixing amber, Applied blue);
    - then the lines, wrapping;
    - then a footer row in grey 8.5pt with `LinkLabel`s for the links.
  - The control raises `event Action<HeadlineLink> LinkClicked`, which the window handles:
    - fullPlan opens a `TextViewDialog` with `item.Details()` (the text of today's box);
    - select calls `Populate(argument)`;
    - fixItMyself and treatAsSubmitted call the Task 6 and Task 8 actions;
    - checkAgain calls `LoadAsync`;
    - showInAppDesigner calls `ShowInAppDesignerAsync`.
  - Multi-select keeps today's sentence as a Neutral headline.

**Plan-review amendments (binding; where they differ from the text above, they win):**

- **Headline inputs.** The signature becomes `ReviewHeadline.For(ReviewItem item, string typeTag, string name, Ticket? ticket, Func<string, string?> displayOfPath)`, and it reads `item.WaitsOnUnsubmitted` (Task 3).
  - When that's set, the Waiting headline is "Waiting on {display} (the agent is still working on it)".
- **`ForHistory`** takes the entry's `TicketId`. The window passes the ticket from `Tickets.Get(id)` for the footer. History rows with `Earlier` entries add the line "applied N times this session".
- **Status Applied rename.** Case 4 reads "In App Designer's editor, unsaved: save it there and AppRefiner reads it back" (unchanged), with tone Applied.

- [ ] **Step 1: Write failing tests in `ReviewHeadlineTests.Run()`.** One per priority case, building
  `ReviewItem`s directly:
  - assert `Text` and `Tone`;
  - assert Links include fullPlan;
  - Waiting with `SatisfiedBy` has a select link with that path;
  - Ready with 5 operations shows 3 lines;
  - a NotSubmitted item with no ticket has a treatAsSubmitted link.
- [ ] **Step 2: Run the harness, expecting failure. Implement `ReviewHeadline`. Run the harness
  again, expecting PASS.**
- [ ] **Step 3: Build the panel, wire it in, and build `AppRefiner`.**
- [ ] **Step 4: Commit.** "Review details lead with one headline for the change's state; the full
  plan is a click away".

### Task 10: The session lasts until End Session

**Files:**
- Modify: `AppRefiner/Commands/BuiltIn/StartCodeAssistSessionCommand.cs`
- Modify: `AppRefiner/Commands/BuiltIn/CodeAssistTransferCommands.cs` (import: begin or continue)
- Modify: `AppRefiner/Dialogs/CodeAssistSessionWindow.cs` (`EndSession` calls `Ledger.End()`)
- Modify: `AppRefiner/Dialogs/CodeAssistReviewWindow.cs` (the End Session button marks it as an
  explicit end; a close by the window's X button doesn't clear the ledger)
- Create: `AppRefiner.ApplyHarness/SessionLifecycleTests.cs`, and register it

**Interfaces:**
- Consumes: from Task 2, `SessionLedger.IsActive`, `Begin` and `End`.
- Produces: `static SessionStartChoice SessionLifecycle.Decide(SessionLedger ledger, Func<bool> askContinue)`,
  in `AppRefiner/CodeAssist/SessionLifecycle.cs`. The values are
  `enum SessionStartChoice { New, Continue, StartFresh, Cancel }`.
  - If the ledger isn't active → New.
  - Otherwise ask once. Continue → Continue, Start fresh → StartFresh.
  - The dialog has Continue this session, Start fresh and Cancel. Use `MessageBoxDialog` with
    YesNoCancel if it supports custom button text, or a small dialog in the style of
    `TextPromptDialog`. Cancel aborts the start.
- **Start Session flow:**
  1. Ask through `Decide` before today's leftover-changes check. That way the developer answers one
     question about the session, then today's flow (review the leftovers, or sync) runs as it does now.
  2. StartFresh → `ledger.End()`, then treat it as New.
  3. New → `ledger.Begin(repository.HeadSha()!)` right after `CommitBaseline`. In the leftover path,
     it begins at the current HEAD.
  4. Continue → keep the ledger. `CommitBaseline` still runs on a sync (that's today's behaviour); the
     history doesn't depend on HEAD.
- **Import:** if the ledger isn't active, `Begin(HeadSha())` before the import tickets are created
  (Task 5). Otherwise continue silently.
- **End Session:** the session window's End Session and the review window's End Session button call
  `session.Ledger.End()` after their existing confirmation. Closing the review window by its X button
  (or crashing) ends the live session as today but **keeps** the ledger, so the next Start Session
  offers Continue.
  - Update the End Session confirmation text to add: "This also clears the list of what was applied in
    this session."

**Plan-review amendments (binding; where they differ from the text above, they win):**

- **One question, not two (spec §7.5).**
  - Write a small three-button dialog, `SessionContinueDialog`, in `Dialogs/`. It's borderless like the others, owned by App Designer, and its buttons are **Continue this session**, **Start fresh** and **Cancel**. `MessageBoxDialog` has no custom button text.
  - When the ledger is active, this dialog is the only question. Its text says how many changes are waiting to review, if there are any.
  - `HasLeftoverChanges`' own "Review Them" prompt is skipped when the dialog was shown. In that case:
    - **Continue** with leftovers → open review without a sync (today's leftover path).
    - **Start fresh** with leftovers → `End()` the ledger, `Begin(BaselineId)` at the current HEAD, and open review without a sync. A sync can't run over leftovers, whichever button is pressed.
    - Without leftovers, both buttons sync as today. Start fresh `End`s, then `Begin`s after `CommitBaseline`.
  - When the ledger is inactive, today's flow runs unchanged, plus `Begin` after `CommitBaseline` (or at HEAD in the leftover path).
- **The command uses a throwaway `new SessionLedger(root)`** for the decision. There's no `CodeAssistSession` yet; it's created in `ShowWindow`. Don't keep it. The session constructs its own.
- **Export doesn't `Begin`.** `ExportCodeAssistSessionCommand` inherits `Run` (`CodeAssistTransferCommands.cs:12-36`). Guard it so Export never calls `Begin` or shows the continue dialog; it only syncs and records a baseline, as today.
- **Import follows the same rule (spec §7.5).** If the ledger is active, show `SessionContinueDialog` (without the leftover wording). Start fresh `End`s and `Begin`s, Continue keeps it, and Cancel aborts the import. If it's inactive, `Begin`.
- **Escape counts as closing by the window's X** (`CodeAssistReviewWindow.cs:274`, `:362`). Only the End Session button and the session window's End Session call `Ledger.End()`. Give the review window an `endRequested` flag, set by its End Session button before `Close()`.

- [ ] **Step 1: Write failing tests:**
  - "inactive → New";
  - "active + continue → Continue";
  - "active + start fresh → StartFresh", with the ledger unchanged until the caller ends it;
  - "End clears history".
- [ ] **Step 2: Run the harness, expecting failure. Implement `SessionLifecycle` and wire the
  commands and windows. Build. Run the harness, expecting PASS.**
- [ ] **Step 3: Commit.** "A code assist session lasts until End Session; Start Session offers to
  continue it or start fresh".

**Phase 4 boundary:** run the builds of `AppRefiner` and `AppRefiner.Mcp`, the harness, and
`dotnet test PeopleCodeParser.SelfHosted.Tests`.

---

## After all tasks

- Do a whole-branch review against the spec: each section §7.1 to §7.5 maps to a task above.
- Update `docs/superpowers/2026-12-13-project-exploration-recap.md` §2 (review window) and §3 (the
  agent's tools: `report_progress`, `developerFix`, `returnedFiles`) to describe the new behaviour.
- **To verify live (developer):**
  - a long agent run where files show Agent working… until submitted;
  - a compile failure that goes back once and then opens in App Designer;
  - zip import that can be applied;
  - Treat as Submitted on leftover files;
  - Show applied and Copy list after a few applies;
  - restarting AppRefiner mid-session and choosing Continue.
