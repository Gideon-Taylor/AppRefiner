# Pages, components, menus and content references from code assist (design)

Status: design, 2026-12-11. The whole chain was built by hand-written %Metadata programs on EP92U058 (8.63.04) and
worked in PIA (see "Live spike"). Nothing in AppRefiner is built yet.

## Intent

The next demo shows the agent doing a complete piece of classic PeopleSoft development in one go: a page with a
button that does something when clicked, the component and menu that hold it, a content reference that puts it in
navigation, and the page access that lets a user open it. Everything is applied from the review window, with no
manual step in App Designer or PIA.

The demo is the reason now, but each piece has to be useful by itself: adding a field to an existing page, adding a
page to a component, moving a content reference, deleting a menu.

### Goals

- Add, edit and delete these definitions from the files project sync already writes (user decision: all three
  operations, all four kinds):
  - classic (non-fluid) pages: `pages/<PAGE>/page.yaml`;
  - components: `components/<COMP>.<MARKET>/component.yaml`;
  - menus: `menus/<MENU>/menu.yaml`;
  - content references: `portal_registry/<PORTAL>/<FOLDER>/.../<CREF>.yaml`.
- The agent gives control positions and sizes (user decision). The page file becomes something the agent can lay
  out a page with, not only read.
- Permission list page access (`pages` in `permission_lists/<CLASS>.yaml`), which is refused today, becomes
  writable, because a component nobody can open isn't a finished piece of work.
- Together with what already works (fields, records, record-field PeopleCode, permission lists), the agent can go
  from nothing to a page in PIA whose button runs its PeopleCode.

### Non-goals

- Fluid pages and fluid components (`fluid: true`), tiles, homepages. Their files stay read-only and an edit is
  refused.
- Portal folders (`_folder.yaml`). New content references go under an existing folder. (A later addition: the
  manager is the same, `PortalRegStructDefn` with RefType F.)
- Component interfaces, page PeopleCode beyond what the PeopleCode apply already does, menu item PeopleCode,
  component PeopleCode beyond the PeopleCode apply. (Record-field and component PeopleCode `.pcode` files already
  apply; this design doesn't change that path.)
- Renames, and Save As.
- Fonts, colours, style classes, and the long tail of page field properties (see "What a control carries").

### Anti-goals (failures even if it works)

- **Any direct SQL write.** Every change goes through %Metadata in App Designer, as for every other managed kind.
- **An edit that loses what the file doesn't show.** A delivered page has many properties per control that the
  file leaves out. Editing one control, or adding one, must leave everything else on the page exactly as it was.
- A second format the agent writes but never reads. The agent writes the same file sync gives it.
- A "demo component" tool or bundle that only fits the demo.
- An Apply that leaves a modal error box in front of the developer. Every condition known to raise one is checked
  while planning, and the item is refused with a message instead.

## Constraints

- Saves run in App Designer through the existing ExecPeopleCode path (`ManagedApplier`), one program per review
  item. That is already one definition per run, which the self-committing managers need (below).
- No SQL writes; lookups only, filtered on key columns (the SQL proxy returns one phantom empty row for no match).
- Tools version: verified on 8.63.04 only. The result message doesn't claim more.
- PeopleCode in generated programs: functions before main-line statements; variable names are case-insensitive
  (a local `&f` collides with a global `&F`).

## Live spike (2026-12-11, EP92U058, committed)

A hand-written chain (`861/docs/metadata/templates/ui-chain-create.pcode`) created, entirely through %Metadata:
derived record `ZZ_D2_WRK` (DESCR100, SAVE_PB), page `ZZ_D2_PG` (an edit box and a push button), the button's
FieldChange, component `ZZ_D2_CMP.GBL`, menu `ZZ_D2_MENU`, content reference `EMPLOYEE/ZZ_D2_CMP_GBL` under
`PTACM_UTILITIES` with ALLPAGES security, and an ALLPAGES page-access row. In PIA the page rendered and the
button's FieldChange filled the edit box. Full findings: `861/docs/Metadata-Research.md` §11.

What it showed, and what each fact means for the design:

| Fact (verified live) | Design consequence |
|---|---|
| `PageDefn` SaveNewDefn / UpdateDefn always return False, even when the rows were written (also for an unchanged update of a delivered page) | A page Apply never trusts the return value. It reads the page back and compares it with the file; that comparison is the success test. |
| Page and content reference saves commit the whole open transaction | No rollback for these two kinds. Planning must catch every failure it can before running; a failure after the save reports "changed the database" (`ChangedDatabase`). |
| Editing an existing component page row or menu item needs the row's `Status` set (1 or 2); without it the edit is silently dropped. Adding and removing rows works without it. | The generated programs set Status on every edited child row. |
| `ComponentDefn` DeleteDefn first crashed PcRun. Cause: the delete looks up `PSADSDEFN` through `psads.dll`, which PcRun hadn't preloaded (its bare late `LoadLibraryA` calls fail with 126). With it preloaded, DeleteDefn returns True and removes PSPNLGRPDEFN / PSPNLGROUP / lang / ext / scripts rows, writes PSPNLGRPDEL, and **also deletes the component's PSMENUITEM rows and their PSAUTHITEM rows itself** | Component delete works through %Metadata (App Designer has `psads.dll` loaded). Because the manager removes menu items and page access pointing at the component, planning must refuse a delete while a menu item or page access *outside the agent's changes* names it, or the delete silently changes those menus and permission lists. |
| A content reference save fails silently (False, no SQL) without `LanguageCd` and the other fields below; its URL must be unique in the portal | Create fills a fixed set of defaults; planning checks the URL. |
| Manager errors are modal message boxes (e.g. "page is required by component ... and cannot be deleted") | Planning checks the condition first and refuses. |
| `Get_Pft(i)` edits in place and persist; `Append_Pft` / `Delete_Pft` add and remove; DeleteDefn on a page works | Page edits are applied as a diff on the existing definition. |

## Approaches considered

### Where positions live

1. **Positions in `page.yaml`, one file (chosen).** Each control gets `at: [left, top]` and `size: [width, height]`
   next to its type and binding. One file, one review diff, and a moved control is a one-line change.
2. A companion `layout.yaml` keyed by control. Rejected: two files that must agree, and matching a control across
   them needs a stable id the page doesn't have.
3. The ASCII `layout.txt` as input. Rejected: character cells can't express pixel sizes, labels or bindings
   precisely. It stays a generated, read-only preview.

### How an edit is applied

1. **Diff the agent's file against the synced file and change only the controls that differ (chosen).** Unchanged
   controls aren't touched, so every property the file doesn't carry survives.
2. Rebuild the page's control list from the file. Rejected: loses every property the file doesn't carry on every
   delivered page it touches (anti-goal).

### Component, menu and content reference files

There is one sensible way: the existing files become writable for the keys they already show, and the computed
parts stay read-only. A new format would break "the agent writes what it reads".

## Design

### The pattern (same as records, fields and REST kinds)

The agent adds, edits or deletes a synced file and submits it. Planning compares it with the baseline and the
database, lists the operations, and refuses or makes it Waiting on a dependency. **Apply** runs one generated
%Metadata program, then re-syncs the definition and opens it in App Designer (`OpenTarget`). Each kind is one class
in `CodeAssist/Managed/` registered in `ManagedDefinitions.All`: `PageChanges`, `ComponentChanges`, `MenuChanges`,
`ContentReferenceChanges`; `PermissionListChanges` gains `pages`.

### Order of dependencies

```
field ─> record ─> page ─> component ─> menu ─┬─> content reference
                     │                         └─> permission list pages
                     └─ record-field PeopleCode (existing PeopleCode apply)
```

- A page needs the records and fields its controls bind to, and any subpage / secondary page it places.
- A component needs its pages and its search / add-search records.
- A menu item needs its component.
- A content reference with a component target needs the menu, the menu item and the component. Its security needs
  the permission lists or roles it names.
- Permission list page access needs the menu item and the page on that component.

A dependency the agent's own changes create makes the item Waiting ("apply X first"). One that nothing creates
refuses the submission. Deletes run in reverse, and a delete is refused while something outside the agent's
changes still uses the definition. This is checked by lookup, which is also what keeps the modal "cannot be
deleted" boxes from appearing.

### Pages (`pages/<PAGE>/page.yaml`)

#### The file

The format stays the one sync writes today, with layout added. Additions (sync writes them for every page, so the
agent sees real examples):

```yaml
page: ZZ_DEMO_PG
type: standard
description: Demo page
size: {width: 600, height: 300}
controls:
- group_box: Details
  at: [8, 8]
  size: [580, 120]
  controls:
  - edit_box: ZZ_DEMO_WRK.DESCR100
    at: [20, 36]
    size: [400, 20]
    label: Message
  - push_button: ZZ_DEMO_WRK.SAVE_PB
    at: [20, 72]
    size: [120, 24]
    label: Click me
- static_text: Press the button to fill the message.
  at: [8, 140]
```

- `at` and `size` are App Designer pixels, absolute on the page (what App Designer stores), not relative to a
  container. App Designer's grid is 4 px; values are kept as given.
- The tree stays as sync draws it: grids, scroll areas and scroll bars hold the controls at the level below; frames
  and group boxes hold the controls inside their rectangle. Because sync nests boxes by geometry and moves controls
  that sit outside a grid's rectangle out beside it, the file's order is **not** the stored field order, and writing
  never imposes it (my call, from the builder check). Field order and scroll level of existing controls are never
  changed by an edit:
  - a new control goes into field order directly after the stored control that comes before it in the file
    (depth-first), and takes that control's level; a new control listed inside a grid or scroll area goes after
    that container's last member, at its level + 1; a new first control goes first, at level 0;
  - changing the tab order of existing controls is refused ("delete the control and add it where it should go");
  - a control listed inside a group box but placed outside it gets a warning, not a refusal.
- `layout.txt` stays a generated preview; an edit to it is refused with "edit page.yaml".
- Grid columns have no `at`; their order is the column order and `size` gives the column width.
- `used_by`, `embedded_in`, `owner_id` and `field_use_code` are read-only.

#### Placement when the agent leaves it out

`at` and `size` are optional on a new control. A missing `size` comes from the control type and the field's length
(edit box: the field length in characters at the page font, like App Designer's default). A missing `at` puts the
control below the previous one at the same left edge, 8 px further down. The agent can lay out a page precisely or
not at all.

#### Layout help from AppRefiner (user direction, 2026-12-11)

The user's direction: where AppRefiner can compute something better than the model, offer it as an MCP tool rather
than rely on the model. Pixel layout is such a case: the model can't measure label text, so it can't line up edit
boxes or know whether two controls overlap. Two tools (my call on their shape; a single-control
"next open spot" is covered by the first):

- **`layout_page`** — takes a page file path (the agent's current version, new or existing). Every control with no
  `at` is placed; controls that have `at` stay where they are and are treated as obstacles. Placement is a form
  layout: labels measured with the page font (MS Sans Serif 8 pt fallback), bound controls lined up in a column
  after the widest label in their group, one control per row, 4 px grid, group boxes grown to fit what they hold,
  push buttons on their own row unless placed. Missing `size` is filled the same way Apply would. It writes the
  result back to the agent's file (a normal pending change) and returns a short summary plus the sketch below.
- **`preview_page`** — takes a page file path and returns a **PNG picture** of the agent's version (user question,
  my call: a multimodal model judges spacing and alignment from an image far better than from ASCII art or SVG
  source, which it would only read as numbers it already has in page.yaml). AppRefiner draws it with GDI+ at 1:1
  App Designer pixels: controls as App Designer-like boxes with their labels in the page font, group boxes and
  grids outlined, problem controls outlined in red. It is returned as MCP image content, with the problem list as
  text beside it and the `layout.txt`-style sketch as a text fallback for clients that don't show images. Problems:
  overlapping controls, controls outside the page size, a label running into the next control, a control listed in
  a group box but placed outside it.

The same overlap / bounds checks run at submit as warnings, so an agent that doesn't call the tools still hears about
them.

#### What a control carries

Each control type has a fixed default property set taken from delivered pages (the values the spike used are the
starting point, e.g. edit box `DsplFormat` 524296, `LblType` 3, `FieldSizeType` 2; push button `FieldType` 12,
`DsplFormat` 540672). The file sets the type, binding, label, position, size and the flags it already shows
(`display_only`, `invisible`, `display_control`, `related_to`, button `action` and its targets, check box values,
radio button value). Everything else on a new control is the default; on an existing control it is whatever is
already stored.

Control types that can be created (my call, sized to what's common and what the spike proved):
`static_text`, `frame`, `group_box`, `edit_box`, `drop_down`, `long_edit`, `check_box`, `radio_button`,
`push_button` (PeopleCode action; also scroll and toolbar actions), `horizontal_rule`, `grid` with its columns,
`scroll_area`, `subpage`, `secondary_page`. Only `edit_box`, `push_button` and the page header are proven live; the
rest are probed before they're offered (see Verification), and any type that can't be made to save and render is
refused on create with "add it in App Designer". Existing controls of any type can be moved, resized, relabelled,
and deleted.

#### Applying a page edit

- Controls in the file are matched to stored page fields by type, binding (or name) and occurrence: the second
  `edit_box: X.Y` matches the second stored one. Unbound controls (static text, frames, group boxes, rules), whose
  value is their text, are matched by type and occurrence among unbound controls of that type, so changing a static
  text's text is a relabel, not a delete plus an add (my call).
- A matched control whose keys are unchanged is not touched. A changed one is edited in place through `Get_Pft(i)`,
  setting only the properties behind the changed keys. An unmatched file control is appended; an unmatched stored
  control is deleted. A changed binding is a delete plus an add.
- Page header keys: `description`, `long_description`, `size`, `style_sheet`; `type` on create only.
- Success is the read-back: after the save, the program reads the page and compares control count, order, bindings
  and positions with what it meant to write. That comparison, not the save's return value, decides OK.
- Delete: refused while a component outside the agent's changes uses the page, or a page outside them places it as
  a subpage or secondary page.

### Components (`components/<COMP>.<MARKET>/component.yaml`)

- Writable: `description`, `long_description`, `search_record`, `add_search_record`, `search_page`, `actions`,
  the action codes, the boolean flags, `toolbar`, `search_messages`, and `pages` (add, remove, reorder, relabel,
  hide).
- Read-only: `structure`, `subpages`, `secondary_pages` (derived from the pages), `owner_id`, `fluid`.
- A new component gets the defaults that rendered in PIA: `LanguageCd` ENG, `processing_mode: deferred`, include
  navigation, allow action-mode selection, `Use` 1, and (component toolbar fix, see "Component toolbar, pagebar and
  multi-page navigation" below) the toolbar shown with Save, Cancel, Refresh, Notify (plus Return to List, Next /
  Previous in List when it has a search page or a search record with keys), the pagebar with all links, and folder
  tabs when more than one page is visible; the file's values on top, and each default named on the plan line. Planning refuses a
  new component with no pages, no search record, or no actions, with what to add.
- Edited page rows get `Status` set. Removed pages leave gaps in SUBITEMNUM (what the manager does); that is
  harmless and not corrected.
- Delete **must work** (user decision, 2026-12-11): a refusal is not an acceptable end state, and the end-to-end
  test deletes the whole chain including the component. DeleteDefn works (see "Live spike": the PcRun crash was a
  DLL PcRun hadn't loaded). It removes the component's menu items and their page access itself, so delete is
  refused while a menu item, page-access row or content reference outside the agent's changes points at the
  component. When the agent deletes the menu item too, the menu's own item applies first (reverse order) and the
  component delete then finds nothing to remove.

### Menus (`menus/<MENU>/menu.yaml`)

- Writable: `label`, `description`, `long_description`, `group`, `group_order`, `menu_order`, separators,
  `installed`, and `bars` with their items (add, remove, relabel, change component / market / search record).
- New menu defaults: `LanguageCd` ENG, installed, orders 9999, type standard. A new item gets the next item number
  in its bar (the manager does this).
- Edited items get `Status` set (the spike saw the component rule; the builder confirms it applies to menu items
  too).
- Delete, and removing an item: refused while a content reference or permission list outside the agent's changes
  names that menu item.

### Content references (`portal_registry/<PORTAL>/<FOLDER>/.../<CREF>.yaml`)

- Writable: `label`, `description`, `sequence`, `hidden`, `public`, `security` (permission lists and roles),
  `target` for component targets (menu, component, market), `attributes`. A move to another folder is the file
  moving: delete in one place and add in the other in the same submission is applied as one update of `parent`.
- New content references: component and iScript targets (iScripts added 2026-12-11: see "iScripts" below). URL
  targets aren't created.
  Create fills the set that made the spike's content reference save and work: `LanguageCd` ENG, content provider
  `LOCAL_NODE`, usage `TARG`, template type `HTML`, storage `RMTE`, URL type `UPGE`, `DEFAULT_TEMPLATE`,
  effective and creation date today, product from the parent folder, URI segments and `c/MENU.COMP.MKT` URL.
- Planning refuses: a parent folder that doesn't exist; a URL already used by another content reference in the
  portal; no security at all (nobody could see it).
- Read-only: `tile`, `fluid_mode_code`, `link_to`, `owner_id`, `effective_date`, and the raw `*_code` fields.
- Delete works through DeleteDefn (verified).

### Permission list page access (`permission_lists/<CLASS>.yaml` `pages`)

- Rows can be added, removed and changed (`display_only`, `actions` / `authorized_actions`; the two must agree, as
  the schema already says).
- Applied through `PermissionListDefn` `Ait` rows (verified on ALLPAGES with 15,912 rows).
- A row needs the menu item and the page to exist or be created by the agent's changes.
- Web library (iScript) access, `web_libraries`, is applied the same way (2026-12-11: see "iScripts" below).

### SQL objects (`sql/<NAME>[.<MKT>][.<PLATFORM>].sql`) (user request, 2026-12-11)

Larger SQL usually lives in SQL objects (`SQL.NAME`, `GetSQL`, `CreateSQL`) rather than inline PeopleCode, so the
one-shot needs them. Today an edit to an existing SQL object's base file is applied through App Designer's SQL
editor (`EditorTargets`), and market / platform variants are manual; nothing creates or deletes one.

- New managed kind `SqlObjectChanges` (SQLTYPE 0) through `SqlRepositoryDefn` — the manager AppRefiner already uses
  for view SQL (`record-helpers.pcode` `ArViewSql` / `ArDeleteViewSql`: `CreateDefn`, `SqlId`, `SqlType`,
  `Append_StmtT` with Market, DbType, EffDt 1900-01-01, SqlText; `DeleteDefn(Key(Key:Class_Sql, name,
  Key:Class_SqlType, "0"))`).
- Adding `sql/NAME.sql` for a SQL object that doesn't exist creates it (GBL, generic platform). Adding a variant file
  adds that statement row (market from `.MKT`, DbType from `.PLATFORM`); editing a variant file updates its row;
  deleting a variant file removes its row; deleting the base file deletes the object (all its variants — refused if
  a variant file the agent didn't delete would be left behind).
- Edits to an existing object's base file also go through %Metadata (user decision, 2026-12-11): the managed kind
  owns every `sql/*.sql` file and `EditorTargets` no longer routes SQL objects to App Designer's SQL editor. After
  Apply the object is opened in App Designer (`OpenTarget`) like other kinds.
- Delete is refused while stored PeopleCode or App Engine references the object (lookup only), unless the agent's
  changes remove those references.
- Read-back: PSSQLTEXTDEFN rows (count per variant and text) decide OK.
- Probe results (Task 10c, EP92U058, 8.63): `StmtT.DbType` is the character code of PSSQLTEXTDEFN.DBTYPE (32 = generic
  `' '`, 48 + n for DBTYPE `n`, e.g. ORACLE `'2'` = 50); the text is one CLOB row (SEQNUM 0, longest delivered 10836
  characters); editing a `StmtT` row's `SqlText` in place persists without a Status; saves don't commit by
  themselves; PeopleCode using `SQL.X` has PSPCMNAME rows RECNAME `SQL`, REFNAME `X`. App Engine / SQL text
  `%SQL(X)` uses have no reference table: a delete warns instead of checking them.

### HTML objects (`html/<NAME>.html`) (user request, 2026-12-11)

Same model as SQL objects: HTML definitions were applied through App Designer's HTML editor (`EditorTargets`,
`TextKind.Html`), and nothing created or deleted one.

- New managed kind `HtmlObjectChanges` (Kind "HTML definition") through `ContentDefn`. It owns every `html/*.html`
  file (one level); `EditorTargets` no longer routes HTML (`TextKind.Html` removed; style sheets keep their editor).
  `ItemFor` = project type 51 with keys HTML (90) = name and CONTTYPE (95) = `4`, as PSPROJECTITEM has HTML items;
  `OpenTarget` = `HTML.NAME`.
- Adding `html/NAME.html` creates it (CreateDefn: ContName, ContType 4, AltContNum 1, ContStrData; SaveNewDefn);
  editing sets ContStrData (GetDefnToUpdate / UpdateDefn); deleting the file deletes it (DeleteDefn). A line-ending
  only edit is nothing to do. The text is saved with CRLF line endings (App Designer's own; sync writes the file with
  CRLF too). Names are upper-cased from the file name (as SQL objects) and must match `^[A-Z0-9_]+$`, at most 30
  characters, for every action (every delivered HTML name does). A U+0000 in the text is refused. PSCONTDEFN's key
  includes CONTTYPE, so a name can be an image or style sheet and HTML at once (5 delivered names): a create with such
  a name is refused, and so is deleting HTML that shares its name; an image / style sheet is never touched.
- Delete is refused while stored PeopleCode uses `HTML.NAME` (PSPCMNAME RECNAME `HTML`) outside the agent's changes
  (waits on the agent's program file when its version drops the reference); the program re-counts before
  DeleteDefn. Pages' HTML areas, iScripts and other uses that aren't stored references get a warning.
- The text goes into PeopleCode through `HtmlObjectChanges.TextFunction`: a function that builds it over statements
  of at most 40 pieces, literals of at most 200 characters with quotes doubled, CRLF as `&nl` (`Char(13) | Char(10)`),
  tabs kept in the literal (a raw tab in a string literal is a tab), other control characters as `Char(n)`. Overhead is
  about 5%. The hook reads programs of up to 4M characters (`kMaxProgramChars`, separate from the 256K SQL limit); a
  file whose program would pass that (less 4096 for the hook's epilogue) is refused. An older hook refuses a program
  over 256K as "bad program text", and AppRefiner then says to rebuild the hook.
- Read-back in every save: PSCONTDEFN and PSCONTENT rows (CONTTYPE 4) are there, a fresh `GetDefn` returns the saved
  text (line endings aside), and OBJECTOWNERID / DESCR are what they were (blank for a new one); the delete checks both
  tables are empty. Review settles from the sync export (now filtered to PSCONTDEFN CONTTYPE 4) as for other kinds.
- `UpdateDefn` commits by itself (live: an update run under `--hostrollback` kept its new text and version), while
  `SaveNewDefn` and `DeleteDefn` don't. The kind is `SelfCommits`: the update program does every check before
  `UpdateDefn`, and anything failing after it returns `ERR: saved (the save commits), but ...` (live-verified with a
  read-back mismatch control).
- An SQL object or HTML open in App Designer gets a review warning: saving that window after Apply would put its old
  text back.
- Probe results (EP92U058, 8.63; `scratchpad/ht/ht-p1..p3`, live `ht/live/ht-l*`):
  - PSCONTDEFN CONTTYPE 1 = image (5873), 4 = HTML (2986), 9 = style sheet (467); the key is CONTNAME + ALTCONTNUM +
    CONTTYPE, and 10 PSCONTENT rows carry a CONTTYPE other than their PSCONTDEFN row's. Every HTML row has ALTCONTNUM 1,
    CONTFMT blank, COMPALG / CONTSTYLE / AUXFLAGMASK 0; PSCONTDEFNLANG / PSCONTENTLANG are empty.
  - Key: `Key:Class_Html` + `Key:Class_ContentType` "4" (with or without `Key:Class_AltContNum`; the value given for
    AltContNum makes no difference). `Key:Class_Html` alone returns nothing. `Key:Class_ContentName` +
    ContentType + AltContNum works too.
  - The text is `ContStrData` (ContData is empty); LanguageCd reads back ENG though it isn't set.
  - PSCONTENT holds UTF-16LE with a terminating null in 32000-byte SEQNUM chunks; the manager chunks on save and
    removes the extra chunks when the text shrinks. Delivered HTML uses CRLF (2264 objects with CRLF, none with bare
    LF). Live: create (4656 characters with é, €, CJK, an emoji pair, `%Bind`, quotes, a tab), update to 50032
    characters (4 chunks), update back to 23 characters (1 chunk), delete: every stored byte as expected (length,
    first 1000 bytes, each chunk's head and tail), rows gone after the delete. A negative control (read-back
    against a different text, rolled back) returned the "isn't what was saved" ERR.
  - A create under `--hostrollback` left no rows, and so did a delete; an update didn't roll back (see above).
  - Large text: the update program for the largest delivered HTML, EOAA_ORACLE_MAPS_JS (1,525,821 characters, 96
    chunks), is 1,618,842 characters; it compiled and ran (OK, read-back equal) under `--hostrollback` in about 30 s.
    Because UpdateDefn commits, that run and one for AM_PI_HTML5QRCODE_JS (374,951 characters) left their text unchanged
    (the same text) but set VERSION / LASTUPDOPRID VP1 / LASTUPDDTTM on those two delivered rows.
  - UpdateDefn keeps OBJECTOWNERID and DESCR (both delivered rows kept theirs: FAM / CEO and their descriptions).
  - The created PSCONTDEFN row has the shape of one App Designer saved (PTRC_PAGELET, saved by VP1): same CONTTYPE,
    ALTCONTNUM, CONTFMT, COMPALG, CONTSTYLE, DESCR, URL, AUXFLAGMASK; OBJECTOWNERID blank (the App Designer row kept
    its delivered owner). Opening it in App Designer wasn't tried.
  - PeopleCode `GetHTMLText(HTML.X)` has PSPCMNAME RECNAME `HTML`, REFNAME `X` (3444 rows reference HTML).
- Style sheets (CONTTYPE 9) are out of scope: their manager is `StylesheetDefn` (style classes), not ContentDefn.

### Self-committing saves

Pages and content references commit as soon as they save. Each review item is already its own program, so this
only matters inside one item: the program does all its checks and lookups first and saves last, and for a page the
read-back runs after. If anything after the save fails, the result says the database was changed and what to look
at, and the item stays open for a fix-up edit.

The fix-up must not diff against a page that no longer exists (it would append the same controls again). After a
result that changed the database, the item's baseline is re-read from the database while the agent's version is
kept, so the next plan compares the agent's file with the page as it now is (my call; this is a change to the
shared review and apply flow, not only to `PageChanges`).

### What the agent is told

- The schemas' descriptions drop "layout isn't included: describe layout changes in words" and describe `at` /
  `size`, the defaults, which keys are writable, and the dependency order.
- A short `SyncGuide` section, "Building a classic component", lists the files for the full chain: a derived
  work record with the button field, the page, the button's `FieldChange` `.pcode` on the record field, the
  component, the menu item, the content reference, and the permission list page access. It doesn't say what to
  build.

## Verification

1. **Probes first, in App Designer** (through AppRefiner's ExecPeopleCode, not PcRun): component delete (works in
   PcRun once `psads.dll` is loaded; confirm in App Designer), menu item relabel without and with Status, and one page per control type in the create list, each checked in PIA. Results
   go into this doc before the type that depends on them is built.
2. **Offline harness** per kind: plans, refusals, dependency waits, the control matching (moved, relabelled,
   reordered, duplicate bindings), and the default property sets. Every generated program compiles.
3. **End to end** (the acceptance test): in an AI assist session, have the agent build a new component with a page
   and a button whose FieldChange does something visible, apply every item from review, then open the content
   reference in PIA and click the button (checked by curl as in the spike). Then have it edit the page (move the
   button, add a field), re-check in PIA, and delete the whole chain.

EP92U058 is a disposable snapshot; the user has allowed live %Metadata tests there.

## Left to the builder

- The default property set per control type, from delivered pages, and the default size rules.
- How the page read-back compares (which properties count).
- The order to build the kinds in. Suggested: permission list pages, menus, content references, components, pages:
  small and proven first, the page format last, so the chain can be tested end to end as soon as pages land.
- The exact refusal wording.

## Existing state on EP92U058

Left from the spike: the working `ZZ_D2_*` chain and an ALLPAGES grant for `ZZ_D2_MENU`. The orphans
`ZZ_DEMO_CMP.GBL` and `ZZ_DEMO_PG` were deleted through %Metadata on 2026-12-11. The end-to-end test uses fresh
names.

## Probe results (2026-12-11)

Task 1, run through PcRun on EP92U058 (8.63) with `ZZ_P1_*` names, all deleted afterwards through %Metadata.
Default property sets per type: `AppRefiner/CodeAssist/Managed/PageControlDefaults.cs` (most common values on
delivered classic pages, `SELECT ... GROUP BY` over PSPNLFIELD, then one delivered row per type dumped through
`PageDefn`). Full report: `.superpowers/sdd/2026-12-11-classic-ui-managed/task-1-report.md`.

### Control types

One page (`ZZ_P1_PG3`) held one of every type, with a component, menu and ALLPAGES page access, and opened in PIA
at `/psc/ps/EMPLOYEE/ERP/c/<MENU>.<COMP>.GBL`. Each type was also tried alone on its own page and component.

| Type | Saves | Renders | Notes |
|---|---|---|---|
| `static_text` | yes | yes | `LblType` 1 + `LblText`. No size stored (right/bottom 0). |
| `frame` | yes | yes (PSFRAME) | |
| `group_box` | yes | yes (PSGROUPBOX, label shown) | |
| `edit_box` | yes | yes | spike values; `FieldSizeType` 2 so the stored width is used (PIA scales it ~1.2x). |
| `drop_down` | yes | yes, **if** the record field has a translate, Y/N or prompt table edit | Without one PIA stops with "No table edit specified for recfield of Drop Down List" (15,83). Planning should warn. |
| `long_edit` | yes | yes | |
| `check_box` | yes | yes | `OnValue` Y / `OffValue` N; no size stored. |
| `radio_button` | yes | yes | `LblType` 5 (translate long name), value in `OnValue`; no size stored. |
| `push_button` | yes | yes | |
| `horizontal_rule` | yes | yes (PSHORIZONTALRULE) | |
| `grid` + columns | yes | yes | Columns: same level as the grid, `IsGridColumn` not set by the program; left/top 0, right = width, bottom = 15. No PSPNLCNTRLDATA row needed. |
| `scroll_area` | yes | yes, **only with its `ScrollArea` child** | Without the child (PSPNLCNTRLDATA + PSPNLBTNDATA) the save "works" but the page can't be loaded again: `GetDefn` / `GetDefnToUpdate` return Null in every later run and PIA says "Page not found" (15,14), so it can't be edited to fix it (it was replaced by a `SaveNewDefn` of the same name, then deleted). With the child it loads and renders: ZZ_P1_PG3 (child copied from delivered PT_GEN_MSG_DEFN field 13), and on re-probe ZZ_P1_T27E (child set from the explicit values now in `PageControlDefaults.ScrollArea` / `ScrollAreaChildren`) and ZZ_P1_T27F (copied) both loaded with `GetDefn` and `GetDefnToUpdate` in a fresh run and rendered in PIA. **Decision: create stays offered, built from those committed values** (no dependency on a delivered page). |
| `subpage` | yes | yes | The subpage must already exist **in an earlier run**: a subpage saved earlier in the same program isn't found ("Subpage X not found" popup, page not saved). |
| `secondary_page` | yes | loads; never visible | Delivered ones are nearly all invisible (`Use` 2); the control is opened by `DoModal` or a push button. Same "earlier run" rule as subpages. |

Same-run read-only load: right after `SaveNewDefn`, `GetDefn` on the **same manager instance** returns Null
for any new page (ZZ_P1_T27D, ZZ_P1_T27E/F, and a plain one-static-text page ZZ_P1_T0X alike), while
`GetDefnToUpdate` on it returns the page, and a second manager instance's `GetDefn` works. The first probe's
"T27D GetDefn null" was this, not a scroll-area fault: T27D's `GetDefnToUpdate` was non-Null in that run. Page
read-back therefore uses SQL (or `GetDefnToUpdate`), never `GetDefn` on the manager that saved.

No type is "create refused". Level-1 scrolls (grid, scroll area) over a **derived** record load but PIA stops with
"No data for scroll" (15,19); over a table they render. Planning should warn on a derived-only level-1 scroll.

### Rectangle and property names

- `Pft` names as `GetFieldIndex` takes them: `.` for a member (`Field.left`, `EditLbl.right`,
  `LabelText.nMsgSet`), `[n]` for an array slot (`OccursCount[0]`); `GetFieldName` returns `Field#left`,
  `OccursCount#0#`.
- `Field.left/top/right/bottom` are absolute page pixels: right = left + width, bottom = top + height. So
  `at: [x, y]`, `size: [w, h]` → left x, top y, right x + w, bottom y + h. Static text, check box and radio button
  store no size (right = bottom = 0).
- Grid columns follow the grid row in field order at the grid's `OccursLevel`, with left = top = 0, right = column
  width, bottom = row height (15). Their file `size` is `[width, 15]`; they have no `at`.
- `PageControlDefaults.DefaultSize` gives sizes for a control without `size`: edit box / drop-down width from the
  field length (4 px per character + 12, 24–300; drop-down at least 132), every other type the delivered median.

### Label geometry (Task 10b, 2026-12-11)

Probed on EP92U058 (`SELECT` over PSPNLFIELD, one page `ZZ_LB_PG` created with the create program and deleted again,
the existing `ZZ_D2_PG` opened in PIA):

- PSPNLFIELD stores a label's own rectangle in `EDITLBLLEFT/TOP/RIGHT/BOTTOM`, absolute page pixels.
- Edit box, drop-down and long edit labels sit **left of the field**, at its top. This holds with both `LBLLOC`
  values (type 4, label shown, real rectangle: about 76,000 rows left of the field, far fewer above or right).
  `LBLLOC` isn't the side: the median gap from label to field is 4 px with `LBLLOC` 0 and 68 px with `LBLLOC` 1,
  so it looks like an alignment. The new-control default (`LblLoc` 1) is what most delivered rows use.
- A control from the create program stores a degenerate label rectangle (4,0,4,0, or 0,0,0,0 for a drop-down or
  long edit). In PIA `ZZ_D2_PG` puts its edit box (`FIELDLEFT` 148) in a table column starting at 185 px (PIA scales
  x by about 1.25), and the "Description" label in the cell left of it, right-aligned up to the field.
- Check box and radio button labels are to the right of the box (their rectangle is always 0,0,0,0).
- So: a left label needs room left of `at`. `PageControlDefaults.LabelSideOf` holds the rule. Apply's placement
  (`PageChanges.Place`), `PageLayoutHelper` and both sketches use it. Apply moves a control without `at` right
  until its label fits (`PageLayoutHelper.LeftForLabel`: container left + 8 + label width + 4, on the 4 px grid).

### Push button style: button or hyperlink (E2E fix, 2026-12-11)

The developer's end-to-end run saved a new `push_button` as a hyperlink (App Designer's Type: Hyperlink). App Designer's
push button Type (Push Button / Hyperlink / Action Widget) is `PbDisplayType` on the `Pft` row, PSPNLFIELD.PBDISPLAYTYPE.
The defaults had it at 1, the commonest value on delivered rows, which is the hyperlink.

- Delivered push buttons (FIELDTYPE 12): PBDISPLAYTYPE 0 about 15,400 rows, 1 about 19,600, 2 about 8,600 (nearly all
  with a `CONTNAME` image), 3 about 670, 4 about 480, 5 about 320. The other button types (13-31) carry the same range.
- A probe page with six text buttons, PBDISPLAYTYPE 0-5 and the same properties otherwise, rendered in PIA as:
  0 `<input type='button' class='PSPUSHBUTTON'>` (a push button); 1 `<a class='PSHYPERLINK'>` (a hyperlink); 2 and 3
  nothing (no image given); 4 and 5 an unstyled `<a><span class='ps-text'>`. Which of 2-5 is the Action Widget wasn't
  settled (only PIA HTML was looked at, not App Designer's dialog).
- The label and size conventions are the same for both looks: DSPLFORMAT 540672 and LBLTYPE 3 are the commonest for
  each. On custom-size rows the median is 104 x 24 for a button and 66 x 22 for a hyperlink; a new one keeps 93 x 22.
- So: `PageControlDefaults` makes a new button `PbDisplayType` 0. page.yaml has `style:` on a `push_button`: `button` is 0,
  `hyperlink` is 1. Left out, a new button is a button and an existing one keeps its style (an edit only changes a
  style the file gives that differs from the stored PBDISPLAYTYPE). Sync writes `style: hyperlink` for 1 and
  `style: code_N` for the other stored types (2-5, not mapped), and leaves it out for a button. A pending edit whose
  baseline predates `style:` gets the stale-baseline refusal only for a page with a hyperlink or code_N button, worded
  as "sync now writes style:, or it changed in the database" (`ManagedApplier.OnlySyncFormatAdditions`). Create and edit set it; anything else (`code_N`, `action_widget`) is refused with a problem. The
  read-back checks each new button's PBDISPLAYTYPE and each changed style. preview_page draws a hyperlink as blue,
  underlined link text.
- Live (EP92U058, generated programs, `--commit`): `ZZ_BT_PG` created with one button and one `style: hyperlink`
  (read-back OK), and PIA showed `PSPUSHBUTTON` and `PSHYPERLINK`. An edit swapped the styles (read-back OK) and PIA
  showed them swapped. Everything ZZ_BT_ was then deleted (no ZZ_BT rows left, ALLPAGES included). `ZZ_E2E_PG`
  wasn't in the database at the time of the probe, so it wasn't read.

### Status on edited child rows

| Edit | No `Status` | `Status` 1 | `Status` 2 |
|---|---|---|---|
| Menu item (`Mit`) relabel | dropped (UpdateDefn still returns True) | persists | persists |
| Component page (`Pgt`) relabel | dropped (True) | persists | persists |

Freshly loaded rows report `Status` 0. Both values work; the generated programs use **2** (changed).

### In-place page edits

On `ZZ_P1_PG3` (18 controls incl. a subpage, grid and scroll area), one `GetDefnToUpdate` + `UpdateDefn` changed a
static text's text, moved and resized an edit box, relabelled a push button and an edit box, and rebound the scroll
area's field. A before/after `SELECT *` over PSPNLFIELD showed only those columns changed, plus side effects the
manager makes itself: radio buttons' `LBLTEXT` filled from their translate values, and a rebound field's
`LABEL_ID`/`LBLTEXT` re-derived. PSPNLCNTRLDATA / PSPNLBTNDATA kept their rows.

- Relabel needs `LblType` 1 + `UseDefaultLabel` False + `LblText`; `LblText` alone under `LblType` 3 is not stored.
- `GetDefnToUpdate` returns the page's own rows, `Get_Pft(i)` = FIELDNUM i (the subpage row stays one row).
  `GetDefn` (read-only) **expands subpages**: their fields appear in place of the subpage row with
  `ParentPnlName` = the subpage, so indexes don't match FIELDNUM. Edits must use `GetDefnToUpdate`.
- `UpdateDefn` returned False for standard pages and True for a subpage; the read-back stays the test.

### Other facts the later tasks need

- `SaveNewDefn` on an existing page name **replaces** that page (DELETE + INSERT). Planning must check existence
  before a create.
- A manager error popup rolls back the program's uncommitted work: component and page deletes that had returned
  True earlier in the same run were gone. Page `DeleteDefn` doesn't commit by itself. A page placed as a subpage
  by a page deleted earlier in the same run still reports "subpage definition is being used": delete the placing
  pages in one run and the subpages in the next.
- `DeleteDefn` on a page the manager can't load returns True and deletes nothing.
- `RecordDefn` DeleteDefn removes a derived record even while pages still name it.
- New page header: `PnlType` 0 standard / 1 subpage / 2 secondary page are accepted as is.

### Builtin arguments that must be names (compile-args, 2026-12-11)

Compiled with `PeopleCodeProgram.UpdateProgram` (no save) in a PcRun run on EP92U058 8.63; run-time cases saved a
throwaway `ZZ_CC_PKG:ZZRt` through %Metadata in the same rolled-back run (nothing left: 0 `ZZ_CC%` rows after).
Full matrix: `.superpowers/sdd/2026-12-11-classic-ui-managed/compile-args-report.md`.

- `All`, `None`, `AllOrNone`, `OnlyOne`, `OnlyOneOrNone` share one rule. They **don't compile** ("Field or
  temporary variable name required.") with an instance variable, a property (`&Prop` or `%This.Prop`), a constant
  (class or program), a literal, an operator expression, a function or method call (`Upper(&s)`, `%This.M()`) or a
  system variable (`%Date`). They compile with `REC.FIELD`, a bare field (record PeopleCode), Local / Global /
  Component variables, function and method parameters, array elements (`&la[1]`, even an instance array `&arr[1]`),
  object properties (`&rec.FIELD.Value`, `&irec.FIELD.Value`, `&la.Len`), an object (`&rec`) and `(&s)`.
- `SQLExec` outputs and `SQL.Fetch` arguments **compile with anything** (even a literal), but an instance variable,
  property or constant **fails every run**: "SqlExec: parameter N is neither a record object nor a name." /
  "SQL.Fetch: parameter N ...". Locals, Globals, Components, parameters, `&arr[1]` and `&rec.FIELD.Value` work.
  Binds (SQLExec and CreateSQL) take anything, instance variables included.
- Review follow-up probes (same method): All also refuses `&rec.GetField(Field.X)`, `-&x`, `True`, `%Session` and
  `%This.Name` for a get/set property; `&Name` for a get/set property is "Variable &Name was not declared." (not
  flagged by the new check); `&NewValue` in a setter compiles. A Local or parameter named like an instance variable is
  refused ("Duplicate temporary variable declaration." / "Duplicate parameter name."). At run time an **instance
  Record** works as an output (`SQLExec("%SelectByKey(:1)", &irec, &irec)`, `%SelectAll`, `&q.Fetch(&irec)`);
  `instance any`, get/set `%This.Name`, `Fetch(%This.Amount)` and `Fetch(&KONST)` fail like `instance string`;
  arrays fail as outputs even when local ("0 select list items in parameter list"). SQLExec binds run to the
  **highest** `:n`: with `:1` and `:3`, two binds fail and three work.
- AppRefiner: `BuiltinArgumentKindCheck` (compile checker, no database) reports the All family as an error (30) and the output
  as a warning (31: it compiles, and submit_changes refuses only errors); outputs only for
  value-typed (string/number/integer/float/date/datetime/time/boolean/any) instance variables and properties, and
  constants.

### Comparisons and boolean operators used as values (compile-args, 2026-12-11)

Same no-save UpdateProgram method (record and class programs). In a **value** position (Local initializer,
assignment incl. `&rec.F.Visible =` / `%This.Prop =` / `&Prop =`, function / method / builtin-method argument, even
inside an `If`, `Return`, `When` of an Evaluate) a bare comparison (`=`, `<>`, `<`, `>`, `<=`, `>=`), `And`, `Or` or
`Not` doesn't compile; wrapped in parentheses as a whole it does. Messages: comparison in an assignment "Assignment
left hand side of type Boolean is not compatible with right hand side of type String." (only the left operand is
taken), in an argument "Invalid function parameter type." (`&ab.Push(...)`: "Syntax error: expecting ,."), returned
"Expression type incorrect for function result.", after When "Operands of comparison must be of same type."; `Not`
anywhere "Syntax error: expecting expression."; `And`/`Or` "Syntax error: expecting statement." / "Wrong number of
parameters." / "expecting end-function.". `(&x = 1) And (&y = 2)` still fails (the And is bare);
`((&x = 1) And (&y = 2))`, `(&x = 1 And &y = 2)`, `(Not &b)` and `(Not (&tracked And (&qty <= 0)))` compile. If /
While / Until conditions take all of them bare. AppRefiner: the parser already reported a top-level `=` in an
assignment / initializer / Return (its message now quotes the wrapped fix); `BooleanValueParenthesesCheck` reports the
rest.

## Record tablespace (2026-12-11, user decision: full key, synced)

App Designer refuses to save a table or temp-table record without a PSRECTBLSPC row (Change Space dialog), and its
build has nothing to put in `TABLESPACE`. %Metadata `SaveNewDefn` skips that check, so records AppRefiner created
had no row and couldn't be built. Research: `861/docs/Metadata-Research.md` §12.

- **The key.** `record.yaml` gets `tablespace: <DDLSPACENAME>` for table (and temporary table) records. Sync writes
  it from the generic PSRECTBLSPC row (DBTYPE ' '); a record with only platform rows writes the current platform's
  row (Oracle '2', else the first). Views, derived records, subrecords and dynamic views never carry it (a problem if
  the agent gives one).
- **Create.** RecordDefn `Append_Spct(0)`, `DDLSpaceName` = the tablespace, `DBName` = its PSTBLSPCCAT.DBNAME,
  `DBType` left unset (stores the generic ' ' row; one row covers every platform). Read-back: PSRECTBLSPC has that row.
- **Default.** When a new table record leaves `tablespace` out, Apply uses the tablespace chosen in a dropdown in the
  review window. The dropdown lists `SELECT DISTINCT DDLSPACENAME, DBNAME FROM PSTBLSPCCAT WHERE DDLSPACENAME <> ' '`
  (a new DataManager query, all managers incl. the SQL proxy), is remembered per database (user settings), and
  starts at PTAPP when present, else the first entry. The plan shows which tablespace a create will use.
- **Edit.** A changed `tablespace` on an existing table record edits the generic row in place (`Get_Spct(i)` +
  set, UpdateDefn), or appends one if the record has none; platform-specific rows are left alone. Removing the key
  on an existing record is a no-op (the stored row stays). Unknown tablespace (not in PSTBLSPCCAT) → problem naming a
  few close matches. The plan says the table must be rebuilt (Alter) for the move to take effect.
- **Agent discovery.** `find_definitions` gains a `tablespace` kind (name search over the same list).
- **Churn (accepted).** Sync now writes `tablespace:` in every table record.yaml, so a pending record edit made
  against an older synced file is refused once by the stale check; the stale message names a sync format change
  (as for page `style:`).


## iScripts: web library access and iScript content references (2026-12-11)

The developer's agent couldn't grant iScript access or link an iScript: both kinds synced them but refused the change.
Both are applied now (`WebLibraries.cs` holds the shared rules).

- **Permission list `web_libraries`.** One PSAUTHITEM row per function, through `Ait` rows like page access (raw
  synced rows, one-pass delete scan, duplicate check before each append, PSAUTHITEM read-back): MENUNAME = the WEBLIB_
  record, BARNAME = field, BARITEMNAME = event (as PSPCMPROG stores it; the file's event is matched in any case),
  PNLITEMNAME = function (its case kept, compared exactly), AUTHORIZEDACTIONS 4, DISPLAYONLY 0. Sync calls a row a web
  library row when MENUNAME starts `WEBLIB_`, so a new entry's record must too. A new function: `IScript_` prefix (any
  case), A-Z a-z 0-9 _, at most 30 characters. Its program must be in PSPCMPROG (record 1, field 2, event), or be the
  agent's changed `records/<REC>/<FIELD>.<Event>.pcode` (Waiting on that file); the program also checks PSPCMPROG
  before the save. A function the program text (synced or the agent's) doesn't declare is a warning.
- **Content reference `target: type: iscript`.** Create and update set `CrefURLType` USCR, `URISeg1`-`4` = record,
  field, event, function, and `URLLogical` `s/REC.FIELD.EVENT.FUNCTION`, with the component create's other fields
  (LOCAL_NODE, HTML, TARG, RMTE, DEFAULT_TEMPLATE, ENG). Same program dependency as above; same security rule (at least
  one permission list or role). The URL must be unused in the portal (`ArIScriptUrlUser`, before the save). A
  component target can be switched to an iScript and back (URL type set; a switch to a component writes SEG4 ' ', as
  every delivered UPGE row has). A target change is refused when the stored URL has parameters (`?X=...`), which sync
  doesn't write. A warning when no listed permission list (or a listed role's list, or the agent's changed permission
  list file) grants the iScript: the link would say "not authorized".

### Probe results (EP92U058, 8.63)

SELECT only, then the generated programs through PcRun `--commit` with `ZZ_IS_` names, all deleted afterwards.

- Delivered web library rows: 3,908 PSAUTHITEM rows with MENUNAME `WEBLIB%`, every one AUTHORIZEDACTIONS 4 and
  DISPLAYONLY 0; BARITEMNAME FieldFormula (3,905) or SavePreChange (3). No FieldFormula row outside a WEBLIB_ menu.
  Function case varies (`IScript_`, `iScript_`, `Iscript_`), and WEBLIB_EBPP has both `IScript_EM_Redirect` and
  `Iscript_EM_Redirect`, so the function's case is kept and compared exactly.
- Delivered iScript crefs: 313 USCR rows; every URL text starts `s/`, 159 are exactly `s/SEG1.SEG2.SEG3.SEG4`, the
  rest add a query (`?TILE_NAME=...`). Node ERP or LOCAL_NODE, template type HTML or NONE, usage mostly TARG,
  template name mostly blank. Their system attributes are optional ones (PORTAL_HIDE_FROM_NAV, tile and pagelet
  settings); a new one gets none, and it worked. All 16,970 UPGE rows store SEG4 ' '.
- `PORTAL_URL_CHKSUM` is computed by the manager on save (118023 for the `s/...IScript_Hello` URL, the same value again
  after switching away and back).

| Step (generated program) | Result |
|---|---|
| Setup (hand-written %Metadata): derived WEBLIB_ZZ_IS with ISCRIPT1, FieldFormula with IScript_Hello / IScript_Two | record and program saved |
| 1 create ZZ_IS_PL with `web_libraries` IScript_Hello (`SaveNewDefn`) | OK; PSAUTHITEM `ZZ_IS_PL / WEBLIB_ZZ_IS / ISCRIPT1 / FieldFormula / IScript_Hello / 0 / 4` |
| 2 ALLPAGES add both functions | OK; 15,912 → 15,914 rows |
| 3 ALLPAGES remove IScript_Two (`Delete_Ait` in the one-pass scan) | OK; 15,913 rows, the other row kept |
| 4 create cref EMPLOYEE/ZZ_IS_CREF under PTACM_UTILITIES, iScript IScript_Hello, security ZZ_IS_PL | OK; USCR, segments, `s/` URL, LOCAL_NODE / HTML / TARG / RMTE / DEFAULT_TEMPLATE, PERM ZZ_IS_PL P |
| 5 retarget to IScript_Two | OK; SEG4 and URL changed, checksum recomputed |
| 6 switch to component `c/UTILITIES.PTS_SRCHCFG_SRCH.GBL` | OK; UPGE, SEG4 ' ' |
| 7 switch back to IScript_Hello | OK; USCR again |
| 8 delete cref, 9 ALLPAGES remove IScript_Hello, 10 delete ZZ_IS_PL | OK; ALLPAGES back to 15,912 rows |
| Teardown: RecordDefn DeleteDefn WEBLIB_ZZ_IS, then PeopleCodeProgram DeleteDefn | no ZZ_IS rows left anywhere |

- PIA (VP1, curl): `/psc/ps/EMPLOYEE/ERP/s/WEBLIB_ZZ_IS.ISCRIPT1.FieldFormula.IScript_Hello` returned `ZZ_IS hello VP1`.
  The cref's portal URL (`/psp/ps/EMPLOYEE/ERP/s/...`) rendered with title "ZZ IS Hello" and `PortalCRefLabel=ZZ IS
  Hello`, framing the iScript, which returned `ZZ_IS hello VP1`; after step 5 the IScript_Two URL did the same
  (`ZZ_IS two VP1`), after step 6 the component URL carried the cref's label, after step 7 the Hello URL again.
- VP1 has the PeopleSoft Administrator role, which bypasses security: the iScript ran for VP1 before any grant. So
  the grant's effect on an ordinary user wasn't observed; the rows written match the delivered ones exactly.
- `RecordDefn` DeleteDefn of the derived WEBLIB_ZZ_IS returned True but left its FieldFormula program (PSPCMPROG and
  PSPCMTXT rows) in this committed run, unlike the note in `RecordDefinitionChanges` (verified 2026-12-10 in a
  rolled-back run). It was removed with `PeopleCodeProgram_Manager.DeleteDefn(Key(1, rec, 2, field, 12, event))`.

### Record delete and record PeopleCode (committed runs, EP92U058, 2026-12-11)

Re-verified with committed runs (separate create, delete and check runs): ZZ_RD_DER (derived) and ZZ_RD_TBL (SQL table),
each with a DESCR.FieldChange program saved through `PeopleCodeProgram_Manager`. `RecordDefn` DeleteDefn returned True
for both and removed PSRECDEFN, but PSPCMPROG, PSPCMTXT and PSPCMNAME rows of both programs stayed (also in the next
session). So the 2026-12-10 note (a rolled-back run) was wrong, and `RecordDefinitionChanges` now deletes a record as
`PageChanges` deletes a page: the refusal checks (record exists, the PROGSEQ 0 program count equals the planned one),
then each program through `ProgramDeletion` (`PeopleCodeProgram_Manager.DeleteDefn`), then the read-back
`PSPCMPROG WHERE OBJECTID1 = 1 AND OBJECTVALUE1 = :1` = 0, then `DeleteDefn`, all in one step. The generated
programs deleted both records live (committed): no PSRECDEFN, PSPCMPROG, PSPCMTXT or PSPCMNAME rows left.

## Portal folders (2026-12-11, user request: folders can be created from files)

`PortalFolderChanges` owns `portal_registry/<PORTAL>/<FOLDER>/.../<FOLDER>/_folder.yaml` (PortalRegStructDefn,
`Key(98, portal, 100, "F", 101, name)`, self-committing like content references; checks before the one save, `&saved`
and the saved marker after it).

- **Create**: a new directory with `_folder.yaml` inside its parent folder's directory (a directory right under
  `portal_registry/<PORTAL>` is a child of `PORTAL_ROOT_OBJECT`). The parent must exist (and the path must be its
  real chain), or be the agent's own changed `_folder.yaml` one level up: then the plan is Waiting with that file as
  SatisfiedBy. Needs `label` and either security (permission lists / roles, which must exist or be the agent's files)
  or `public: true`. Fields set: PortalName, RefType F, ObjName, LanguageCd ENG, PrntObjName, SeqNum (default after the
  parent's highest), LabelName, Descr (default the label), EffectiveDate, CreationDate, OperID, Product (default the
  parent's, else PT), IsPublic, IsVisible; Permission / SysAttr / Attr rows as for content references. A name a content
  reference already has in the portal is refused.
- **Update**: label, description, sequence, public, hidden (PORTAL_HIDE_FROM_NAV + IsVisible), security, attributes.
  Read-only: product, template_name, usage, owner_id, dates, link_to, tile, fluid_mode_code, security `cascade`.
  Removing every security row of a non-public folder is refused.
- **Delete**: refused while the folder holds folders or content references the agent doesn't delete; children the
  agent deletes are waited for (a content reference moved out waits on its new file, which applies the move). The
  program re-checks `PSPRSMDEFN WHERE PORTAL_PRNTOBJNAME = folder` is empty before `DeleteDefn`. Review settles no other
  file of the folder's directory with the delete.
- **Moves aren't applied**: a changed `parent:` or a moved directory is refused (the directory holds the children's
  files). The root folder isn't changed.
- **Content references** in the agent's new folder wait on its `_folder.yaml` instead of being refused.

### Probe results (EP92U058, 8.63)

SELECT only, then %Metadata through PcRun `--commit`, `ZZ_PF_` names, all deleted afterwards (final SELECT: no
`ZZ_PF%` row in PSPRSMDEFN, PSPRSMPERM, PSPRSMSYSATTRVL, PSPRSMATTRVAL, PSPRSMATTR, PSPRSMSYSATTR, PSPRSMHIDDEN, PSPRSMNUI).

- Delivered folders (EMPLOYEE, 2,477): PORTAL_ISPUBLIC 2 (1,646), 0 (642), 1 (189); no node, URL type, template type,
  storage or template name (133 have usage LINK, 33 node ERP); 1,828 have PSPRSMPERM rows (15,712 rows, 89 with
  IsCascade), 649 none. Common system attributes PORTAL_IS_FOLDER_NAV, PORTAL_DEFAULT_CHART_NAV,
  PORTAL_ABN_DISABLE_MOUSE_OVER (all `N` on PTACM_UTILITIES), PTPP_IMAGE; PORTAL_HIDE_FROM_NAV on 150 folders.
  The manager's folder shape: the content reference properties without the target ones, plus `ChildFldr` / `ChildCref`
  (SeqNum, ObjName) collections, SysAttr, Attr, Permission.
- Hand-written create of ZZ_PF_FOLDER under PTACM_UTILITIES with the fields above and no SysAttr rows: `SaveNewDefn`
  True, committed, PSVERSION PRSM bumped (8 → 9), the parent's ChildFldr lists it. A content reference saved into it
  doesn't add its permission lists to the folder (no automatic folder security). `GetDefnToUpdate` + LabelName / Descr /
  SeqNum / Append_Permission / Append_Attr + `UpdateDefn` True.
- PIA (VP1, curl, `/psc/ps/EMPLOYEE/ERP/s/WEBLIB_PTPP_SC.HOMEPAGE.FieldFormula.IScript_AppHP?pt_fname=PTACM_UTILITIES&FolderPath=...&IsFolder=true`):
  the new folder showed in ACM Utilities' navigation with its label and description, its own page listed the content
  reference, and a label change showed at once. **No cache bump is needed**: every manager save bumps PSVERSION PRSM
  (9 → 18 over the runs) and PIA's navigation followed it straight away. VP1 has PeopleSoft Administrator, so a
  folder's security wasn't seen to hide it from an ordinary user (the generated folders carried ALLPAGES anyway).

| Step (generated program) | Result |
|---|---|
| g1 delete ZZ_PF_FOLDER while ZZ_PF_CREF is still in it (the fake database said empty) | `ERR: folder EMPLOYEE/ZZ_PF_FOLDER still holds 1 folders or content references (nothing was deleted)`; rows unchanged |
| g2 delete cref ZZ_PF_CREF, g3 delete folder ZZ_PF_FOLDER | OK; the folder's PSPRSMPERM, PSPRSMATTRVAL and PSPRSMATTR rows went with it |
| g4 create folder ZZ_PF_GEN under PTACM_UTILITIES (seq 80, ALLPAGES) | OK; F row, product PT, PERM ALLPAGES; shown in PIA under ACM Utilities |
| g5 create cref ZZ_PF_GCREF in it (planned first while the folder was only the agent's file: Waiting on its `_folder.yaml`) | OK; PIA folder page lists it, `/psp/.../c/UTILITIES.PTS_SRCHCFG_SRCH.GBL` titled "ZZ PF Gen Cref" |
| g6 update folder: label, description, sequence 85, add role, attribute ZZ_PF_NOTE | OK; PIA shows "ZZ PF Gen Two" / "ZZ PF edited" |
| g7 delete cref (the folder delete planned before it: refused; with the cref deleted in the same changes: Waiting on it), g8 delete folder | OK; nothing left |

## Field translate values, format and owner id (2026-12-11, developer gap)

An agent couldn't give ZZ_CF_PAY_METHOD translate values (refused in a field file), so its page showed plain text instead of a
drop-down; and 8 free-text ZZ_CF_ char fields came out upper case because `format` wasn't applied. Now `fields/<FIELD>.yaml`
applies `translate_values`, `format` and `owner_id` on create and change. The sync format is unchanged (rows were already keyed
by value + `effective_date`); `effective_date` (1900-01-01) and `status` (active) may be left out of a new row.

- Translate values go through `TranslateDefn` after every field step, in the same Apply: a new field's values follow its
  `CreateField`. Rows are matched by value + effective date: changed status / names are edited in place, a removed row is
  `Delete_Fvt`, a new one (a new date included) `Append_Fvt`; the step is skipped when a step before it failed. Read-back:
  PSXLATITEM row count and each row's status and names. Only char fields of length 4 or less; values fit the field, names
  1-30 / 1-10, no value + date twice. A removal warns that stored data may use the value (suggests `status: inactive`).
- An update's `UpdateDefn` may commit by itself (below), so such a plan is marked self-committing, saves last and says
  "saved (the save commits), but ..." for a read-back failure after it.
- `format`: codes per type from delivered fields (char 0/1/2/3/4/6/8/9/10/11; long and numbers 0/7; time and datetime
  0/12/13; date 0); 14 (custom) refused. A new char field without `format` is 0 (upper case), as in App Designer; a
  free-text-looking one (length 20+ or a name like DESCR/NAME/COMMENT/NOTE/TEXT...) gets a plan warning to give `format: 6`.
  `owner_id` must be an OBJECTOWNERID translate value. Both read back from PSDBFIELD.
- Pages: a drop-down's table edit comes from the agent's changed `record.yaml` first (`translate_table_edit: true`), else
  PSRECFIELD; a translate edit with no translate values (the agent's changed field file, else PSXLATITEM) warns that the list
  is empty.

### Probe results (EP92U058, 8.63, PcRun; ZZ_XL_ objects all deleted, a later session shows 0 rows)

| Question | Answer |
|---|---|
| Key | `create %metadata:Key(Key:Class_Field, FIELD)` (also 6 / 127 / with 16 "ENG"); `LanguageCd` comes back ENG. |
| Rows | `Fvt` (XtmValue): `FieldValue`, `EffDt` (date; `Date3`), `EffStatus` A/I, `LongName`, `ShortName`; SyncId, LastUpdDttm / OprId set by the manager (a new date row of an existing value reuses its SYNCID). PSXLATITEMLANG: no rows on this DB. |
| PSXLATDEFN | Exists in 8.63 (FIELDNAME, VERSION; 13,655 rows = one per field with values); the manager writes it and bumps VERSION. |
| Field needed first? | No: TranslateDefn `SaveNewDefn` saved values for a field that doesn't exist. So AppRefiner checks the field; after a `CreateField` in the same run it works. |
| Create | `CreateDefn` + `FieldName` + `Append_Fvt(Count)` rows + `SaveNewDefn` = True. Doesn't commit by itself. A `FieldValue` longer than 4 throws "Failed to set value". |
| Update | `GetDefnToUpdate`; in-place edits (names, status, even `EffDt`), `Delete_Fvt(i)`, `Append_Fvt` all persist through `UpdateDefn`. GetDefnToUpdate on a field without values returns None (then CreateDefn + SaveNewDefn works in the same session). |
| Self-commit | `UpdateDefn` **commits when it's the run's first write** (append, date change, delete, name-only change each survived `--hostrollback`), but not when a field save came first in the same run (a field create + UpdateDefn both rolled back). SaveNewDefn and DeleteDefn don't commit. |
| Create rolls back | A generated create (CreateField + values) with its translate read-back forced to fail, run with host rollback (what CommitOnOk does on ERR): a fresh session shows no PSDBFIELD, PSXLATITEM or PSXLATDEFN row, so creates aren't marked self-committing. |
| Remove all | `UpdateDefn` with no rows left = True and removes the PSXLATDEFN row too. `DeleteDefn` also removes rows and PSXLATDEFN. |
| Field delete | `RecordFieldDefn` DeleteDefn removes the field's PSXLATITEM and PSXLATDEFN rows too. |
| Deleted row object | After `Delete_Fvt(i)` the row object is "no longer valid": read a row's key before deleting (found by the first live run of the generated program). |
| Effective dating | Delivered: 47 value keys have 2 rows (e.g. AP_EZ_GNV_STATUS CLZ 1900-01-01 and 2000-01-01, both I). App Designer's Translates dialog edits a row in place and deletes rows outright; the file mirrors that (rows keyed by value + date). |
| Format | PSDBFIELD.FORMAT is `Format` on RecordFieldDefn; CreateDefn defaults it to 0; UpdateDefn sets it; the manager stores any number (99 saved) so values are checked. Delivered: char 0 (70,700) / 6 (13,280) / 8 (295) / 14 (106) / 1 / 2 / 3 / 4 / 7 / 9 / 10 / 11; long 0/7; numbers 0/7; time and datetime 0/12/13. `ObjectOwnerId` sets OBJECTOWNERID (blank stored ' '). |

Live runs of the generated programs (`scratch xl/live/xl-l1..l7`, committed): create a field with three values (quotes in a
name), create a mixed-case field with owner PPT, values-only update (change + remove + add + second date), a failing label
step first (translate step "not run", rolled back), label + new value, remove all, format 6 -> 1 and clear owner, first values
on an existing field, delete both fields. All read back OK. PIA drop-down not checked live (no ZZ_XL_ page chain built).

## Component toolbar, pagebar and multi-page navigation (fix, 2026-12-11)

Agent-created components had no toolbar actions (no Save) and no folder tabs: the file only offered
`toolbar: {show_code, buttons_code}` and a new component got `BtnFlags` 0 and `NavFlags` 0. The file now names them
(`processing_mode`, `toolbar: {show, buttons, fluid_header, other_buttons_code}`, `pagebar: {show, links, other_code}`,
`multi_page_navigation: {folder_tabs, hyperlinks, page_navigation_in_history, return_to_last_page_in_history,
other_code}`); the old keys (`deferred_processing`, `show_code`, `buttons_code`) are still read with a warning, and a
synced copy in the old format is upgraded before the stale check so it isn't refused.

### Probe results (EP92U058, 8.63; psded.dll Internet tab dialog 14108 and Fluid tab 14110, live ZZ_CT_ chain)

- **TBARBTNS** (`BtnFlags`): save 0x1, return_to_list 0x2, next_page_in_component 0x4, previous_page_in_component 0x8,
  add 0x10, update_display 0x20, update_display_all 0x40, correction 0x80, next_in_list 0x100, previous_in_list 0x200,
  refresh 0x800, view_worklist 0x1000, next_in_worklist 0x2000, previous_in_worklist 0x4000, notify 0x8000,
  cancel 0x10000, spell_check 0x20000; Fluid header: home 0x40000, logout 0x80000, back 0x100000, nav_bar 0x200000,
  notifications 0x800000, add_to 0x1000000; page_navigation_in_history 0x4000000, hide_back_button 0x10000000,
  return_to_last_page_in_history 0x20000000. 0x400 has no checkbox (legacy, not seen on delivered rows); 0x2000000
  is set on new components by App Designer but no dialog control writes it (153 delivered rows): kept as
  `other_buttons_code`.
- **SHOWTBAR** (`ShowTbar`): 1 toolbar shown (Disable Toolbar unticked; the Fluid "Disable All Actions" is the same
  control), 2 Disable Pagebar, 4 help link hidden, 8 copy URL hidden, 16 new window hidden, 32 customize page hidden.
- **PNLNAVFLAGS** (`NavFlags`): 1 Display Folder Tabs (top), 2 Display Hyperlinks (bottom). 4, 8 (55% of delivered
  components) and 0x40 are loaded and saved without a checkbox: kept as `other_code`.
- **DEFERPROC** (`DeferProcMode`) 1 deferred, 0 interactive. `DisableSave` (object +0x1B0) set makes the dialog show
  Save unticked and disabled: never set by the apply.
- **App Designer's own new-component defaults** (psded 0x2ce0c): deferred; `ShowTbar` 1; `NavFlags` 3 (tabs and
  hyperlinks); `BtnFlags` 0x3BDF333 = save, return_to_list, add, update_display, next/previous in list, the three
  worklist buttons, notify, cancel, the Fluid header bits and 0x2000000 (2 delivered rows carry exactly this). Ours
  differ on purpose: refresh in, add / update_display / worklist / Fluid header out, list buttons only with keys,
  hyperlinks off, tabs only with more than one visible page.
- **Live** (generated programs, committed runs): create stored TBARBTNS 101123, SHOWTBAR 1, PNLNAVFLAGS 1, DEFERPROC 1
  (read-back OK). PIA (VP1, ALLPAGES access added through PermissionListDefn and removed afterwards): search page,
  then the component showed `#ICSave`, `#ICList` (Return to Search), `#ICNextInList`, `#ICPrevInList`, `#ICRefresh`,
  `#ICSendNotify`, and folder tabs CT One / CT Two (clicking the second tab rendered page two with Save still there).
  Update (interactive, refresh out, next_page_in_component in, hyperlinks on, help link hidden) stored 99079 / 5 / 3 /
  0; PIA showed `#ICNext`, no `#ICRefresh`, tabs plus bottom hyperlinks, no Help link. Back to defaults read back
  OK. Everything ZZ_CT_ deleted; zero rows left in PSPNLDEFN, PSPNLFIELD, PSPNLCNTRLDATA, PSPNLGRPDEFN, PSPNLGROUP,
  PSMENUDEFN, PSMENUITEM, PSAUTHITEM, PSPCMPROG, PSPRSMDEFN.
