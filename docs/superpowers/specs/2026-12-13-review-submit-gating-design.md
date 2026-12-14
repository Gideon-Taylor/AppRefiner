# Code assist review: apply only what's submitted, readable names, short details, session history

**Status:** draft for Tim's review (2026-12-13).
**Branch:** `project-exploration`.
**Background:** `docs/superpowers/2026-12-13-project-exploration-recap.md` explains how the code assist
session works today.
**Mockups:** the "Code assist review window mockups" canvas (claude.ai artifact
`14b1dc4e-5719-4070-862b-94d46be10ee5`). Artboard A is the chosen layout, and the Details artboard shows
the details-pane states. Artboard B (grouped by stage) was rejected.

## 1. Why

In a long agent session (Tim built a full application, IDA_NEXT_HR), review kept up with the folder
as the agent wrote. Files showed as **Ready** while the agent was still working on them. Tim applied
them, and several times the agent then said "you already applied those before I submitted them".
Today review treats every file that differs from the baseline as a candidate to apply. Whether the
agent has finished with it plays no part.

The window itself was also hard to use:

- **The list shows file paths.** `app_packages/IDA_NEXT_HR/Reports/ReportsAPI.pcode` and
  `records/FOO/record.yaml` make sense to the agent. A PeopleSoft developer thinks in terms of
  `IDA_NEXT_HR:Reports:ReportsAPI` and "Record FOO".
- **The list is flat.** With 50 changes, it's hard to follow.
- **The details box above the diff is a wall of text.** For a waiting item, all Tim wants to know is
  what it's waiting on. For a warning, it's the warning. For a ready item, it's what Apply will do.
- **"Can't apply" tells the developer to ask the agent for a fix.** AppRefiner could tell the agent
  itself.
- **Settled items drop out of the list**, so at the end there's no way to see everything that
  changed. Adding the items to the App Designer project doesn't help when the project already had
  items in it.

## 2. Goals

1. A file can be applied only after the agent has said it's done with it, through `submit_changes`.
2. Files the agent is still working on are visible, but marked as in progress and not appliable.
3. The list shows readable names, grouped by definition type.
4. The details pane leads with the one thing that matters for the item's state.
5. An Apply failure goes back to the agent once. After that the developer takes over.
6. Changes settled in this session stay visible, with their diffs, so the developer can see
   everything that changed.

## 3. Non-goals

The ideas parked in memory `code-assist-ux-backlog` are out of scope:

- one session window with a single "waiting on you" queue;
- closing review without ending the session;
- telling the agent about answers that arrive after the submit wait;
- links in text the agent writes.

Also out of scope:

- a history that covers more than one session;
- changing how Apply itself works (`%Metadata`, dependency rounds, cycles, the editor apply).

## 4. Anti-goals

These would make the change a failure even if it technically works:

- **Work from another machine can't be applied.** Zip imports and leftover changes have no tickets.
  They must still be appliable.
- **The agent is left to struggle with PeopleCode it can't fix.** It gets one retry, then the file
  goes to the developer.
- **What's applied differs from what the agent submitted.** Apply always uses the file in the folder,
  and only while that file is what was submitted.
- **Losing what review shows today.** The diff, Previous and Next, the context lines, the tablespace
  dropdown and dependency rounds all stay.

## 5. Constraints

- **AppRefiner never writes to the database directly.** Changes go through `%Metadata`, or through
  App Designer's editor.
- **The agent sees wording in three places:** `ProjectSync/SyncGuide.cs`, the tool descriptions in
  `AppRefiner.Mcp/ConnectorTools.cs`, and the result JSON built in `CodeAssist/Connector/ConnectorTools.cs`.
  Any behaviour change must update all three together.
- **Repo conventions apply.** No `MessageBox.Show`: use `MessageBoxDialog` with the App Designer owner.
  Log with `Debug.Log`. Do UI work on the UI thread.
- **Session state already lives in the session folder** (`.apprefiner/tickets.json`,
  `.apprefiner/review-state.json`) and in its git repository. New state goes there too, so it
  survives closing the window and crashes.
- **Tests live in two places.** `AppRefiner.ApplyHarness/` holds the console checks for the
  apply/review logic; extend it. Parser tests stay in `PeopleCodeParser.SelfHosted.Tests`.

## 6. Approaches considered

### What makes a file appliable

1. **The ticket records exactly what was submitted (chosen).** `submit_changes` stores each file's
   content hash in its ticket. A file can be applied only while its current content matches that hash.
   - It builds on the tickets that exist today.
   - What's applied is always the folder's file and what the agent said it was done with.
2. **Copy the file when it's submitted, and apply the copy.** The agent can keep editing, but then the
   folder and what was applied disagree, and the diff and read-back get confusing. Rejected.
3. **Make submitted files read-only until they're settled.** Agents handle a write failure badly: they
   retry or work around it. Rejected.

### How the list is grouped

- **A, by definition type (chosen by Tim).**
- **B, by stage (Ready / Waiting / Agent working / Applied), with a Type column.** Rejected.

### Where the history lives

1. **Settled items stay in the main list as Applied, behind a Show applied toggle (my call).** One
   place to look, and when the session ends the window is the list of what changed.
2. **A separate "Session history" view.** It's one more window, and window sprawl is already a
   complaint. Rejected.

### Who fixes a failed Apply

- **Always the agent.** Rejected: LLMs are weak at PeopleCode and may keep trying fixes that don't work.
- **The developer decides each time.** Rejected: one more click for a decision that is almost always
  the same.
- **The agent once, then the developer (chosen by Tim).**

## 7. The design

### 7.1 Submit-gated apply

**Tickets**

- `TicketFile` gains the hash of the file's content at submit time. `submit_changes` records it.
  Hash the same bytes the planner reads.
- Superseding works as today: a new ticket with the same path marks the old entry `Superseded`.

**What each file counts as**

Every changed file in review is one of these:

| State | When |
|---|---|
| **Submitted** | An open ticket holds the path, and the current content hash equals the ticket's hash. |
| **Changed since submit** | An open ticket holds the path, but the hash differs. Shown as Agent working…. The ticket stays open: the agent may still finish and submit again. |
| **Agent working…** | No open ticket. |
| **Fixing (developer)** | See 7.2. |

**Gating**

- Only a **Submitted** item (or one the developer has overridden, see below) can be Applied or included
  in Apply All Ready.
- **Apply is pinned to the content review showed** *(ruling, final review I-1)*. Being submitted isn't
  enough: each change carries the content hash it was last stamped with (and the hashes of the other
  files its Apply saves, such as a view's `view.sql`), and Apply refuses a file that isn't that content
  any more: "X changed since you reviewed it: check it again before applying." This covers the agent
  editing and resubmitting a file while the confirmation is up, or between the rounds of one Apply:
  every round compares with the hashes captured when the Apply started, not with the re-planned items.
- **The confirmation describes what will be saved** *(final review, residual)*. A change whose reviewed
  content moves while review is open (the agent edited it, or a file its Apply saves, and submitted it
  again) has a plan made from the older file, and can't be applied until it is planned again. Review
  does that at once for a change that is submitted or held, so its details, its diff and any Apply
  confirmation are the new file's; until that plan is in it reads "Changed: checking". A change the agent
  is still working on isn't planned again on every save: it waits until it's submitted. The same goes
  for a file written while it was being planned. As a backstop, an Apply checks once, after the
  confirmation and before its first change runs: each change the confirmation listed with its operations
  is planned again, and one whose plan (action, name and operations) isn't the confirmed one is refused
  ("What applying X would do has changed since you confirmed it: check it again before applying."; when
  the file itself moved, the message above), then the list is planned again. Nothing is compared after
  that: within a round the earlier changes alter the database, so later plans legitimately differ (the
  second class of a new package no longer creates the package).
- **A held item is applied on its own** *(ruling, final review I-2)*. A change the developer is fixing
  (7.2) is left out of Apply All Ready, and never follows as a later round of another Apply; selecting
  it and clicking Apply still works. A cycle with a held member is left out of Apply All Ready whole.
- Unsubmitted items still go through the planner, so their readiness and diff are available.
  But their status shows as Agent working…, not Ready.
- Mark Done and Reject stay available on any item. They're the developer's own decisions.

**Waiting on an unsubmitted item**

- A submitted item can wait on a file that isn't submitted yet. Its headline reads
  "Waiting on X (the agent is still working on it)".
- `submit_changes` keeps its current rule: a wait is allowed if the file it waits on is among the
  changed files, submitted or not.

**Zip import**

- Files brought in by Import Changes from Zip (`CodeAssist/SessionTransfer.cs`) count as submitted.
- Import creates a ticket for them, with a summary such as "Imported from <zip name>" and each file's
  hash, so the rest of the logic stays the same.

**Tickets from before this change** *(my call, from the builder check)*

- Open tickets already in `tickets.json` have no hash.
- Treat them as **not submitted**. The developer can clear them in bulk with Treat as Submitted.
- Guessing a hash from the current content could apply a file the agent changed after it submitted,
  which is the very problem this change fixes.

**Treat as Submitted**

- This is a developer-only action on items with no ticket, or whose content changed since submit.
- It creates a ticket in the same way (summary: "Treated as submitted by the developer"), with the
  current hashes.
- It works on a multi-selection and on Select All in This Group, so 50 leftover changes are a couple of
  clicks.

**`report_progress(files, note)`**

- This is a new optional connector tool. It stores a short note (at most about 200 characters) per
  file, along with the time.
- The note shows in the Status column as "Agent working: <note>" (cut to fit) and in the details pane.
- A note is cleared when the file is submitted or settled.
- It's kept in session state, either `tickets.json` or a small `progress.json`. The builder decides
  which.
- The guide asks the agent to call it when it starts on a file or a group of files, and says it's
  optional.

**Agent-facing wording (SyncGuide, tool descriptions, results)**

The guide must say:

- only submitted files can be applied;
- editing a submitted file puts it back to "working" until it's submitted again;
- submit a file when you're done with it, not at the end of everything;
- what `report_progress` is for.

### 7.2 Failed Apply: back to the agent once, then to the developer

A failed Apply is any of these:

- a PeopleCode save that doesn't compile (today `ApplyToEditorAfterCompileErrorAsync` puts it straight
  into the editor);
- a `%Metadata` refusal or failure for a managed definition;
- an editor apply that failed for a reason in the agent's content.

Failures caused by the environment are **not** counted and don't go back to the agent: no database
connection, App Designer busy, a definition open in App Designer. These stay as they are today, and the
developer acts on them.

*As built:* editor-apply failures aren't routed back to the agent. Putting text into an App Designer
editor (unsaved) fails only for the environment's reasons (the editor didn't open, the text didn't
stay, the developer declined to replace an edited editor); no editor-apply failure caused by the
agent's content was found. The routing covers the managed Apply (`%Metadata`, PeopleCode saves and
their compile errors). If such a failure turns up, it routes like the others.

**First failure on a file in this session**

1. Close its ticket entry with a new outcome, **Returned**, whose detail is the exact error. For
   PeopleCode, add the line and the text the compiler points at.
2. The agent gets this message:
   - in the `submit_changes` result, if it's still waiting on that ticket;
   - otherwise on its next tool call, through `ticketsClosed`, as closed tickets are reported today.
3. The file goes back to Agent working…. Review shows **Sent back to the agent** with the error until
   the agent touches or resubmits the file.
4. Nothing is put into the editor.

**Second failure on the same file in this session, or Fix It Myself on a returned item**

1. The developer takes the file over:
   - **PeopleCode:** do what happens today. Put it into the editor, select the error and record it as
     Applied, so a save reads it back.
   - **A definition:** the developer makes the change by hand in App Designer, then clicks Mark Done.
2. Review shows **You're fixing this** with the error.
3. The file is marked as held by the developer in session state. While it's held, `submit_changes`
   refuses that path with a clear "the developer is fixing this file" message.
4. The agent is told the developer has it. That's the ticket outcome or a notice; the builder picks
   the mechanism.
5. The hold ends when the file is settled: read back after a save, Mark Done, or Reject.
6. *(Ruling, final review I-2.)* A hold vouches only for the content the file had when the developer
   took it (the hold stores that hash). If the file is written after that, it isn't "You're fixing
   this" any more: it falls back to what the tickets say (shown as Agent working…, headline "This
   changed since you took it over") and can't be applied. The agent can't submit a held file, so the
   developer decides: Fix It Myself takes the file as it is now, Treat as Submitted vouches for it, or
   the file goes back to the held content. No save read-back rewrites a held file and keeps the hold
   (a read-back that changes the file settles it and ends the hold), so nothing re-stamps a hold
   behind the developer's back. A hold saved before holds had a hash takes the file's hash the first
   time its `session.json` loads.

**A return reaches the agent straight away, per file** *(my call, from the builder check)*

- Today a ticket closes only once every file in it is settled, and `ticketsClosed` carries only closed
  tickets.
- That isn't good enough for a return: one returned file in a 20-file ticket would sit unreported for
  hours, while the agent has been told not to touch the files.
- So returns are reported per file:
  - each returned file has its own reported flag;
  - every tool result carries a new returned-files list next to `ticketsClosed`;
  - the rest of the ticket stays open.
- Update all three agent-facing texts (the guide, the tool descriptions, the results) to describe this.

**Failures that don't go to the agent** *(my call, from the builder check)*

These go straight to **You're fixing this** on the first failure:

- **Files no connected agent submitted**, from zip-import and Treat as Submitted tickets. Nobody here
  wrote them, so there's nobody to send them back to. Tickets record their origin (agent, import or
  developer) so this branch can tell.
- **Failures that leave the database partly changed:** a self-committed failure that re-baselines, or a
  class-cycle Apply that saved some members or left a stub. The agent can't reason about a moved
  baseline or a live stub. In a cycle, every member that failed goes to the developer.

**Your fix goes back to the agent**

- When the developer's fix is read back, the ticket outcome is `AcceptedWithChanges`, as today.
- The agent also gets the diff from what it submitted to what was saved, so it can learn the fix.
  `SaveResync` already reads back the saved version; the diff is the new part.

**Handing a file to the developer**

- `submit_changes` results and the guide tell the agent it can hand a file to the developer instead of
  guessing a fix.
- The builder decides how. An argument on `submit_changes` (such as `needs_developer_fix`) or a
  `request_definition_work`-style ticket would both do. The result is the same **You're fixing this**
  state, with the agent's explanation.

**The failure count**

- It's per file, per session, and kept in session state.
- It resets when the file is settled.
- A failure in a dependency round that never ran the file doesn't count.

### 7.3 The list: grouped by type, readable names

**Columns:** Name and Status. The old `+ / ~ / -` mark column goes; "new" or "deleted" can be shown in
the Status column or the details pane.

**Groups, in this order**

- App Classes
- Record PeopleCode
- Component PeopleCode
- Page PeopleCode
- other PeopleCode (Menu, Message, Component Interface…)
- Records
- Fields
- SQL Objects
- App Engines (every file under `app_engines/`: the program's definition, its SQL and its PeopleCode.
  Tim's decision: an App Engine is reviewed as one thing, so its PeopleCode is not in "other PeopleCode")
- HTML
- Pages
- Components
- Menus
- Portal (content references and folders)
- Permission Lists and Roles
- Integration Broker
- Other definitions
- Notes

The builder may merge or rename groups where the planner can't tell them apart. Empty groups aren't
shown.

**Group headers**

- A header shows the type and its counts: "App Classes · 24 · 6 ready · 3 waiting · 14 working ·
  1 applied". A zero count is left out.
- Groups can be collapsed, and "Select All in This Group" stays.

**Names**

- Use the display names that already exist: `ProgramKeys.Display`, `TextDefinition.Display` and
  `ManagedPlan.Display`, minus any leading type word, since the group says the type.
- For notes and other files, use the path relative to `.docs/` or the session folder.
- Record PeopleCode reads `RECORD.FIELD  Event`.
- The full path stays in the row's tooltip.

**Statuses and colours**

| Status | Colour |
|---|---|
| Ready | green |
| Ready · N warnings | amber |
| Waiting | red |
| Agent working… (and Agent working: note) | grey, italic, and the whole row greyed |
| Sent back | grey |
| You're fixing this | amber |
| Applied | blue |
| To read (notes) | default text colour |

**Summary line**

It replaces "50 changes: 50 pending (…)" with, for example: "50 changes · 14 ready to apply ·
5 waiting · 29 the agent is still working on · 2 applied".

### 7.4 The details pane

It replaces the read-only text box with a compact panel, as on the canvas's Details artboard:

1. A type tag and the readable name (plus "new" or "deleted").
2. **A headline**, coloured by state. Exactly one of:

   | State | Headline |
   |---|---|
   | Ready | "Apply will <first or main operation>", then up to about 3 bullet operations |
   | Ready with warnings | the first warning (with a "+N more" link when there are more) |
   | Waiting | "Waiting on <name>", with a **Select <name>** link when it's in the list |
   | Waiting on App Designer | "Close <kind> <name> in App Designer" |
   | Sent back | "Didn't compile / Apply failed, so it went back to the agent", with the error |
   | You're fixing this | "Failed twice: it's open in App Designer for you", with the error |
   | Agent working | "The agent is still working on this", with its progress note and how long ago |
   | Applied | "Applied <time>", noting whether it was read back as the agent wrote it or with changes |

3. One or two lines of explanation.
4. A footer with the agent's submit summary and ticket number.
5. **Full plan:** a link that shows today's full `ReviewItem.Details()` text, in an expander or a
   pop-up. Nothing is lost, it's one click away.

The diff toolbar and the diff stay as they are.

### 7.5 Session history (Applied items stay)

**Session start**

- Record the session's start commit in session state when Start Session (or the zip import that
  starts a session) takes its baseline.
- "This session" means since that commit.

**Which items show as Applied**

- An item shows as **Applied** if this session settled it through review:
  - read back after a save, as the agent wrote it or with changes;
  - or marked done.
- Rejected files and re-syncs of other people's saves (`ProjectRefresh` commits) are not included.
- Keep an explicit list of settled paths, each with its commit, ticket and outcome, in session state.
  Don't infer it from commit messages.

**Where they show**

- Applied items stay in their type group, with status Applied.
- A **Show applied** checkbox shows or hides them. It's on by default.
- A file can be settled and then changed again by the agent. It then shows once, as its current
  state (working or submitted). Its earlier applied history is reachable from the details pane, or
  shown as the base of the next diff; the builder picks.

**Diff for an Applied item** *(clarified after the builder check)*

- It runs from the file's content before the agent's first change in this session to the content read
  back from the database.
- The "before" is **not** the session start commit. Mid-session commits (`sync_project`,
  `ProjectRefresh`, rebaselines, conflict rebases) move a file's baseline, and a file may not have
  existed at the start commit at all.
- So each history entry stores its own "before": the baseline blob or commit the file had when this
  session first settled it.
- A later settle of the same file keeps that first "before", so the diff stays cumulative and leaves
  out other people's saves.

**Copy list**

- A button copies the changed objects as plain text, grouped by type with readable names, and says for
  each whether it's new, changed or deleted.
- It covers applied items, and pending ones too if "Show applied" is off. The builder may pick the
  simplest sensible rule and state it in the button's tooltip.

**What a session is: it lasts until End Session** *(decided by Tim after the builder check)*

- A session lasts until the developer clicks **End Session**. It carries on across AppRefiner and App
  Designer restarts and crashes.
- Its start commit, settled history, holds, failure counts and progress notes are kept in session state
  until End Session.
- When the session folder still has an unended session, **Start Session** asks:
  - **Continue this session:** keep the start commit and history, and sync as usual;
  - **Start fresh:** treat it as ended, then start a new one.
- End Session clears the session's history state. It doesn't delete files or the git history. The next
  Start Session records a new start commit.
- Today's leftover-changes flow (open review without syncing) fits inside "Continue". The builder
  reconciles the two so the developer gets one question, not two.
- Export to Zip and Import from Zip still work. Whether an import continues or starts a session follows
  the same rule.

## 8. Decided by Tim

- Only submitted files can be applied, gated on the content hash (option 1).
- Zip imports count as submitted. There's a developer-only Treat as Submitted override.
- The list is grouped by type (layout A).
- A failed Apply goes back to the agent once. After a second failure the developer fixes it.
- Applied items, with their diffs, stay visible for **this session only**.
- A session lasts until End Session, across restarts. Start Session offers Continue or Start fresh.

## 9. My calls, open to correction

- The `report_progress` tool, and its wording.
- Applied items stay in the main list behind Show applied. There's no separate history view.
- History excludes rejected files and re-syncs of other people's saves.
- The group order and the status colours above.
- Environment failures don't count toward the one retry.
- Returns are reported to the agent per file, straight away. They don't wait for the ticket to close.
- Zip-import and Treat as Submitted files, and failures that leave the database partly changed (a
  self-committed failure, a cycle failure or a stub), go straight to the developer.
- Each Applied entry stores its own "before". It isn't diffed against the session start.
- Open tickets from before this change count as not submitted.

Rulings from the final whole-branch review (binding):

- Apply is pinned to the content review showed, not only to "submitted now" (7.1).
- A change whose reviewed content moves is planned again before it can be applied, and Apply refuses a
  plan that isn't the one its confirmation listed, checked once before the Apply changes anything (7.1).
- A hold vouches for the content it was taken with; held items are left out of Apply All Ready and of
  follow-on rounds (7.1, 7.2).
- `tickets.json` and `session.json` are saved atomically; a file that doesn't parse is kept as
  `.corrupt` and ticket ids aren't reused; a file that can't be read is never saved over.
  The developer is told when that happens: the session window and review's status line say which file
  couldn't be read and that this session's submissions (or its Applied list, holds and notes) aren't
  saved, and keep saying it (in brief, before any other message on the line). End Session doesn't end a ledger that couldn't be read (the window can still be closed, which
  keeps it), and Start Session, a fresh start and a zip import are refused until it can be read.
- App Engines are their own group, PeopleCode included (7.3). Editor-apply failures aren't routed (7.2).

## 10. Left to the builder

- Where the new session state lives: hashes on `TicketFile`, a progress store, holds and failure
  counts, the session start commit and settled history.
- The mechanism for telling the agent "the developer is fixing this", and for the agent handing a file
  to the developer.
- How the details pane's "Full plan" is shown.
- Exact group membership, where the planner's types don't map cleanly.
- How to show a settled item that's changed again later.
- WinForms details. The window should keep today's look (dark header, flat buttons). Grouping can stay
  on the `ListView` groups the window uses today, or move to an owner-drawn list if collapsing and
  greyed rows need it.
- Tests in `AppRefiner.ApplyHarness/` covering:
  - the gating states (submitted, changed since submit, none);
  - zip import and Treat as Submitted creating tickets;
  - the one-retry flow, with environment failures not counting;
  - the hold blocking `submit_changes`;
  - settled history across a resubmit.
