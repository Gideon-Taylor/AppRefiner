# Source control for PeopleSoft: design

**Date:** 2026-12-29
**Status:** Draft for review
**Covers:** repository setup and import, product ownership, work sessions, commits and project manifests
**Later specs:** release builder, pull request integration and CI checks
**Mockups:** https://claude.ai/artifact/61ULjGC9vt7eTdEDYWa6kP

## Summary

An AppRefiner plugin that gives a PeopleSoft team feature branches, pull requests and a history to
go back to, while everyone keeps working in one shared development database.

Git holds one copy of each definition, grouped by product for teams that have products. App Designer projects are stored as
manifests: lists of items, not copies of them. AppRefiner reads definitions from the database and
commits them; developers keep working in App Designer as they do today.

## Principles

1. **The database is the working copy.** A branch records work. It doesn't isolate it.
2. **`main` holds approved work.** Merging changes nothing in the database. Until a merge, `main`
   still has the previous code, which is what makes going back possible.
3. **Everything on `main` existed in the database.** An object changed on two branches is never
   text-merged; its current version is read from the database.
4. **Source control never writes to the database itself.** Restoring goes through the App Designer
   editor, or through Code Assist when it's installed.
5. **One object, one place.** Each object is stored once. If the team has products, that's in exactly
   one product's folder.

## Decisions

| Topic | Decision |
|---|---|
| Target | Shared development database. One database per developer is out of scope |
| Products | Optional. Without them, the repository is one body of work with no product folders |
| Repository | One main branch per development database, one folder per product if there are products. A repository can hold one database or several |
| Branches | The database's main branch (`main` in this document, but any name) and `feature/<DB>/<PROJECT>` |
| Versions | Git tags per product: `is_aw/26.04` |
| Ownership | The folder an object is in. Rules only place objects that aren't in the repo yet |
| Projects | `projects/<NAME>.yaml`, with no commit IDs |
| Changes to another product | Allowed without extra approval. Recorded, so packaging accounts for them |
| Differences found at session start | One decision per object, with a sensible answer preselected |
| First import | The whole database, for all configured products, by AppRefiner itself. Pivet isn't needed |
| Delivered objects | Not tracked unless the developer says so. Teams that customize them can track every changed one |
| Database identity | The database name |
| Database access | The SQL proxy only. No direct connection is needed or used |
| Team setups | A released-code database, product packages and version tags are all optional |
| Session folders | One git worktree per session |
| Generated content | Removed from sync files, replaced by lookup tools |
| Code Assist | Optional. Source control works without it and uses it when present |

## Repository

```
apprefiner.yaml
common/
  records/ app_packages/ message_catalog/ ...
is_aw/
  records/ pages/ ...
projects/
  AW_NEW_APPROVAL.yaml
```

Below a product folder, the layout is Project Sync's. Files are stored exactly as written
(`.gitattributes`: `* -text`), so line endings never show as changes.

### Several databases in one repository

A team can give each database its own repository, or keep them all in one with a main branch each:

```
hrdev    <- feature/HRDEV/HR_NEW_HIRE
fsdev    <- feature/FSDEV/AP_VOUCHER_FIX
```

Everything in this document that says `main` means the main branch of the session's database.

- **Choosing it.** Setup asks for the repository and the main branch. Connecting to a finished
  repository offers the branches whose `apprefiner.yaml` names the signed-on database.
- **Configuration belongs to the branch.** Each main branch has its own `apprefiner.yaml`, so each
  database has its own products and rules. AppRefiner refuses to start a session, commit or import
  when `database:` isn't the signed-on database.
- **Branch names always include the database,** so projects with the same name don't clash and a
  second database can be added later without renaming anything.
- **Sessions only look at their own database's branches** when checking for other people's work.
- **Tags are shared by the whole repository.** With several databases they start with the database
  name, `HRDEV/is_aw/26.04`, set by `tag_prefix:` in `apprefiner.yaml`.
- **Main branches are compared, never merged into each other.** A merge would move nothing between
  the databases, so the branch would claim code its database doesn't have. It would also bring over
  the other database's `apprefiner.yaml`. Code moves by project migration, as it does today.
- **Existing Pivet repositories** can be used. Pivet is being changed, as separate work, to write the
  same folders and files as AppRefiner. A branch already in that layout can become the database's
  main branch and keep its history: setup adds `apprefiner.yaml`, and the import commits only real
  differences. A branch still in Pivet's old layout needs one commit that converts it, and history
  is hard to follow across that commit.
- **The two tools must agree** on product folders, file names and file contents, or each will undo
  the other's formatting. `format` in `apprefiner.yaml` covers both. Once a database uses sessions,
  Pivet shouldn't also commit to its main branch, because that would put unreviewed work there.

### apprefiner.yaml

```yaml
format: 1
database: ISDEV1
released_database: ISMASTER      # optional: a master copy, or production
tag_prefix: ''                   # optional: 'ISDEV1/' when the repository holds several databases
products:
  common:
    name: Common
    prefixes: [IS_CO]
    messages:
      - { set: 30000, from: 1, to: 999 }
  is_aw:
    name: Approvals
    prefixes: [IS_AW]
    messages:
      - { set: 30000, from: 1000, to: 1499 }
      - { set: 30000, from: 3200, to: 3299 }
    depends_on: [common]
```

- **Message ranges.** Products normally share one message set and own ranges of numbers in it. A
  product can have any number of ranges, in one set or several.
- **Checks when saving:** no overlapping ranges, no prefix used by two products, no unknown or
  circular dependency. One prefix may extend another (`IS_AW` and `IS_AWX`): the longest wins.
- **`default: true`** on one product makes it own whatever matches nothing, for a team that has
  products and also customizes delivered objects.
- **`format`** is the file format version. An AppRefiner that writes a different format refuses to
  commit and says which side to upgrade. Upgrading is its own commit, touching no real changes.
- Rules are read from the session's branch. Changes to them go through a pull request.

### Without products

Many teams don't have products: a university with its own pages and changes to delivered ones, or a
database for building one application. Their `apprefiner.yaml` has `track:` instead of `products:`:

```yaml
format: 1
database: CSDEV
track:
  prefixes: [UX_]
  customized: true               # also delivered objects someone here has changed
  messages:
    - { set: 21000 }             # a whole message set
```

- Files sit at the top of the repository: `records/`, `pages/`, `projects/`.
- An object is tracked if it's already in the repository or matches any `track:` rule. The
  "Who owns an object" rules don't apply. For anything else, the only question is **Track** or
  **Reference only**.
- **`customized: true`** finds objects whose last update wasn't by `PPLTOOLS`, whatever their name.
  It can pick up too much, because delivered fixes can leave other user IDs, so the wizard shows
  the matches by type and user ID and lets the developer leave out user IDs. Types that don't store who updated them
  are matched by prefix only.
- Manifests have no `product:`. Version tags are optional and have no product: `26.04`.
- Windows don't mention products anywhere: no grouping, column, dependency or cross-product note.

`products:` and `track:` can't both be used. **Adding products later** is one commit that moves files
into product folders. Git follows the moves, so object history continues.

### Project manifest

```yaml
project: AW_NEW_APPROVAL
product: is_aw
description: Add a director approval step for large requests
items:
  - { type: 0, name: Record, keys: RECORD.IS_AW_REQ, action: copy }
  - { type: 0, name: Record, keys: RECORD.JOB, action: copy, tracked: false }
```

- `type` and `keys` are the project item's own values, in the text form `LiveProjectKeyText`
  already writes and parses. `name` is for readers.
- Items are sorted, so adding one changes one line.
- `action: delete` marks an item whose definition should be removed.
- `tracked: false` marks an item that's only in the project for reference.
- An item AppRefiner can't export is listed with `product:` and `exported: false`, so it isn't
  forgotten when packaging.
- **Changes to other products** aren't stored separately. They follow from which folders the
  project's objects are in, so they can't go out of date.

The commit holding the manifest also holds every file, so the pair is the project as it was. A
manifest can't contain its own commit ID, and squash merges change IDs.

## Different team setups

AppRefiner is public, so none of these can be assumed:

| Setup | Released code comes from | A release is |
|---|---|---|
| Products, with a master copy | The master database | A tagged package per product |
| Client with development and production | Production | A migration, tagged by name or date if wanted |
| Custom work and changes to delivered pages, no products | Production, if there is one | A migration, tagged if wanted |
| One application in its own database, no products | Wherever it's released from, if anywhere | The whole repository, tagged `26.04` |
| One development database | Nowhere; history starts at the import | Whatever the team tags, or nothing |

Products and version tags are both optional, separately from each other.

## Who owns an object

This applies only when there are products. First match wins:

1. **Already in the repository:** its folder, on this branch or `main`.
2. **Part of another object:** its parent's product. Record PeopleCode, indexes and translate
   values follow their record or field.
3. **Message catalog entry:** the product whose range contains it.
4. **Longest matching prefix,** using Project Sync's matching, which already handles `FUNCLIB_`,
   `WEBLIB_` and `PT_RTE_CFG_` names.
5. **The `default` product,** if there is one.
6. **Ask.** An object last updated by `PPLTOOLS` suggests "reference only". Anything else suggests
   the project's main product.

The answer to 6 is remembered because the file is committed to that folder. **Move to Product...**
moves an object's files, and the pull request shows the move.

Two branches can place the same new object in different products. Session start, commit and
"Update from main" all check for an object in two folders and report it.

## Setup wizard

One person runs this once per database. Everyone else connects to the finished repository.

1. **Repository.** Address and local folder. The remote must be empty.
2. **What to track.** First: *"Do you maintain more than one product in this database?"* **No** is
   preselected, and asks only for prefixes, message sets and whether to include customized
   delivered objects. **Yes** asks for each product's name, folder, prefixes, message ranges and dependencies.
   AppRefiner suggests prefixes it finds, and shows how many objects each rule matches.
3. **Known exceptions.** Objects the team maintains that match no rule. They can be typed in,
   or taken from a past release project: choose `IS_AW_26_03` and AppRefiner lists its items that
   match no rule. These aren't written to `apprefiner.yaml`; after the import, their folder
   records them.
4. **Import.** Say where released code is, if anywhere, enter versions if the team uses them, and
   review counts by type, and by product if there are any.
5. **Result.** Counts, anything that couldn't be exported, then push.

### The first import

With a released-code database, two passes make two commits:

1. **Released code,** from the master or production database. Tagged with each product's version, if
   the team uses versions.
2. **The development database** as it is that day.

The first commit is the released code to go back to. After the second, `main` matches development, so
sessions aren't flooded with old differences. Everything changed since the release still shows up in
the next one, because it's compared with the first commit.

Pass 2 is the one time unreviewed work goes to `main`. The commit says so.

Without a released-code database, only pass 2 runs. History starts there, and code from before the
import can't be recovered from the repository.

Each database is read through an App Designer signed on to it. For pass 1 the wizard asks the
developer to open App Designer on the released-code database, and waits until AppRefiner sees it.

### Listing a whole database

AppRefiner can export any definition but can only find them through a project. This needs a new
**definition catalog** in `AppRefiner.Core`: for each supported type, a query that lists every
definition with its keys and, where stored, who last updated it.

- The listing queries are written for `SqlProxyDataManager` only. The proxy allows only static SQL,
  so each type has a fixed query; products are matched in C#.
- The catalog returns ordinary project items, so the existing handlers export them unchanged.
- Message entries are listed by the configured ranges.
- Pivet's `DefinitionKinds` is a useful reference for which table lists each type.
- One failed definition is reported and doesn't stop the rest.

### Showing progress

Measured on ISDEV1 through the SQL proxy: 10,275 definitions of six types in 136 seconds, with App
Designer responsive throughout (`docs/superpowers/notes/2026-12-29-source-control-experiments.md`).
Proxy queries still run on App Designer's main thread, so a slower database may make it sluggish.
That's acceptable as long as it never looks like a crash:

- The wizard says beforehand that App Designer may be slow, and to save open work first.
- All import work runs off AppRefiner's UI thread.
- The progress window shows the pass, the current type and object, counts done and total, time
  elapsed, and an estimate once there's enough to base one on.
- If one query takes long, the window says it's still waiting for App Designer and for how long.
- **Pause** and **Stop** take effect after the current query. A stopped import continues where it left
  off; finished types aren't read again unless they've changed.
- Definitions are read one at a time. Batching isn't worth its complexity at the measured speed.
- A listing that reaches the proxy's 10,000-row limit is read again in key ranges.

The same window is used for any other long read, such as exporting a large project at session start.

## Work sessions

### Starting

1. Require a saved, named project. An unsaved one is explained and the developer saves it.
2. Fetch, then export every item in the project.
3. Classify each item whose export differs from `main`:

| Finding | How it's recognized | Preselected answer | Other answers |
|---|---|---|---|
| In another open branch | Identical to its version on another `feature/<DB>/*` branch | Build on that branch | Treat as mine; leave out |
| Changed, never committed | No branch has this version | Send to `main` as its own PR | Treat as mine; leave out |
| Not in the repository | No file for it | From the ownership rules | Any product; reference only |

4. Create `feature/<DB>/<PROJECT>` from `main`, in a new worktree. Merge in each branch chosen under
   "Build on that branch", and each new branch made for a separate PR. The developer's diff then
   shows only their own work once those merge.
5. Record the session.

If nothing differs, step 3 is skipped and the session just starts. If the branch already exists,
the developer can continue it.

**"Leave out"** is remembered for the session: the object isn't committed, and the commit window
keeps listing it as left out.

### While working

The session window shows changed objects and the last commit. AppRefiner already tells plugins
about saves and project changes, so it can also warn:

- **You saved X, but it isn't in the project.** Offers to add it.
- **Someone else saved X** during the session, shown at the next check.

### Committing

1. Export the project's items again. Unchanged definitions are skipped using the version checks
   Project Sync has.
2. Show changes by product, with a diff and these flags:
   - needs an owner
   - last saved by someone else since the previous commit
   - belongs to another product: *"IS_AW will need a Common release that includes this"*
3. The developer picks objects, writes a message and commits. Pushing is on by default.

The commit contains the chosen files and the manifest. AppRefiner writes from what it exported and
showed. If an object changed in the database after the window opened, it's re-read and shown again
before it can be committed.

- **An item removed from the project** leaves the manifest. Its file stays. If this branch had
  changed that file, AppRefiner asks whether to keep the change or go back to `main`'s version.
- **An object no longer in the database** becomes a deletion, after confirmation.
- **Hand edits in the worktree** aren't supported. They're reported, never silently overwritten.

When Code Assist is installed, its ticket summaries are offered as the commit message.

### Update from main

Fetches and merges `main`. For any object changed on both sides, AppRefiner takes the version now in
the database rather than merging text. In a shared database, that version already contains both
people's saves. The developer sees which objects this applied to.

A git host can still text-merge two branches itself. The setup page recommends turning on the
host's "branch must be up to date" rule to prevent that.

### Finishing and abandoning

**Finish** checks that everything is committed and pushed, then removes the worktree.

**Abandon** first lists the objects still changed in the database, and offers to undo them (below).
It closes the session only after the developer confirms, and deletes no remote branch without asking.

## Going back to an earlier version

**Object History** shows an object's commits and tags, and compares any version with the database.

| | With Code Assist | Without it |
|---|---|---|
| PeopleCode, SQL, HTML | Apply directly | Load into the editor, unsaved |
| Other types it supports | Apply directly | Show the differences to change by hand |
| Types it can't apply | Show the differences | Show the differences |
| Objects new in this work | Delete, where supported | Listed to delete by hand |

- Code Assist first returns a plan: what it can apply, and why not for the rest. Nothing runs until
  the developer confirms that plan.
- The plan is tied to the version it was built from. If someone saves the object meanwhile, that
  object is refused and shown again.
- Objects someone else also saved are never preselected.
- Afterwards, AppRefiner re-reads each object and reports what doesn't match the target version.

## Plugins working together

Plugins can't see each other today. `IPluginHost` gains:

```csharp
IReadOnlyList<PluginInfo> Plugins { get; }              // name, version
void Provide<T>(T service) where T : class;             // called in Initialize
T? Find<T>() where T : class;                           // null when nobody provides it
```

Shared interfaces live in `AppRefiner.Core`, so neither plugin references the other. Typed
interfaces are used rather than named commands with loose arguments, so a mismatch is a build error.

- Plugins load in no fixed order, so `Find` is called when the feature is used, never in
  `Initialize`.
- Only one plugin can provide a service. A second is logged and ignored.

The first service, provided by Code Assist:

```csharp
public interface IDefinitionApplier
{
    Task<ApplyPlan> PlanAsync(AppDesignerProcess target, IReadOnlyList<DefinitionChange> changes, CancellationToken ct);
    Task<IReadOnlyList<ApplyOutcome>> ApplyAsync(ApplyPlan plan, CancellationToken ct);
}
```

`DefinitionChange` holds an item, its files as they should be (none means delete), and its files as
they are now. `AppDesignerProcess` is a WinForms-side type, so Core needs a small handle for it.

**Work in the private repository:** `PlanAsync` and `ApplyAsync` wrap Code Assist's existing applier. It
runs on a throwaway folder whose baseline is what the database has now, and needs no Code Assist
session. This was tried live and worked without changing the applier
(`docs/superpowers/notes/2026-12-29-source-control-experiments.md`). Still needed:

- Results written for source control, not for Code Assist's agent.
- A definition that's deleted is also taken out of the project, or the developer is told to.
- A deletion is only planned for something known to be new in this work, never just because it's
  missing from the target version.

## Generated content leaves the sync files

**Rule: a file holds only what its own definition stores.** Otherwise editing one object changes
other objects' files. Values that are read-only but stored, such as `owner_id` and the undecoded
fluid codes, stay.

| Content | Change |
|---|---|
| Page `used_by`, `embedded_in` | Remove; `find_usages` |
| Component `structure`, `subpages`, `secondary_pages` | Remove; `get_component_structure` |
| Page `layout.txt` | Remove; `layout_page` |
| Service `operations`, operation `security` | Remove; `find_usages` |
| Access group `trees`; tree group `description`, `granted_to` | Remove; `find_usages` |
| Record `peoplecode` list; App Engine `sections`, `peoplecode` lists | Remove; the files are alongside |
| Record field `type` | Remove; it belongs to the field |
| Page label text that comes from a field or message | Remove; keep where it comes from |
| Query `.sql` | Keep, for review |
| Message and document generated schemas | Decide when checking each handler |

Every handler is checked against the rule before phase 1 ends; this list comes from the schemas and
the apply limitations.

The lookups go in `AppRefiner.Core` and read the database, so they also cover objects outside the
project. Code Assist exposes them as tools. **They ship, and the agent guide changes, before the
content is removed.** `find_usages` for a page returns component and scroll level, as `used_by` does.

## Files and project items

Each file must map back to exactly one project item, without a stored index that every branch would
conflict over. `AppRefiner.Core` gets one two-way mapping used by sync, source control and releases.

- `SyncPaths.Segment` replaces characters Windows doesn't allow with `_`, which can't be undone.
  Those characters will be escaped instead.
- Names that differ only by case would collide on Windows. The first in character order (upper case
  first) keeps its name and the other gets its first differing letter as `%XX`: `BUYER.yaml` and
  `B%75yer.yaml`. A name a folder already has stays. Pivet uses the same rule.
- Indexes, translate values and similar items are stored in their owner's file and map to it.
  Turning a change inside a file back into such an item belongs to the release builder.
- The first import proves the mapping: every definition goes from item to file and back.

## Code structure

| Part | Contents |
|---|---|
| `AppRefiner.Core` | Definition catalog, file mapping, usage lookups, plugin service interfaces, repo mode for the sync engine |
| `AppRefiner.SourceControl.Engine` (new) | Configuration, ownership, manifests, git, sessions, classification. No UI, so it's testable and can run in CI later |
| `AppRefiner.SourceControl` (new) | The plugin: commands, windows, wizard |
| `AppRefiner` | `Provide` / `Find`; the project-changed event passed to plugins |
| Code Assist (private) | `IDefinitionApplier`; the new lookup tools |

**Repo mode** differs from today's sync in three ways: files go under the owner's folder, items that
leave the project aren't moved to `.refs/`, and nothing is written under `.apprefiner/`. Code Assist
keeps its own folder and its own local git repository. The two meet only in the database.

**Git:** LibGit2Sharp for reading history and committing. The installed `git` for clone, fetch, push
and worktrees, so saved sign-ins, proxies and client certificates work. Git for Windows becomes a
requirement of this plugin.

**Stored on each computer:** database to clone folder and main branch, and open sessions (project, branch, worktree,
starting commit, left-out objects). Deleting this loses no work.

## When things go wrong

| Problem | Behavior |
|---|---|
| No network, or push refused | The commit stays local, and the session window shows it isn't pushed |
| One definition fails to export | Reported. It can't be committed; the others can |
| App Designer closes | The session stays open and reattaches to the project |
| AppRefiner closes during a commit | Git commits are all or nothing. The next start re-reads the state |
| Worktree folder deleted | Recreated from the branch. Uncommitted work is still in the database |
| Project renamed | The session asks whether it's the same work |

## Testing

- **Engine tests, no database:** ownership order, message ranges and overlaps, manifest round trip,
  each kind of finding at session start,
  no products, adding products later, a single product with no tags, two databases in one repository, "Update from main" with an object changed on both sides,
  and the same object in two products. These use temporary git repositories.
- **Mapping tests:** every type, including names with escaped characters.
- **Stable output:** exporting twice gives identical files. Editing one object changes only that
  object's files.
- **Live checks in ISDEV1:** a full import with and without a released-code database, a session from start to finish with two developers on
  one object, and undoing an abandoned project with and without Code Assist.

## Order of work

1. **Try the unknowns:** done 2026-12-29. Both worked; see the results note.
2. **Core:** definition catalog, file mapping, usage lookups and tools, then the content removal.
3. **Plugin services:** `Provide` / `Find`.
4. **Setup:** configuration, wizard, import.
5. **Sessions:** start, classify, commit, push, update, finish.
6. **Going back:** history, loading into the editor, abandon, then Code Assist apply.

## Not in this design

Release projects and packaging, pull request creation, CI checks, building project files outside App
Designer, configuration data, and applying changes to other databases.

The **release builder** will need two things from this one: which projects changed other products, and
which objects in ISDEV1 have changes that aren't on `main`. Both can be worked out from the
repository and the database, so nothing extra is stored now.

## To confirm

- Where a repository holds several databases, are they separate applications (HR, Finance), or stages
  of one (development, test, production)? Sessions only apply to databases people develop in. A test
  or production branch would be updated only by importing that database, which isn't designed yet.

## Assumptions

- Where there's a master database, it holds the latest release of every product.
- The plugin is part of the public AppRefiner repository. Only the Code Assist side is private.
