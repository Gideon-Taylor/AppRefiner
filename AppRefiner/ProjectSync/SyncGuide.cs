namespace AppRefiner.ProjectSync
{
    /// <summary>
    /// Text of the generated <c>AGENTS.md</c> (the guide for coding agents, at the project root), the
    /// one-time <c>CLAUDE.md</c> that points Claude Code at it, and the one-time <c>.docs/README.md</c>.
    /// </summary>
    internal static class SyncGuide
    {
        public static string Text => Intro + NamesSection + Layout;

        private const string Intro = """
# AppRefiner project sync

This folder mirrors one PeopleSoft App Designer project. AppRefiner writes it from the
database and rewrites it on every sync. This file (`AGENTS.md`) is generated and rewritten on
every sync too, so don't edit it; edit nothing in `.apprefiner/` either. If `.docs/AGENTS.md`
exists, read it as well: it holds the developer's own instructions for this project.

Before writing code, read the sections below on names and on changing things: the developer
creates every new definition by hand in App Designer, so a change that needs a definition
PeopleTools can't create (a name that's too long, for one) can't be applied at all.

""";

        private static string NamesSection => """

## Names

PeopleTools limits how long definition names can be. Check every new name against this before
using it in code, YAML or `.docs/changes.md`: App Designer won't create a definition with a
longer name, so code that refers to one has to be rewritten.


""" + NameLimits.MarkdownTable() + """

- Definition names are upper case letters, digits and `_`, starting with a letter. Application
  class names (not packages) may be mixed case.
- Keep the site's prefix (the one the existing definitions here use) and count it in the limit.
  For a record that's 15 characters in all, so `XX_ABC_` leaves 8.
- Message catalog: set and message numbers have up to 5 digits; sets below 20000 are PeopleSoft's,
  so new sets are 20000 and up.

""";

        private const string Layout = """

## Layout

| Path | What it is |
| --- | --- |
| `app_packages/<PKG>/<SUB...>/<Class>.pcode` | Application class PeopleCode |
| `records/<REC>/<FIELD>.<Event>.pcode` | Record field PeopleCode (FieldFormula on WEBLIB_/FUNCLIB_ records holds iScripts and function libraries) |
| `pages/<PAGE>/<Event>.pcode` | Page PeopleCode |
| `pages/<PAGE>/page.yaml` | Page: its controls as a tree (fields, grids and columns, buttons and where they go, names for GetGrid / GetPageField), and the components that use it with where it sits in each one's buffer. Layout isn't included |
| `pages/<PAGE>/layout.txt` | Approximate ASCII sketch of the page as a user sees it (group boxes, grids by tab, labels, buttons), drawn from App Designer positions. For orientation only; generated, never applied |
| `components/<COMP>.<MARKET>/[<REC>/][<FIELD>.]<Event>.pcode` | Component, component record and component record field PeopleCode |
| `components/<COMP>.<MARKET>/component.yaml` | Component: properties, pages, and its structure (the component buffer: records and fields at each scroll level, with the PeopleCode path to each scroll's rowset) |
| `menus/<MENU>/<BAR>.<ITEM>.<Event>.pcode` | Menu PeopleCode |
| `menus/<MENU>/menu.yaml` | Menu: properties, bars and their items, each with the component it opens |
| `component_interfaces/<CI>/<Method>.pcode` | Component interface PeopleCode |
| `messages/<MSG>/...` | Message and subscription PeopleCode |
| `sql/<NAME>[.<MARKET>][.<PLATFORM>].sql` | SQL definitions; a suffix marks a market or database-specific variant |
| `html/<NAME>.html` | HTML definitions |
| `style_sheets/<NAME>.css` | Free-form style sheets |
| `style_sheets/<NAME>.yaml` | Standard and sub style sheets: parent, the sub style sheets included in order, and its own classes (stored settings, not decoded to CSS) |
| `images/<NAME>.<ext>` | Images, exactly as stored (png, gif, jpg, svg...) |
| `file_layouts/<NAME>.yaml` | File layout: format, segments and their fields |
| `message_catalog/<SET>/<NUMBER>.yaml` | Message catalog entry: severity, text, explanation |
| `records/<REC>/record.yaml` | Record definition: type, fields with their record settings (keys, required, prompt tables, defaults), indexes, and which field PeopleCode exists |
| `records/<REC>/view[.<MARKET>][.<PLATFORM>].sql` | View text of a view record |
| `fields/<FIELD>.yaml` | Field definition: type, length, labels, translate values |
| `roles/<ROLE>.yaml` | Role: description, options and its permission lists (members aren't included) |
| `permission_lists/<CLASSID>.yaml` | Permission list: options, page access, web library (iScript) functions, service operations, component interface methods |
| `app_engines/<AE>/program.yaml` | App Engine program: properties, state records, temp tables, section list |
| `app_engines/<AE>/<SECTION>[.<MKT>][.<PLATFORM>].section.yaml` | One App Engine section: steps in run order, each with its actions |
| `app_engines/<AE>/<SECTION>[...].<STEP>.<Action>[.<PLATFORM>].sql` | SQL of a SQL, Do Select, Do When, Do While or Do Until action |
| `app_engines/<AE>/<SECTION>[...].<STEP>.pcode` | PeopleCode action |
| `integration_broker/services/<SERVICE>.yaml` | Integration Broker service |
| `integration_broker/service_operations/<OPERATION>.yaml` | Service operation with its versions, handlers, routings and security |
| `integration_broker/messages/<MESSAGE>.yaml` | Message definition |
| `integration_broker/messages/<MESSAGE>.<VERSION>.xsd` | Message schema of one message version |
| `integration_broker/documents/<PACKAGE>/<DOCUMENT>.<VERSION>.yaml` | Document: elements, formats, messages; its generated XML / JSON schema beside it as `.xsd` / `.schema.json` |
| `process_definitions/<TYPE>/<NAME>.yaml` | Process scheduler process definition |
| `recurrences/<NAME>.yaml` | Process scheduler recurrence |
| `job_definitions/<NAME>.yaml` | Process scheduler job: settings and its steps (processes or nested jobs) in run order |
| `integration_broker/queues/<QUEUE>.yaml` | Integration Broker queue |
| `queries/<QUERY>.yaml` | PS Query: prompts, expressions, and each select (main, subqueries, unions) with its records and joins, fields and criteria. Private queries are under `queries/private/<OPRID>/` |
| `queries/<QUERY>.sql` | The query's SQL, rebuilt from the definition as Query's View SQL shows it (meta-SQL such as `%DateIn(:1)` and `%OperatorId` kept). For reading; change the `.yaml` |
| `trees/[<SETID>/]<TREE>.<EFFDT>.yaml` | Tree: settings and nodes nested under their parents. Query access group trees list each access group's records and the permission lists granted it |
| `access_groups/<GROUP>.yaml` | Query access group: description, and where it sits in each access group tree with its records |
| `tree_structures/<STRUCTURE>.yaml` | Tree structure: the records and pages for its levels, nodes and details |
| `bi_publisher/reports/<REPORT>.yaml` | BI Publisher report definition: data source, templates, output formats, bursting, viewers |
| `bi_publisher/templates/<TEMPLATE>/template.yaml` | BI Publisher template: settings and its effective-dated versions; each version's file (`.rtf`, `.xsl`, `.pdf`...) is beside it, exactly as stored |
| `bi_publisher/data_sources/<DATA_SOURCE>/data_source.yaml` | BI Publisher data source (a query, connected query or XML file) with its schema and sample data files beside it |
| `portal_registry/<PORTAL>/<FOLDER>/.../<FOLDER>/_folder.yaml` | Portal registry folder, nested under its parent folders |
| `portal_registry/<PORTAL>/<FOLDER>/.../<CREF>.yaml` | Content reference, in its folder, with its security and attributes |
| `.refs/` | Definitions that are **not** in the project: items removed from it, and related definitions fetched for reading. Same layout as above. |
| `.docs/` | Yours. Documentation, design notes, comments. Sync never touches it. |
| `AGENTS.md` | This guide. `CLAUDE.md` points Claude Code at it |
| `.apprefiner/project-items.yaml` | Every item in the project, including types not synced yet |
| `.apprefiner/manifest.json` | What sync wrote, with content hashes |
| `.apprefiner/schemas/<kind>.schema.json` | JSON Schema for each kind of YAML file: the keys it may have, their types and allowed values, with descriptions |
| `.apprefiner/last-sync.txt` | The last sync's report, including warnings about stored values a file format doesn't cover |
| `.apprefiner/references.yaml` | If present: what the last full "load references" put in `.refs/`, and which files refer to each definition. Not updated by `get_definition`, so it can be out of date |

Each file belongs to exactly one App Designer definition, and its path identifies that definition. A record is its `record.yaml` plus any view SQL next to it.

## Changing things

- Edit files in place. A file that differs from what sync last wrote counts as a proposed change,
  and sync will not overwrite it.
- Leave git alone: don't commit, stage, stash, reset or check out anything, and don't create a
  repository. AppRefiner's commit in this folder is the baseline your changes are compared with;
  committing would make them look like no change at all. Plain file edits are all it needs.
- To propose a new definition, create a file at the path it would have.
- To propose deleting a definition, delete its file.
- Any other file outside `.docs/` reads as a proposed new definition (apart from `AGENTS.md`,
  `CLAUDE.md`, `.gitignore` and `.mcp.json` here at the root), so put documentation, scratch files and
  anything else that isn't a definition in `.docs/`.
- Files under `.refs/` are read-only context; changes there are never applied.
- How changes get into App Designer: the developer reviews each changed file. PeopleCode (`.pcode`)
  is put into the program's App Designer editor for them to check and save. Definition YAML is
  applied by hand, so treat it mainly as reference: when the code needs a definition changed or
  created (a new field on a record, a new record, page or class), ask for it with the
  `request_field_change` tool for a field itself, and `request_definition_work` for the rest (below),
  when they're available; otherwise describe it in
  `.docs/changes.md`, in the order it has to be done, listing the code files that depend on each change.
- New definitions in `.docs/changes.md` must have names within the limits under "Names" above.
- PeopleCode for a definition that doesn't exist yet (an event on a record that hasn't been created,
  a method of a class not created in its package yet) waits until the developer creates that
  definition, so list it in `.docs/changes.md` too.
- Comments belong inside PeopleCode, SQL and HTML, where they survive the round trip. The YAML
  files are regenerated whole from the definition, so comments added to them are lost.
- File paths inside the files (`file:`, `view_sql`, `schema:`, `peoplecode`...) are relative to the
  project root, the folder this guide's `.apprefiner/` is in, never to the file they appear in. The one
  exception is the schema line below, which editors resolve relative to the file.
- Every YAML file starts with a `# yaml-language-server: $schema=...` line naming its schema in
  `.apprefiner/schemas/`. Read the schema before editing or creating a YAML file: it lists the
  keys a file may have and the values each accepts. Keys not in the schema aren't applied. A new
  YAML file you create should start with the same line.
- In `record.yaml`, the flags under a field are decoded from `use_edit`; change the flags, not the number.
- Values named `*_code` are stored codes not decoded yet; leave them as numbers.

## AppRefiner tools

While the developer's code assist session is open, AppRefiner offers MCP tools (server `apprefiner`,
set up by `.mcp.json` here). None of them saves anything to the database (`request_field_change` only
queues a change for the developer to apply).

- `status`: the project, database and App Designer as AppRefiner sees them, and the files you have
  changed so far. Call it first.
- `check_files`: compile-checks PeopleCode files the way App Designer would, resolving types from your
  changed files first. Errors mean the change would be rejected; warnings never do. Run it on every
  `.pcode` file you change before you finish.
- `get_definition`: fetches definitions into `.refs/` (`kind:name`, e.g. `record:PSOPRDEFN`,
  `app_class:PKG:Class`). Definitions outside the project aren't synced up front: fetch the classes,
  records, SQL and so on that you need to read (a class the code calls, its base class, a record's
  fields) before relying on them.
- `find_definitions`: searches the database by name prefix (`ZZ_`, with `%` or `*` as wildcards) and/or
  description, per kind (field, record, page, component, sql, ...). Each match is a `kind:name` for
  `get_definition`. Use it to find what exists before naming something new or guessing a name.
- `sync_project`: re-reads what was saved in App Designer since the last sync. Your changes are kept.
- `submit_changes`: asks the developer to accept files you changed, with a short summary. It's refused
  if `check_files` finds errors or someone saved the file in App Designer since your baseline (it then
  gives you the saved version to merge). Otherwise it waits up to a minute for the answer: accepted,
  accepted with changes (re-read the file) or declined with a reason. The developer watches your changes
  in AppRefiner's review window while you work, so submit each piece as soon as it's ready (files that
  belong together in one call) rather than everything at the end, and carry on with the next piece.
- `request_definition_work`: asks the developer for App Designer work you can't do in files (a new
  field, a record change, a new SQL object, adding a definition to the project). Write ordered steps a
  developer follows in App Designer, one request per piece of work, with the reason, the definitions
  to check when it's done (`verify`, as `get_definition` takes them) and your files that depend on it.
  The developer answers done (AppRefiner checks the database and re-syncs those definitions, listing
  the files to re-read), later, or declined. Ask before writing the code that needs it, and don't
  submit that code until the request is done.
- `request_field_change`: queues a new field (type, size, labels), a change to one (size, description,
  labels) or a field's deletion (refused while any record has it) for the developer to apply; use it instead of `request_definition_work` for fields. It answers
  at once with a ticket number. When the developer applies it, AppRefiner makes the change in the
  database and re-syncs `field:NAME` (or removes its files, for a delete); the answer comes in
  `ticketsClosed`. Adding the field to a record, or taking it off one, is still `request_definition_work`.
- `list_tickets`: your submissions and requests still open, and recent answers.
- `format_sql`: lays out `.sql` files the way SQL is synced, rewriting them in place. Run it on SQL you
  changed before submitting it, then re-read the file.

Every answer lists `changedByAppRefiner`: files AppRefiner changed since your last call (a program
saved in App Designer and read back, a change the developer rejected), and `ticketsClosed`: your
submissions and requests the developer answered (`ticketsDeferred`, when present, lists requests put
off until later). Each answer is reported once: a ticket `list_tickets` already showed doesn't come
again in `ticketsClosed`. Read changed files again before working on them. If the tools
aren't available, carry on without them.
""";

        /// <summary>Written once if there's no CLAUDE.md; Claude Code reads CLAUDE.md, not AGENTS.md, and follows the import.</summary>
        public const string ClaudeFile = """
@AGENTS.md
""";

        /// <summary>The guide used to live in .apprefiner/README.md.</summary>
        public const string OldGuidePointer = """
# Moved

The guide for this folder is `AGENTS.md` at the project root.
""";

        public const string NotesReadme = """
# Notes

AppRefiner project sync never reads, writes or deletes anything in this folder. Keep
documentation, design notes and anything else about the project here.

`.docs/AGENTS.md`, if you create it, is read by coding agents along with the generated
`AGENTS.md` at the project root: put your own instructions for this project there.
""";
    }
}
