# Applying PeopleCode through %Metadata

Date: 2026-12-10. Branch: `project-exploration`.

## Why

In the code assist review window, a PeopleCode change is applied by pasting it into an App Designer editor, and the
developer saves it there. Two problems came out of real use:

1. **A new class takes two passes, in an order nobody explained.** The first Apply runs the `%Metadata` program that
   creates the package and the empty class (`AppClassChanges`); the item then comes back as Ready, and a second Apply
   pastes the code. The developer has to discover that, and apply things in dependency order themselves.
2. **"Ready" isn't true when the code refers to a class that doesn't exist yet.** The reference check only warns ("It
   can go in now"), but PeopleCode doesn't compile with a missing class import. Worse, if the missing class is in the
   same package, it can become impossible to save: App Designer saves every unsaved program in the package together, the
   first one fails to compile, and the whole save is abandoned. The way out is removing the code, saving, and putting it
   back.

The fix the developer asked for: Apply saves the program through `%Metadata`, and only when that fails does the code go
into the editor for the developer to fix.

## Goals

- One Apply per PeopleCode change, for **every** PeopleCode program kind (app classes, record, component, page and
  others). A new class is created and its code saved in the same Apply.
- Ready means it will save. A change that needs something another pending change creates waits for it; a change that
  needs something nothing will create is a problem.
- Apply All Ready (and applying a multi-selection) applies in dependency order, so the developer doesn't sequence it.
- When the code doesn't compile, the developer lands in the editor with the code in place, the error selected and the
  compiler message shown.

## Non-goals

- No direct SQL writes (standing rule): saves go through `%Metadata` only; the programs may only `SELECT`.
- No change to how definition (non-PeopleCode) changes apply, or to PeopleCode deletes (already `%Metadata`,
  `ProgramDeletion`).
- Not trying to fix code: a compile failure goes to the developer.

## Anti-goals

- Never overwrite work the developer has open in App Designer, and never let an open editor silently overwrite an applied
  change afterwards.
- Never mark something Ready that App Designer can't save.

## Verified facts this rests on

All on EP92U058 (PeopleTools 8.63.04), 2026-12-10.

- `PeopleCodeProgram` save (PcRun, rolled back, app class programs): `CreateDefn()`, set the key as
  `ObjectID#n#` / `ObjectValue#n#` pairs (app class: 104 package, 107 class, 12 `OnExecute`; subpackages add 105/106),
  then `UpdateProgram(text, &msg, &start, &end)`, then `SaveNewDefn()`. Existing program: `GetDefnToUpdate(Key(...))`,
  `UpdateProgram`, `UpdateDefn()`. Stores `PSPCMPROG` (compiled), `PSPCMTXT` (source) and `PSPCMNAME` (references).
  (Record field programs were verified the same way on 8.61 in November, including that App Designer opens and saves
  the result normally and `PSVERSION` moves as for an App Designer save.)
- `UpdateProgram` compiles. On failure it returns False, `&msg` is the compiler text (e.g.
  `Package ZZ_ARPC:Missing not found. (2,90)`, `Syntax error: expecting expression. (2,42)`), and `&start`/`&end` are
  1-based character offsets into the submitted text (for a missing import they span the class name). Nothing is saved.
- A missing **class or package** import fails to compile. A missing **record** (`CreateRecord(Record.X)`) compiles.
- **Inside App Designer** (AppRefiner `ExecPeopleCode`, `CommitOnOk | PatchMode`, one run per step, the same way separate
  Applies run): create package and two classes, save class A's code, then save class B importing A: B compiled and
  saved. Cleanup through `%Metadata` left nothing behind. (Command: `Debug: Metadata - PeopleCode Save Test`.) In PcRun
  the compiler never saw a package `%Metadata` created; that is a PcRun quirk and doesn't apply here.

## Approaches considered

1. **%Metadata first, editor as the fallback (chosen).** The developer proposed it. Saves one program at a time, so
   App Designer's save-all-in-package trap can't happen; creating a class and saving its code become one step; failures
   still reach the developer with the compiler's own message.
2. **Keep the editor, fix ordering and readiness only.** Fixes the misleading Ready, but the save itself can't be
   automated, so the two passes stay and the package trap remains whenever the order goes wrong.
3. **Save through App Designer's own save driver.** Would match App Designer exactly, but it's the save-all-in-package
   path that causes the trap, and driving it is fragile.

## Decided behaviour

### Apply

- Applying a PeopleCode change saves the program through `%Metadata` in App Designer, with `CommitOnOk | PatchMode`
  like the other definition changes. For a new class it is two runs inside the one Apply (my call): first the
  package/class steps `AppClassChanges` builds today (committed), then the program save. So a compile failure still
  leaves the empty class in place, and the editor fallback has something to open (it's what Apply leaves today).
- New classes and new programs are inserted into the open project, as other created definitions are (my call; today a
  new class isn't).
- **A class's packages go into the project with it** (the developer's rule): whenever a class is added to the project,
  its own package and every parent package up to the root are added too, skipping any already in the project. A project
  holding a class without its packages fails to import when copied to another database, a long-standing PeopleSoft
  trap. The same holds for any package AppRefiner adds on its own (a new subpackage brings its parents).
- PeopleCode changes join the definition-change confirmation ("Apply ... to the database now?"): they are saved, not
  unsaved editor changes. The list of operations names each program.
- On success the program is read back from the database and recorded in the session the same way other applied
  definitions are (the file is settled; the session's git history records it). The item is done, not "applied, waiting
  for a save".
- On a compile failure: nothing was saved; the code goes into the App Designer editor as today (`EditorApplier`), with
  the reported range selected and the compiler message shown in the review window. The item is then "applied
  (unsaved)" and the existing save read-back takes over when the developer saves.
- Any other failure (the run itself failed, a save returned False) is reported like other definition failures; nothing
  goes to the editor.

### Readiness

- **The program is open in an App Designer editor:** Waiting, "close it in App Designer first". AppRefiner can list
  open definitions (`AppDesignerProcess.GetOpenDefinitions`). The item becomes Ready when the editor is closed: on the
  window's next check (focus or Check Again) at the least, automatically if there's a reliable signal.
- **The code refers to a class or package that doesn't exist:**
  - another pending change in this session creates it: Waiting on that change ("apply X first"), like definition changes
    wait today;
  - nothing pending creates it: a problem (can't apply), naming the class.
- **The code imports a class that a pending change edits** (it exists, but the code may use what the edit adds): Waiting
  on that change too (my call: cautious and simple, no member-level analysis).
- **Classes that import each other** (A uses B's members and B uses A's, both pending): neither waits on the other
  forever. The whole cycle is Ready together once nothing outside it is pending, and is applied as one unit (see
  Cycles below).
- **Other missing references** (records, fields and the rest): unchanged, a warning. A missing record compiles; it only
  fails when run.
- The existing stale-baseline check still applies: if the program changed in the database since the agent's copy, the
  change goes back to the agent. This is also what protects edits the developer saved when closing an editor.

### Order

- Applying several changes (Apply All Ready, or a multi-selection) applies what's Ready, plans again, and keeps going
  while applying made more changes Ready (my call), so definitions go before the code that uses them and a class before
  the classes that import it, without the developer sequencing anything. A change whose dependency failed is not
  attempted. One confirmation covers the whole batch, listing what's Ready now and what will follow.
- App Engine PeopleCode stays Manual, as today (the developer's decision): it's deferred until App Engine programs
  themselves are handled through `%Metadata`. "Every kind" means every kind applied through the editor today.
- A compile failure that goes to the editor stops nothing that doesn't depend on it.

### Cycles: classes that import each other

Applied automatically with a stub (the developer's decision: it's how a developer resolves it by hand today). For a
cycle A ⇄ B (longer cycles the same way):

1. Any new class in the cycle is created empty first (the package/class run), so every import resolves.
2. B is saved as a **stub**: its new declarations (class header, member and property declarations, method signatures)
   with empty method and property bodies. The stub only needs A to exist, not A's members, so it compiles.
3. A is saved in full (B's members now exist).
4. B is saved in full.

With longer cycles, stub every class but one, save that one in full, then the rest in full. Which class gets stubbed is
the builder's choice (fewest stubs; the class with the fewest member uses of the others is a fine tie-break).

If a step fails, no class is left as a stub: a stubbed class is put back to what it was before the Apply (its database
text for an existing class; the empty class for a new one), and the class that failed goes to the editor with its
compiler message as for any compile failure (my call). If even a stub doesn't compile (its declarations are wrong), the
stub's class goes to the editor and the rest of the cycle isn't attempted. The review window says plainly that these
classes were applied as a cycle, and which one used a stub.

## Left to the builder

- How the program-save `%Metadata` program is built (a template beside `apppackage-helpers.pcode` is the obvious home),
  and how the new-class case composes with `AppClassChanges`.
- Building the key for every program kind from `ProgramKeys` (the generic `ObjectID#n#` / `ObjectValue#n#` pairs).
  App class and record field are verified live; before calling the work done, verify at least one component-level
  program and one page program live (extend the debug command), and one subpackage class.
- Mapping the compiler's offsets to the editor selection (they're offsets into the text that was submitted, so submit
  exactly the file's text, with the line endings normalised the same way the editor will hold it).
- How "open in an editor" is detected per program kind (`GetOpenDefinitions` gives definitions; decide whether an open
  component, record or package counts as the program being open, erring on the side of Waiting).
- What text is recorded after the read-back (whatever the database now holds for the program).
- Building the stub: AppRefiner's own PeopleCode parser gives the class's declarations and method spans, so the stub is
  the declaration section plus each method/get/set with an empty body. Verify live (extend the debug command) that a
  stub with a value-returning method and an import of an empty class compiles, and the A ⇄ B sequence above saves both.
  Whether the cycle can run as one `%Metadata` run (rolling back on failure, so no restore step) depends on whether the
  compiler sees programs saved earlier in the same run; try it, and fall back to separate runs plus the restore.
- Finding the package chain for the project insert, and how to tell a package is already in the project (the project's
  item list from the hook).
- Harness tests (offline) for: readiness of open-editor, missing-class pending and missing-class problem cases; the
  dependency ordering; cycle detection and the stub/save order; the stub text; the package chain added to the project
  for a class in a subpackage; the program text built for new and existing programs of each kind.
