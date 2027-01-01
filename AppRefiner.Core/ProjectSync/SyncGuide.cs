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

Before writing code, read the sections below on names and on changing things: every new
definition is made in App Designer (by AppRefiner from your file, or by the developer), so a change
that needs a definition PeopleTools can't create (a name that's too long, for one) can't be applied
at all.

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
| `pages/<PAGE>/page.yaml` | Page: its controls as a tree (fields, grids and columns, buttons and where they go, names for GetGrid / GetPageField). Each control has `at: [left, top]` and `size: [width, height]` in absolute page pixels. Also the page's Use tab (`page_size`, the secondary page buttons), popup menus, style classes and a scroll's `rows`. Not in the file: the components and pages that use the page (call `find_usages` `page:<PAGE>`), the text of a label or static text that comes from the message catalog (the control has `message_set` and `message_number`; the text is in `message_catalog/<SET>/<NUMBER>.yaml`), and a drawing of the page (call `preview_page`) |
| `components/<COMP>.<MARKET>/[<REC>/][<FIELD>.]<Event>.pcode` | Component, component record and component record field PeopleCode |
| `components/<COMP>.<MARKET>/component.yaml` | Component: properties and pages. Not in the file: its structure (the component buffer: records and fields at each scroll level, with the PeopleCode path to each scroll's rowset), subpages and secondary pages, which come from its pages (call `get_component_structure` `<COMP>.<MARKET>`) |
| `menus/<MENU>/<BAR>.<ITEM>.<Event>.pcode` | Menu PeopleCode |
| `menus/<MENU>/menu.yaml` | Menu: properties, bars and their items, each with the component it opens |
| `component_interfaces/<CI>/[[<COLLECTION>.]<PROPERTY>.]<Event>.pcode` | Component interface PeopleCode: the interface's own (`Methods.pcode`), or one property's |
| `messages/<MSG>/...` | Message and subscription PeopleCode |
| `sql/<NAME>[.<MARKET>][.<PLATFORM>].sql` | SQL definitions; a suffix marks a market or database-specific variant |
| `html/<NAME>.html` | HTML definitions |
| `style_sheets/<NAME>.css` | Free-form style sheets |
| `style_sheets/<NAME>.yaml` | Standard and sub style sheets: parent, the sub style sheets included in order, and its own classes (stored settings, not decoded to CSS) |
| `images/<NAME>.<ext>` | Images, exactly as stored (png, gif, jpg, svg...) |
| `file_layouts/<NAME>.yaml` | File layout: format, segments and their fields |
| `message_catalog/<SET>/<NUMBER>.yaml` | Message catalog entry: severity, text, explanation |
| `records/<REC>/record.yaml` | Record definition: type, fields with their record settings (keys, required, prompt tables, defaults) and indexes. Not in the file: the fields' types and lengths, which belong to the field definitions (call `get_record_fields` `<REC>`), and a list of the record's PeopleCode (the `.pcode` files beside it; `find_usages` `record:<REC>` lists the programs the database has) |
| `records/<REC>/view[.<MARKET>][.<PLATFORM>].sql` | View text of a view record |
| `fields/<FIELD>.yaml` | Field definition: type, length, labels, translate values |
| `roles/<ROLE>.yaml` | Role: description, options and its permission lists (members aren't included) |
| `permission_lists/<CLASSID>.yaml` | Permission list: options, page access, web library (iScript) functions, service operations, component interface methods, query access (`query_access`: the access groups it is granted) |
| `app_engines/<AE>/program.yaml` | App Engine program: properties, state records, temp tables. Not in the file: a list of its sections and PeopleCode, which are the files beside it (`find_usages` `app_engine:<AE>` lists the ones the database has; `get_definition` `app_engine:<AE>` brings their files) |
| `app_engines/<AE>/<SECTION>[.<MKT>][.<PLATFORM>].section.yaml` | One App Engine section: steps in run order, each with its actions |
| `app_engines/<AE>/<SECTION>[...].<STEP>.<Action>[.<PLATFORM>].sql` | SQL of a SQL, Do Select, Do When, Do While or Do Until action |
| `app_engines/<AE>/<SECTION>[...].<STEP>.pcode` | PeopleCode action |
| `app_engines/<AE>/<SECTION>[...].<STEP>.XSLT[.<PLATFORM>].xsl` | XSLT of an XSLT action. Read-only |
| `integration_broker/services/<SERVICE>.yaml` | Integration Broker service. Not in the file: its operations, which are their own files and name their service (`find_usages` `service:<SERVICE>` lists them) |
| `integration_broker/service_operations/<OPERATION>.yaml` | Service operation with its versions, handlers and routings. Not in the file: who may call it, which the permission lists' files have (`find_usages` `service_operation:<OP>` lists them). A file with no `security` doesn't mean nobody may call the operation |
| `integration_broker/messages/<MESSAGE>.yaml` | Message definition |
| `integration_broker/messages/<MESSAGE>.<VERSION>.xsd` | Message schema of one message version |
| `integration_broker/documents/<PACKAGE>/<DOCUMENT>.<VERSION>.yaml` | Document: elements, formats; its generated XML / JSON schema beside it as `.xsd` / `.schema.json`. Not in the file: the messages on it, which name it in their own files (`find_usages` `document:<PKG>/<DOC>.<VER>` lists them) |
| `process_definitions/<TYPE>/<NAME>.yaml` | Process scheduler process definition |
| `recurrences/<NAME>.yaml` | Process scheduler recurrence |
| `job_definitions/<NAME>.yaml` | Process scheduler job: settings and its steps (processes or nested jobs) in run order |
| `integration_broker/queues/<QUEUE>.yaml` | Integration Broker queue |
| `queries/<QUERY>.yaml` | PS Query: prompts, expressions, and each select (main, subqueries, unions) with its records and joins, fields and criteria. Private queries are under `queries/private/<OPRID>/` |
| `queries/<QUERY>.sql` | The query's SQL, rebuilt from the definition as Query's View SQL shows it (meta-SQL such as `%DateIn(:1)` and `%OperatorId` kept). For reading; change the `.yaml` |
| `connected_queries/<NAME>.yaml` | Connected query: the queries it joins, in order, each with its parent and the fields that relate them. Public ones are applied (see "Connected queries") |
| `trees/[<SETID>/[<SET_CONTROL_VALUE>/]]<TREE>.<EFFDT>.yaml` | Tree: settings and nodes nested under their parents (`trees/_/<SET_CONTROL_VALUE>/...` when it has no SetID). Query access trees (structure ACCESS_GROUP) list each access group's records, and are applied (see "Query access"); other trees aren't applied. Not in the file: who is granted a group, which the permission lists' files have, and a group's description, which is the group's |
| `access_groups/<GROUP>.yaml` | Query access group: its description. Not in the file: the trees it is in and who is granted it (`find_usages` `access_group:<GROUP>` lists both). It is applied (see "Query access") |
| `tree_structures/<STRUCTURE>.yaml` | Tree structure: the records and pages for its levels, nodes and details |
| `bi_publisher/reports/<REPORT>.yaml` | BI Publisher report definition: data source, templates, output formats, bursting, viewers |
| `bi_publisher/templates/<TEMPLATE>/template.yaml` | BI Publisher template: settings and its effective-dated versions; each version's file (`.rtf`, `.xsl`, `.pdf`...) is beside it, exactly as stored, at the path the version gives: its stored name, with the version's date in front when two of the template's files have that name, and its file id too when they'd still have one path |
| `bi_publisher/data_sources/<TYPE>/<DATA_SOURCE>[.<OWNER>]/data_source.yaml` | BI Publisher data source (a query, connected query or XML file) with its schema and sample data files beside it, at the paths it gives (`schema.` or `sample_data.` in front of a name both have) |
| `bi_publisher/files/<FILE_ID>/<FILE_NAME>` | BI Publisher file no template uses, exactly as stored |
| `portal_registry/<PORTAL>/<FOLDER>/.../<FOLDER>/_folder.yaml` | Portal registry folder, nested under its parent folders |
| `portal_registry/<PORTAL>/<FOLDER>/.../<CREF>.yaml` | Content reference, in its folder, with its security and attributes |
| `component_interfaces/<CI>/component_interface.yaml` | Component interface: component, keys, properties and collections (nested as the component buffer), standard methods enabled |
| `url_definitions/<URL_ID>.yaml` | URL definition |
| `field_formats/<FAMILY>.yaml` | Field format family and its formats |
| `styles/<STYLE>.yaml` | Windows-client style (not a style sheet): its colors (names under `colors/`) and font |
| `colors/<COLOR>.yaml` | Color definition, as `#RRGGBB` |
| `related_content/services/<SERVICE>.yaml` | Related content service definition: what it opens and its parameters |
| `related_content/content_references/<PORTAL>/<CREF>/related_content.yaml` | A content reference's related content settings |
| `related_content/content_references/<PORTAL>/<CREF>/<SERVICE>.<INSTANCE>.yaml` | One related content service assigned to the content reference, with how its parameters are mapped |
| `related_content/content_references/<PORTAL>/<CREF>/<MENU_ID>.layout.yaml` | A related content menu layout: folders and their services |
| `search/attributes/<NAME>.yaml` | Search Framework attribute |
| `search/definitions/<NAME>.yaml` | Search definition: its source query, attributes, security, components and attachments |
| `search/categories/<NAME>.yaml` | Search category: its search definitions, display / advanced / sort fields and facets |
| `.refs/` | Definitions that are **not** in the project: items removed from it, and related definitions fetched for reading. Same layout as above. |
| `.docs/` | Yours. Documentation, design notes, comments. Sync never touches it. |
| `AGENTS.md` | This guide. `CLAUDE.md` points Claude Code at it |
| `.apprefiner/project-items.yaml` | Every item in the project, including types not synced yet |
| `.apprefiner/manifest.json` | What sync wrote, with content hashes |
| `.apprefiner/schemas/<kind>.schema.json` | JSON Schema for each kind of YAML file: the keys it may have, their types and allowed values, with descriptions |
| `.apprefiner/last-sync.txt` | The last sync's report, including warnings about stored values a file format doesn't cover |
| `.apprefiner/references.yaml` | If present: what the last full "load references" put in `.refs/`, and which files refer to each definition. Not updated by `get_definition`, so it can be out of date |

Each file belongs to exactly one App Designer definition, and its path identifies that definition. A record is its `record.yaml` plus any view SQL next to it.
In a path, `%XX` is a character of the name that a file name can't have, or a dot inside one of its dotted parts, as two hex
digits: `A:B` is `A%3AB`, `AUX` is `%41UX`. When two names differ only in case, one of them has a letter written so too, because
Windows would take them for one file: roles `BUYER` and `Buyer` are `BUYER.yaml` and `B%75yer.yaml`. Inside the files, names are
written as they are.

## Changing things

- Before you edit files, call `report_progress` with them and a few words on what you're doing; call it
  again when you move to other files. The developer sees your note in review until you submit them.
- Edit files in place. A file that differs from what sync last wrote counts as a proposed change,
  and sync will not overwrite it.
- Leave git alone: don't commit, stage, stash, reset or check out anything, and don't create a
  repository. AppRefiner's commit in this folder is the baseline your changes are compared with;
  committing would make them look like no change at all. Plain file edits are all it needs.
- After an AppRefiner upgrade, sync may write keys your files don't have yet: call `sync_project` before
  you carry on with pending work. A file you had changed keeps your version, so take the database's
  (`get_definition`, or the `databaseVersion` copy a refused `submit_changes` gives) and make your change
  again in it. Never submit your old file: every key it lacks reads as a key you took out.
- To propose a new definition, create a file at the path it would have.
- To propose deleting a definition, delete its file.
- Any other file outside `.docs/` reads as a proposed new definition (apart from `AGENTS.md`,
  `CLAUDE.md`, `.gitignore` and `.mcp.json` here at the root), so put documentation, scratch files and
  anything else that isn't a definition in `.docs/`.
- Files under `.refs/` are read-only context; changes there are never applied.
- How changes get into App Designer: the developer reviews each changed file. PeopleCode (`.pcode`)
  is put into the program's App Designer editor for them to check and save. AppRefiner applies fields,
  records, SQL and HTML objects, App Engine programs, process definitions, recurrences and jobs,
  queries, connected queries, query access trees, access groups, pages, components, menus, portal folders and content references,
  permission lists, roles and the REST kinds itself: see the sections below. Other definition YAML is applied by hand, so treat it
  mainly as reference: when the code needs another definition changed or created, ask for it with
  `request_definition_work` (below) when it's available; otherwise describe it in
  `.docs/changes.md`, in the order it has to be done, listing the code files that depend on each change.
- Only files you submit can be applied (`submit_changes`, below). Submit a file as soon as you're done
  with it, not at the end of everything. Changing a submitted file takes it back until you submit it again.
- New definitions in `.docs/changes.md` must have names within the limits under "Names" above.
- PeopleCode for a definition that doesn't exist yet (an event on a record that hasn't been created,
  a method of a class not created in its package yet) waits until that definition exists. When no
  file of yours creates it, list it in `.docs/changes.md` too.
- `Declare Function X PeopleCode REC.FIELD EVENT` from one of your own programs is applied in order: that program first (it must define `X`), in the same Apply; programs declaring each other's functions go together.
- `All()`, `None()`, `AllOrNone()`, `OnlyOne()` and `OnlyOneOrNone()` take only record fields and Local/Global/Component variables or parameters (array elements and `&rec.FIELD.Value` too): an instance variable, property, constant or any other value doesn't compile; and `SQLExec` / `&sql.Fetch` outputs can't be an instance variable, property or constant (it compiles, but every run fails). Copy into a local variable first (`Local number &t = &total;`), or fetch into a local and assign it after.
- A comparison, `And`, `Or` or `Not` used as a value (assigned, declared, passed to a function or method, returned, after `When`) must be wrapped in parentheses as a whole, or it doesn't compile: `&b = (&a = "Y");`, `F((&x > 1));`, `&available = (Not (&tracked And (&qty <= 0)));`. Only `If`, `While` and `Until` conditions take them bare.
- Comments belong inside PeopleCode, SQL and HTML, where they survive the round trip. The YAML
  files are regenerated whole from the definition, so comments added to them are lost.
- File paths inside the files (`file:`, `view_sql`, `schema:`, `peoplecode`...) are relative to the
  project root, the folder this guide's `.apprefiner/` is in, never to the file they appear in. The one
  exception is the schema line below, which editors resolve relative to the file.
- Every YAML file starts with a `# yaml-language-server: $schema=...` line naming its schema in
  `.apprefiner/schemas/`. Read the schema before editing or creating a YAML file: it lists the
  keys a file may have and the values each accepts. A key in a file you submit that AppRefiner doesn't
  apply for that kind of file (a misspelt key, or one its schema doesn't list) is refused, naming the
  key: remove it, or find the key's name in the schema or in this guide's section for that kind. A new
  YAML file you create should start with the same line.
- In `record.yaml`, the flags under a field are decoded from `use_edit`; change the flags, not the number.
- Values named `*_code` are stored codes not decoded yet; leave them as numbers.

## Changing fields and records

AppRefiner applies `fields/<FIELD>.yaml` and `records/<REC>/record.yaml` itself: when the developer
clicks Apply in review, it makes the change in the database and reads the definition back. So edit,
create or delete the file and submit it (`submit_changes`). A change it can't apply is refused at
submit, with what to fix. Submit a new field with the record that uses it: review applies the field
first. A field or record only in `.refs/` isn't in the project and `.refs/` is never applied: fetch it
with `get_definition` and `add_to_project: true` (below), which adds it to the project and writes it as a
project file, and change that file.

Fields:

- New field: create `fields/<FIELD>.yaml` with `field`, `type` (`char`, `long`, `number`,
  `signed_number`, `date`, `time`, `datetime`), `length` (char, long, number), `decimals` (number),
  `description` and `labels` (at least one: `id`, `long` up to 30, `short` up to 15, one `default: true`;
  the field's name is the usual label id).
- `format`: a char field without it is upper case (0, App Designer's default), so what users type is
  upper-cased. Give `format: 6` (mixed case) for names, descriptions, comments and other free text.
  Others: 1 name, 2/10 phone, 3/11 postal code, 4 SSN, 7 raw binary, 8 numbers; time and datetime 12 / 13.
- `owner_id`: an owner ID from the database (e.g. `PPT`), or leave it out.
- `translate_values` (char fields of length 4 or less): a list of `value`, `long` (up to 30, the
  drop-down shows it), `short` (up to 10), and optionally `effective_date` (default 1900-01-01) and
  `status` (`active` default / `inactive`). Values can come with the new field or be added, changed
  and removed later; removing deletes the row, so set `status: inactive` to retire a value data uses.
  For a drop-down, also set `translate_table_edit: true` on the field in each `record.yaml` that has it.
- A number's `length` is the stored length: integer digits plus decimals, +1 if it has decimals, +1 if
  signed (a signed 7.2 number is length 11). That's how synced fields show it.
- Change a field: its `length` / `decimals`, `description`, `format`, `owner_id`, `translate_values`
  and `labels` (add, change, remove; another label must be default before the default one goes). The type can't change. Records using a field
  whose size changed need building (altering).
- Delete a field: delete its file. It must be off every record first: remove it from their `record.yaml`
  files and submit those with the delete.
- Not applied: `format_length`, `display_format` and `format_family` (custom formats), `use_edit` (edits are set per
  record, in `record.yaml`).
- `image`, `image_ref` and `attachment` fields aren't created from a file. An image field's `image_format`
  (`jpg`, `png`, ...) is read-only: a change to it is refused; set it in the field's properties in App Designer.

Records:

- New record: create `records/<REC>/record.yaml` (`record`, `type`, `description`, `fields`). Types:
  `table`, `view`, `derived`, `subrecord`. A view also needs `records/<REC>/view.sql` (its SELECT),
  submitted with it.
- Tables (and temporary tables) have `tablespace:`, the tablespace the table is built in. Leave it out
  of a new table to use the one chosen in the review window's "New tables in" list (PTAPP unless the
  developer picked another), or give one that `find_definitions` (`kinds: ["tablespace"]`) lists.
  Changing it on an existing table needs a rebuild, and only the generic row changes (a table with
  platform-specific rows gets a warning); leaving it out keeps the current one. Views, derived records
  and subrecords have none.
- Change a record: the `fields` list order is the record's field order. You can add, remove and
  reorder fields and subrecords (`subrecord: true`), and change a field's flags, `prompt_table`,
  `default_value` / `default_from`, `set_control_field`, `currency_control_field` and `label_id`, and the
  record's `description`, `long_description` and related records (`optimization_delete_record` among them).
- `optimization_delete_record` is the record's optimization delete record: one that exists, or one whose
  `record.yaml` you submit too. The optimization trigger flag isn't in the file: saving the record sets it
  when there's a delete record and clears it when there's none.
- `currency_control_field` on an amount field names the field of the same record that holds its currency
  code. The currency use code follows from `currency_control_field` (1 on the amount, 2 on the field it
  names, which you don't mark); `currency_control_use_code` appears only on rows that don't fit, with the
  stored code, and is applied as given. A `currency_control_field` that names a field which isn't on the
  record or its subrecords is applied with a warning; a name that is no field is refused.
- Delete a record: delete its `record.yaml` (and `view.sql`). Refused while pages, components or
  record PeopleCode use it, or other records use it or name it as their optimization delete record.
  The delete takes the record's PeopleCode with it, so it is also refused while the database has a program
  this session has no synced copy of, or a newer version of one: call `get_definition` `record:<REC>` first,
  which brings every program the record has (the ones that aren't in the project under `.refs/`), then submit
  the delete again.
- Every field on a record must exist, or be created by a `fields/<FIELD>.yaml` you submit too. `record.yaml`
  doesn't have a field's `type` (a file from an older sync does, and it is ignored): the type belongs to the
  field, so change the field's own file to change it.
- For the type and length of a record's fields, before you write SQL or PeopleCode on it, call `get_record_fields`
  (below) with the record: it asks the database, also for a record that isn't in the project.
- Before you change a field's size, or delete a field or record, call `find_usages` `field:<FIELD>` (the records
  that have it) or `find_usages` `record:<REC>` (the PeopleCode on it and the pages that show it). Neither finds
  every use: read what the answer says wasn't looked at.
- Not applied from `record.yaml`: `indexes` other than the key index `_` (which follows the key
  flags), `raw`, `owner_id`, and `peoplecode` and a field's `type` in a file from an older sync (leave them as
  they are or take them out). Changing the record's type or name is refused.
- Read-only, set in App Designer: `ddl_parameters` (the record's: Tools > Data Administration >
  Record DDL; an index's: Tools > Data Administration > Indexes > Change Record Indexes, Edit DDL) and
  an index's `custom_order` (its key order set by hand: Tools > Data Administration > Indexes > Change
  Record Indexes, Custom Order). A change to them is refused, and a new record's DDL parameters and
  custom key order aren't set from the file.
- After Apply the developer still builds the record (creates or alters the table) in App Designer.

SQL objects (`sql/`) are applied by AppRefiner too:

- New SQL object: create `sql/<NAME>.sql` (the statement; names A-Z, 0-9 and _). It's the GBL statement for
  every platform. A market or platform variant is `sql/<NAME>.<MARKET>.sql`, `sql/<NAME>.<PLATFORM>.sql` or
  `sql/<NAME>.<MARKET>.<PLATFORM>.sql` (platforms as synced, e.g. `ORACLE`, `MSSQL`, `DB2UNIX`).
- Change a statement: edit its file. The text is saved as you write it.
- Delete a variant: delete its file. Delete the SQL object: delete `sql/<NAME>.sql` and its variant files.
  Refused while stored PeopleCode uses `SQL.<NAME>`, unless your changes to that code remove the use.

HTML definitions (`html/`) are applied too. `html/NAME.html` is the HTML definition's text, exactly as stored. Add a
file to create one (NAME: A-Z, 0-9, _, up to 30 characters; a lower-case file name is upper-cased; not the name of an
existing image or style sheet). Edit it to change the text, or delete it to delete the definition (refused while stored
PeopleCode uses `HTML.NAME`, unless your changes remove that use; also refused when an image or style sheet has the
same name).
Apply saves it through %Metadata, and an edit is committed as soon as it's saved; line endings don't matter. The
developer closes the HTML in App Designer before applying it. HTML whose program would pass about 4 million characters
(several MB of text) can't be applied: ask the developer.

## Changing App Engine programs

The files under `app_engines/<AE>/` are applied by AppRefiner too: create, edit or delete them and submit them.
Names: an App Engine program has at most 12 characters (A-Z, 0-9 and _), a section and a step at most 8
(letters, digits and _).

- `program.yaml` is the program: create it for a new program, edit it to change its properties, state records and
  temp tables, delete it to delete the program. It doesn't list the program's sections or PeopleCode: they are the
  files beside it. (A file from an older sync has `sections:` and `peoplecode:` lists: they are ignored, so leave
  them as they are or take them out, and edit the section files instead.) `type` can't be changed (a new
  program is `standard`), and `owner_id` isn't set.
- Deleting a program takes all its sections and PeopleCode with it, so it is refused while the database has one this
  session has no synced copy of, or a newer version of one. Call `get_definition` `app_engine:<AE>` first: for a program
  in the project it brings every section (each market and platform, with its SQL) and all the PeopleCode the program has,
  the ones that aren't in the project under `.refs/`; then submit the delete again. Files of these that you changed are
  never overwritten (the answer lists them).
  A program where a section, or a step's PeopleCode, has more than one effective date can't be deleted from here, nor
  can such a section, step or `.pcode` file: only the latest date is read and has a file, so the delete is refused and
  the developer does it in Application Designer. The same when a program's sections can't be read at all.
- `<SECTION>[.<MKT>][.<PLATFORM>].section.yaml` is one variant of a section: create it to add the section or the
  variant, edit it to change its steps and their actions, delete it to delete the variant (the section with its
  last variant). Steps are matched by name, ignoring case. `long_description` on the section, a step or an
  action is its comments in App Designer: keep it unless the change makes it wrong.
  Left out, a new SQL action's `on_no_rows` is `continue` and a new section's `section_type` is `prepare_only`.
  A Call Section's section must exist or be in your changes, unless the call is `dynamic`.
- Refused, so set this in App Designer: adding or changing an XSLT action (its `.xsl` is read-only), a `restartable` Do Select, bulk
  `reuse_statement` and `critical_updates`.
- SQL: when a section file adds or changes an action with SQL (SQL, Do Select, Do When, Do While, Do Until), its
  `.sql` is saved in the same Apply, so submit the `.sql` with the section file. A new action needs its `.sql`,
  including the generic base text (the `.sql` without a platform suffix). When the same SQL is in the files of two
  section variants, they must match. A `.sql` edited on its own applies alone; a `.sql` with no action for it
  is refused.
- PeopleCode files are their own items: submit each `.pcode` and run `check_files` on it. Its step needs a
  PeopleCode action in the section file. A new step's `.pcode` waits for its section file to apply, and its
  effective date comes from the section file.
- Removing a step or action from a section file deletes its SQL and PeopleCode: delete those files too and submit
  them together.
- Don't rename sections or steps in place: a rename is a delete and a create (delete the old step and add the new
  one, or delete the old section file and create the new one).
- `find_usages` `app_engine:<AE>` lists the sections and PeopleCode the program has in the database now, each with
  its file (program.yaml doesn't list them): call it before you add a section to a program, in case it has gained
  parts since the sync, and `get_definition` `app_engine:<AE>` to get the files of all of them.
  It doesn't find what runs the program (process definitions, Call Section actions of other programs, PeopleCode).

## Changing process definitions, recurrences and jobs

`process_definitions/<TYPE>/<NAME>.yaml`, `recurrences/<NAME>.yaml` and `job_definitions/<NAME>.yaml` are applied by
AppRefiner too: create, edit or delete them and submit them. Submit them with what they name: review applies an App
Engine program first, then the recurrence, then the process, then the job (a nested job before the job that runs it). These
definitions are maintained in PIA (PeopleTools > Process Scheduler), not App Designer: set there what a file can't.

- Names: a process name has at most 12 characters and a recurrence name at most 30; job names are at most 8
  characters. A `description` holds at most 30. The file name is the definition's name, so `process:`,
  `recurrence:` or `job:` must match it, and a process's `type:` must match its `<TYPE>` folder and be a process
  type the database has. Names aren't renamed and a type can't change: a rename is a delete and a create (delete
  the old file and create the new one). New process and job names are upper case (a lower-case letter is refused);
  recurrence names keep their case.
- A new process or job: start from a similar definition (get it with `get_definition`) and change what differs: a
  create leaves what the file doesn't give blank or 0, priority, run location and output codes included.
- A process: an `Application Engine` process runs the App Engine program of its own name, so a new one needs that
  program in the database or its `app_engines/<AE>/program.yaml` in your changes. Its `recurrence` and each of its
  `components` must exist or be in the same submission. Its `long_description` is saved too (jobs have none).
- A job: `type` is `PSJob` (or leave it out). Its `steps` run in file order: the `step:` numbers are rewritten to 1,
  2, 3... (with a warning when they weren't). Each step's process (`type` and `process`) or nested job
  (`type: PSJob`) must exist or be in the same submission, and so must its `recurrence`, `recovery_process` and
  `components`. A job that runs itself, directly or through its nested jobs, is refused. Removing `retention_days`
  turns the job's retention override off; the days stay stored. A step's `run_always: true` saves 1; a synced
  `run_always_code` (delivered steps hold 2) is saved as it is: keep it, and don't give both.
- Processes and jobs: a process group no permission list has gives a warning: nobody can run the process or job
  until a permission list has it.
- A recurrence: `days` is a list of `sun`, `mon`, `tue`, `wed`, `thu`, `fri`, `sat`, or `every day`; `weeks` is a
  list of weeks of the month, 1 to 6 (left out: every week). `starts` is `YYYY-MM-DD HH:MM`; a new recurrence
  needs it (every delivered recurrence has a start), and it can't be removed once set. `skip_dates` (it doesn't run) and `extra_run_dates` (it also runs) are lists: each entry a date
  `YYYY-MM-DD`, or a map with `date` and `description`, `until` (`YYYY-MM-DD`) or `until_year`. `reschedule_code`,
  `adjust_days` and `adjust_code` go only on skip dates. Each date once per list.
- Lists (`components`, `process_groups`, `notify`, `distribute_to`, `event_messages`, `steps`, the date lists): one
  you change is saved whole, as the file has it; one you leave as synced isn't touched. List each entry once (steps
  may repeat a process). Event message `text` is saved only for a custom message: give it `schedule_message_code: 2`;
  text with another code is refused. A process's `notify` can't change while a stored notify row has status
  notifications set (on hold, queued...: files don't carry them): put it back as synced and change it in PIA
  (PeopleTools > Process Scheduler).
- Codes (the `*_code` values, `ib_message_log_level`, a job's `run_mode` or `run_control_security` as `code_N`)
  must be values the database already uses (or ones AppRefiner has checked save); any other is refused, so set it
  in PIA (PeopleTools > Process Scheduler). Setting `output.format_code` to 99 is refused (the manager stores
  something else); leave a synced 99 as it is.
- Refused when a file sets or changes them, so set this in PIA (PeopleTools > Process Scheduler): `retry_count`,
  `max_concurrent` and `timeout_minutes` (processes and jobs) and a recurrence's `ends`, which AppRefiner hasn't
  verified save. Leave `owner_id` out: these definitions don't store it.
- Deleting a definition something still uses waits for, or is refused by, what uses it: a recurrence a process, job
  or schedule names; a process a job's step, a job's recovery process or a schedule runs; a job another job or a
  schedule runs; an App Engine program its Application Engine process runs; a component a process or job lists. It
  waits when your changes edit or delete the file that uses it so that it no longer does (that file is applied
  first), so a job, its processes and their recurrence can be deleted in one submission; an App Engine program waits
  only for its process's file to be deleted. Otherwise the delete is refused. Schedules aren't changed from files: a
  delete a schedule still names is refused, so change the schedule in PIA first.

## Changing queries

`queries/<QUERY>.yaml` (and `queries/private/<OPRID>/<QUERY>.yaml`) is applied by AppRefiner too: create, edit or
delete it and submit it. The `.sql` beside it is for reading only: sync rebuilds it from the definition, so change the
`.yaml` (a changed `.sql` is refused; it goes with its query when the query is deleted). Read
`.apprefiner/schemas/query.schema.json` first: it lists every key and its values.

- Names: a query name has only upper-case letters A-Z, digits and `_`, at most 30 characters, and is the file name
  (`query:` must match it). A public query is `queries/<QUERY>.yaml`; a private query is under
  `queries/private/<OPRID>/`, the folder spelled exactly as the user's OPRID is stored, and `owner:` the same (a new
  file may leave `owner:` out; on an existing private query, taking it out is an owner change). Renaming a query or
  changing its `owner` is a delete and a create: delete the old file and create the new one.
- Upper case and lengths: a record's `alias` (at most 5 characters) and `record`, a field's `field` (`ALIAS.FIELD`), a
  prompt's `name` (30), `field` and `prompt_table`, and the `folder` (18) are written in upper case; a lower-case one
  you add or change is refused. Headings hold 30 characters, a prompt's `default` 254.
- Selects: a query has one `main` select, listed first (Query saves it as select 1). Every `subquery` and `union`
  names the select it belongs to with `parent:`.
- `type`: a new query is `user`, `role`, `database_agent` or `archive`, and a query's type can't change. `type: view`
  queries are created in App Designer with their record (a view query defines the Query View record of its name); an
  existing one can be edited here, and the developer then builds its record in App Designer. `defines_record`, `sql`
  and `has:` are read-only: `has:` lists rows the file doesn't show (language rows, field dependencies, header /
  footer, XSLT), which an update keeps as stored. A field with language rows or field dependencies can't be renamed,
  and deleting it deletes them (with a warning).
- Numbers are labels: keep `number:`, `select:`, `expression:` and `prompt:` as they are, even after deleting rows
  before them. A field added to a select that already exists leaves `number:` out; a new select, expression or prompt
  takes a label not used yet (the next free one). AppRefiner renumbers the stored positions and every reference to
  them on apply, so don't renumber them yourself. After Apply the file is re-read from the database, and the numbers
  in it become their positions (a field after a deleted one has a new `number:`): read the file again before the next
  change. `column:` is different: a select's columns are numbered 1 to n, each once, so after deleting a column
  renumber the ones after it (no gap).
- References: a field is `ALIAS.FIELD`, ALIAS being its record's alias (aliases are unique in the query). A field that
  a criterion, a join's `via_field`, a `links_field` or an expression's `:%S.F` names must be in its select's `fields`
  (without `column:` if it isn't shown). `field N` (field number N of the row's own select) is used only when a field
  is in its select twice, where `ALIAS.FIELD` would fit both and is refused. `field S.N` (field N of select S) is
  likewise only for such a repeated field: one of another select, and in `links_field`; otherwise `links_field` is
  `ALIAS.FIELD` too. `expression N` is an expression used as a field. Adding a second copy of a field to a select
  makes every `ALIAS.FIELD` that names the first one fit both: rewrite those references as `field N` (`field S.N` from
  another select) in the same change.
- A field's number: in a select that already exists, a field added in this change has no `number:` yet, so other rows
  can't name it as `field N` / `field S.N`, nor an expression's text as `:%S.F`, in the same change: name it
  `ALIAS.FIELD` (if it repeats a field of its select, apply first), or apply first and use the number sync gives it.
  In a new select (every select of a new query, or a subquery or union you add), a field's number is the `number:`
  you give it, or else its place in the `fields` list, so `field N`, `field S.N` and `:%S.F` name it there.
- `expressions` lists the expressions fields and expression operands use. A constant, IN list or bare prompt used only
  by a criterion is written inline in the criterion instead (`right: {value: ...}`, `list:`, `prompt:`). Editing a
  listed expression's text changes it everywhere the query uses it. A drilling URL's `url` and `links_field` are read
  from its text: change the text, not them.
- Prompts: a new prompt without `required` is required. `required_unset: true` marks a prompt stored with a blank
  required flag (neither required nor optional); take it off to set `required`. `prompt_table` is written whenever one
  is stored, whatever `edit` is. A new prompt with a `field` and no `length` takes its field's length and decimals;
  without a `field`, set `length` on a character or number prompt (and on a new character or number expression), or
  it is saved with length 0 (a warning). A prompt's `name` can't change while the query has prompt language rows
  (`has: language_rows`): they are stored under the prompts' names.
- Headings: Query shows a heading's own text only with `heading_type: text`, so a heading changed without changing
  `heading_type` warns: set `heading_type` so it shows. A field that has language rows keeps its `heading_type` (a
  change is refused). Changing the `field` of a field whose translate value is dated by another field is refused too:
  delete it and add the new one instead.
  `aggregate_function` is a field's stored Aggregate Function
  flag, written only where its expression (`aggregate: true`) doesn't already say it.
- Codes sync can't name yet (`*_code`, an operand's `type_code`) must be values the database already uses; any other
  is refused.
- Deleting a query something still runs is refused: connected queries, BI Publisher data sources, pivot grids, roles
  whose query rules use it, Data Archive templates, database agents, search definitions and cubes. The refusal names
  each with the page that maintains it: take the query out there first. Query run controls and test cases only warn
  (they stay, and running them fails). A view query's delete waits on the delete of its `records/<NAME>/record.yaml`
  in the same changes. A connected query's file in the same changes can drop the query (the file deleted, or the
  query taken out of its `queries:`): the query's delete then waits on it (see "Connected queries").
- An existing query that isn't in the project (its file only in `.refs/`, or fetched with `get_definition`) can't be
  changed from `.refs/`: fetch it with `get_definition` `query:<QUERY>` and `add_to_project: true`, which adds it to
  the App Designer project and writes it as a project file (`queries/<QUERY>.yaml`): edit that file.
- Query access: Query Manager lists a query only when the user may query its records. A record the change adds that is
  in no active query access tree (and in no tree file of your changes) warns "Query Manager won't open this query until
  <RECORD> is in a query access tree". Put the record in a tree as "Query access" below says, and submit the tree
  with the query.

## Connected queries

`connected_queries/<NAME>.yaml` is applied by AppRefiner too: create, edit or delete it and submit it. Only public
connected queries are applied; a private one (and any file below a sub-folder) is refused: it is made and changed in
Connected Query Manager. Read `.apprefiner/schemas/connected_query.schema.json` first: it lists every key and its
values.

A connected query joins queries into one nested XML for BI Publisher: a root query, and queries under it, each
joined to its parent by relations (a field of the parent query equal to a field of the child):

```yaml
connected_query: <NAME>
description: <DESCRIPTION>
queries:
  - query: <QUERY>
  - query: <CHILD_QUERY>
    parent: <QUERY>
    relations:
      - parent: A.<FIELD>
        child: A.<FIELD>
```

Submit it with the query files it needs: review applies the queries first, then the connected query. The developer
then makes a BI Publisher data source on it in PIA.

- Names: the connected query's name has only upper-case letters A-Z, digits and `_`, at most 30 characters, and is
  the file name (`connected_query:` must match it). Connected query and query names are stored upper case; a
  lower-case one is refused with the upper-case spelling. A rename is a delete and a create. `description` holds 30
  characters, `owner_id` 4 (a value of OBJECTOWNERID). `status` is `active` (left out), `inactive` or `in_progress`;
  BI Publisher's data-source lookup lists only active ones.
- `queries:` is ordered, and the order is what is stored (no sequence numbers are written): the first entry is the
  root query, with no `parent` and no `relations`; every other entry names its `parent:`, a query listed earlier (a
  parent before its children), and has at least one relation (at most 99). A query is listed once; at most 999.
- Relations: `parent:` is an output field of the parent query and `child:` an output field of the entry's own query,
  each named as their query files show them: `ALIAS.FIELD`, or the field's `name:` when it has one (an expression).
  A query's output fields are its main select's fields with a `column:`. Names are matched without case, and a
  relation name is stored as the query spells it: a few delivered relations are mixed case (`SetID`); keep the stored
  spelling. Read the queries' files first: `queries/<QUERY>.yaml` in the project or `.refs/`, else fetch them with
  `get_definition` `query:<QUERY>` (`get_definition` `connected_query:<NAME>` fetches an existing connected query, not
  its queries: ask for both in one call).
- Queries: only public user queries (`type: user`) can be used, not disabled ones; a view, role, database agent or
  archive query (`type: view`, `role`, `database_agent`, `archive`) is refused. A query added by a query file in the same changes is
  waited on, and so is one whose file is changing, so the relations are checked against the fields it will have.
  Connected Query Manager runs a connected query only for a user with query access to the records of every one of
  its queries: each query needs query access (see "Query access"), and a query the change adds whose record is in no
  active query access tree warns.
- `properties:` holds only the properties that differ from their default (false): `ExecutionLog`,
  `IgnoreRelFieldOutput`, `IsDebugMode`, `ShowEmptyXML`, `ShowFormattedXML` and `SupportsOrderBy`. Values are
  unquoted YAML booleans (`SupportsOrderBy: true`, not `'true'`). Taking a property out sets it back to the default.
- Leave each entry's `effective_date` and `order_by` as synced unless there is a reason: nothing derives them.
  `effective_date` is `equal_to`, `not_greater_than`, `less_than`, `not_less_than` or `greater_than`; `order_by:
  true` goes with `properties: SupportsOrderBy: true` (it warns without it).
- `has:` is read-only: it lists what the stored connected query has that the file doesn't show (`language_rows`,
  `xslt`, `temp_tables`), which an update keeps as stored. A connected query with temp tables can't have its
  `queries:` changed or be deleted here (Connected Query Manager generates its temp tables and App Engine program);
  its description, status, owner and properties can be.
- Checks apply only to what the change adds or alters: an entry or relation left as stored isn't judged, and an
  unchanged `queries:` list is left alone, whatever it holds. After the save, Connected Query Manager's own check
  judges the whole definition. When it already refused the stored definition before the change, with the same
  reason, the apply still succeeds and its result says Connected Query Manager "already refused this definition
  before the change": the fault is in rows the change didn't touch. Tell the developer, who fixes it in Connected
  Query Manager. When the developer has no query access to one of the queries, the check can't run: the apply still
  succeeds and its result says "Connected Query Manager check skipped: no query access to <QUERY>". Tell the
  developer, who can open it in Connected Query Manager as a user with query access to it.
- A stored connected query whose rows AppRefiner can't edit (no root or several, a query listed twice, a parent
  after its child and the like): the plan refuses any change and says why, so change it in Connected Query Manager;
  it can still be deleted here.
- An existing connected query that isn't in the project (its file only in `.refs/`, or fetched with `get_definition`)
  can't be changed from `.refs/`: fetch it with `get_definition` `connected_query:<NAME>` and `add_to_project: true`,
  which adds it to the App Designer project and writes it as a project file (`connected_queries/<NAME>.yaml`): edit
  that file.
- A delivered connected query (last saved by PPLSOFT) isn't deleted, and changing one warns: an upgrade can replace
  the change, so a copy under a new name is the safer place for it.
- A change to `queries:` of a connected query a BI Publisher data source or a search definition uses warns: the data
  source's schema and sample data need regenerating, and the search definition's attributes name its queries.
- With the queries: deleting a query a connected query uses waits on that connected query's file in the same changes
  when the file is deleted or no longer lists the query; otherwise it is refused. A query update that removes an
  output field a stored connected query relates on is refused unless that connected query's file in the same changes
  takes the relation out. Such a query update doesn't wait for the connected query file: it can apply while the
  connected query file's own plan is refused, which leaves the stored connected query relating on a field the query
  no longer has. Fix the connected query file's problems before applying the query.
- Delete the connected query first, then its queries: delete its file (and the query files) and submit them together.
  A delete is refused while a BI Publisher data source (PSXPDATASRC, type CQR) or a search definition (Search
  Framework, source type C) names it: point them at something else or delete them in PIA first. Run controls and
  search terms that name it only warn. After the delete, the developer removes it from the App Designer project.

AppRefiner can't do: private connected queries, the `queries:` or delete of ones with temp tables, language rows,
XSLT, and BI Publisher data sources and reports (made in PIA).

## Query access

A record is queryable when it is under a group of an active query access tree and one of the user's permission lists
is granted that group or one above it. A grant with `accessible: false` cuts that sub-group (and everything under it)
out of a grant above it. Administrators (PeopleSoft Administrator role) see every record of every active access tree
without a grant.

Three files, each with its own part and nothing of the others':

- `trees/<TREE>.1900-01-01.yaml`: the tree (structure `ACCESS_GROUP`): `description`, `status`, `category`, and its
  `groups:` with their `records:`. It doesn't say who is granted a group, or a group's description.
- `access_groups/<GROUP>.yaml`: the group: `access_group`, `description` (30), `long_description`. It doesn't say
  which trees the group is in, or who is granted it.
- `permission_lists/<CLASSID>.yaml`: the grants, `query_access:` rows of `tree` and `access_group`.

A tree or group file that lists no permission list doesn't mean nobody is granted it: call `find_usages`
`access_group:<GROUP>` for the trees a group is in and the permission lists granted it. Files synced before
2026-12-30 have a group's `granted_to` and `description` in the tree file, and `trees:` in the group file: they
aren't written any more and are ignored. Leave them as they are or take them out; a changed one is refused with the
file to change in its place (the permission list's for a grant, the group's for a description, the tree's for where
a group sits).

To make records queryable, write and submit together; review applies them in this order:

1. `access_groups/<GROUP>.yaml`: `access_group`, `description`.
2. `trees/<TREE>.1900-01-01.yaml`: `tree`, `effective_date: 1900-01-01`, `status: active`, `description`,
   `structure: ACCESS_GROUP`, and `groups:` with one root `access_group: <GROUP>` and its `records:`.
3. `permission_lists/<CLASSID>.yaml`: a `query_access` row (`tree`, `access_group`) on the list the users have.
   Administrators need no grant. When the developer hasn't said which permission list, ask which permission list to
   grant; don't guess.

Rules:

- Prefer a new tree of your own (a `ZZ_` name, or the site's prefix) over a delivered one: an upgrade can replace a
  delivered tree (last updated by PPLSOFT), and changing one warns. A delivered tree isn't deleted: take its records
  out or stop granting it instead.
- A tree has exactly one root group; other groups go under it (`groups:`), each group once in the tree. A group's
  `records:` entry is a record name, or `record:` (the record) with its own `records:` for records nested under a record. No
  group goes under a record. A grant on the root group covers the whole tree.
- Names are upper case: a new tree at most 18 characters and a new group at most 20 (both A-Z, 0-9 and `_` only), a
  record node at most 15; descriptions at most 30. Each group and record a tree names must be in the database, or be
  created by a group or record file in your changes (the tree waits for it).
- The file name and `tree:` / `effective_date:` agree, and neither changes. A rename is a delete and a create,
  submitted together. A tree has one effective date, and a file for a tree that is stored with another date is
  refused: to move a tree to another date, delete its file and have that applied first, then add the file at the new
  date.
- An existing tree or group that isn't in the project: fetch it with `get_definition` `tree:<TREE>` or
  `get_definition` `access_group:<GROUP>`. That writes it under `.refs/`, to read; to change it, fetch it with
  `add_to_project: true`, which adds it to the App Designer project and writes it as a project file
  (`trees/<TREE>.<EFFDT>.yaml`, `access_groups/<GROUP>.yaml`): edit that file. Creating one that already exists is
  refused.
- A change to the nodes rewrites every node of the tree. If the tree was changed in the database since the sync, the
  rewrite undoes those changes: re-sync first (`sync_project`). A tree whose stored rows fail the nesting rules
  (delivered `QUERY_TREE_BI`, `QUERY_TREE_GL` or `QUERY_TREE_RTBL` on some databases) can't be changed here: fix it in
  Tree Manager.
- Trees are applied on Oracle only, and only when tree locking is off (PSOPTIONS.USETREELOCKING is N); elsewhere the
  plan says so, and the tree is changed in Tree Manager.
- A grant's `accessible: false` is written only for a grant that isn't accessible. To make it accessible, take
  `accessible: false` out (`accessible: true` isn't allowed).
- A grant names a group of the tree as the database has it or as your tree file in the same changes has it (then the
  grant waits for the tree). To swap which group a list is granted while the tree file swaps the group, it takes
  three applies: the list with only the old grant taken out, then the tree, then the list with the new grant.
- Page rows of a permission list that the file shows without `bar`, `component` and `page` (menu-level PeopleTools
  access) are kept as stored and can't be changed through the file. `component_interfaces` isn't applied at all: any
  change to it is refused (a row with no method included), so leave it as synced.
- Delete in reverse order: the grants (permission lists) first, then the tree, then the groups. A tree or group still
  granted, or a group still in a tree, is refused unless your changes take that out too.
- The queries warning covers the records a query selects from, not its prompt tables.
- To see where a group is used now, before you move, regrant or delete it, call `find_usages`
  `access_group:<GROUP>`: the trees it is in and the permission lists with a row for it, once for each tree the row
  is for (`detail` names the tree). One listed as `access off` gives no access in that tree, but its row still has to
  go before the group does.
- Query Manager sessions already open may need to sign out and back in to see a change. When the database keeps the
  query access list cache (PSQRYACCLSTRECS has rows) the plan warns: the change shows only after App Engine
  PSQRYACCLIST runs, which the developer starts.

AppRefiner can't do: trees of other tree structures (department, account...) or under a SETID folder (reference only:
change them in Tree Manager), a second effective date of a tree, renames, levels, and running PSQRYACCLIST.

## Building a REST service

AppRefiner also applies application classes (creating their packages), documents, messages, services,
service operations, permission lists and roles, the same way: write the files, submit them, and the
developer applies each in review. Submit everything together: an item whose dependency is in your
other files waits for it, and review applies them in this order:

1. `integration_broker/documents/<PKG>/<DOC>.<VER>.yaml`: `document`, `package`, `version`,
   `description`, `elements` (each `name`, `type: string` (or `type_N` with a code copied from a synced
   document), `length`, `required`, optional `values`). Flat documents only: compound and collection
   elements are refused for now. Use one document for the URI parameters (each `{name}` in a URI
   template is an element) and the JSON bodies, or several.
2. `integration_broker/messages/<MSG>.yaml`: `message`, `description`, `versions` (each `version`,
   `type: document` and `document: PKG/DOC.VER`, or `type: nonrowset`). Rowset messages are refused.
3. The handler class: `app_packages/<PKG>/[<SUB>/]<Class>.pcode`. A new class's package and
   subpackages are created first (Apply creates them, then the code is applied). Fetch a delivered
   handler to copy its shape (`get_definition`); it implements `PS_PT:Integration:IRequestHandler`.
4. `integration_broker/services/<SERVICE>.yaml`: `service`, `description`, `type: rest_provider`.
5. `integration_broker/service_operations/<OP>.yaml`: `service_operation`, `service`, `description`,
   `type: rest_provider`, `default_version`, `rest` (`method`, `uri_templates`, `uri_document:
   MSG.VER`), `versions` (each `version` with `request` / `response` / `fault`: `message: MSG.VER`,
   `content_type`, `status_code`), `handlers` (each `name` such as `REQUESTHDLR`, `type: on_request`,
   `app_class: PKG:Class`, `method: OnRequest`; leave `implementation` out or write `ApplicationClass`).
   A routing's `from: ~~ANY~~` means any node, and `~~LOCAL~~` (in `from` or `to`) means this database's
   default local node: sync writes it for a local end, and Apply resolves it, so the file works in
   another database whose local node has another name. One operation per method, named `<NAME>_<METHOD>`
   (`ZZ_ORDER_GET`, `ZZ_ORDER_POST`), and every method's operation has the same `alias: <NAME>`
   (`ZZ_ORDER`): the alias ties them into one REST resource. Without `alias`, Apply uses the name less
   its `_<METHOD>` suffix. Without `routings`, Apply adds `<OP>_RT` from any node to the default local
   node.
6. `permission_lists/<CLASSID>.yaml`: `permission_list`, `description`, `service_operations` (each
   `service_operation`, `full_access: true`). Without this nobody can call the operation.
7. `roles/<ROLE>.yaml`: `role`, `description`, `permission_lists`. Static roles only. A user gets the
   role in User Profiles (not from a file). Role names keep their case (`BUYER` and `Buyer` are two
   roles): the file name and `role` are the role's name exactly.

A `status_code` must be one Integration Broker offers. Response: 200, 202, 204, 205, 206, 207, plus 201
(POST only) or 203 (GET only). Fault: 400, 403, 404, 405, 406, 409, 410, 411, 412, 415, 416, 417, 422,
423; there is no 500 or 401 (use 400 for a general failure). Apply refuses any other code.

A `description` holds at most 30 characters (documents excepted); put more in `long_description`
where the kind has one. Apply refuses a longer one.

To see what uses one of these now, call `find_usages`: `service:<SERVICE>` gives its operations,
`service_operation:<OP>` the permission lists that grant it, and `document:<PKG>/<DOC>.<VER>` the messages on
it. Call it before you change or delete one: a file shows at most what was there at the last sync.

Deleting a service operation's file deletes its versions, handlers and routings with it. It is refused while the
database has one that the file, as it was synced, doesn't have (added since: nobody looked at it). A file you
deleted is kept as yours and isn't read again, so: the developer rejects the delete, you call `get_definition`
`service_operation:<OP>`, which reads the operation again, and you delete the file again if it should still go.

Each fact is in one file only: an operation is in a service by the `service` of its own file, a message
uses a document by its own file, and who may call an operation is `service_operations` in the permission
lists' files. So a service file has no `operations`, a document file no `messages` and an operation file no
`security`, and that isn't "none": the lists above come from `find_usages`. Files synced before 2026-12-30
have these keys: they aren't written any more and are ignored. Leave them as they are or take them out; a
changed one is refused with the file to change in its place. The developer's load references goes from a
service to its operations, and no longer from an operation to the permission lists that may call it. Delete
in reverse order: a role with users, a permission list a role still has, an operation a permission list grants,
a service with operations, or a message an operation uses is refused. Not applied yet: renames,
SOAP and REST consumer operations, removing a version, handler or routing from an operation, and a
permission list's `component_interfaces`; `can_start_application_server` and `allow_password_email`
are refused.

## Building a classic component

AppRefiner applies classic pages, components, menus, portal folders, content references and permission list page
and web library (iScript) access too. Write the files, submit them together, and the developer applies each in review. An item
whose dependency is in your other files waits for it. Review applies them in this order:

1. `fields/<FIELD>.yaml` for each new field, and `records/<REC>/record.yaml` for the record the page
   shows (see "Changing fields and records"). A derived work record (`type: derived`) needs no build.
   A push button is bound to a field of a record, like any other control.
2. `pages/<PAGE>/page.yaml`: `page`, `description`, `controls`. A control is a map whose first key is
   its type. `edit_box`, `drop_down`, `long_edit`, `check_box`, `radio_button` and `push_button` take
   `REC.FIELD`; `static_text` takes its text; `group_box` and `frame` a label. A `grid` (its
   `columns:`) or `scroll_area` (its `controls:`) takes `record:` and holds the next scroll level down.
   `group_box` and `frame` hold `controls:` at the same level. Also `subpage`, `secondary_page` and
   `horizontal_rule`. A bound control with no `label:` shows the field's label. `label:` alone gives a
   fixed text label, which no longer follows the field. `label_type` says where a label comes from:
   `none`, `text`, `short`, `long`, `xlat_short`, `xlat_long`, `image` or `message`.
   `label_type: long` or `short` follows the field's label and its translations, and `label_id` picks a
   label other than the field's default; under them `label:` is the text that label gives, not a setting
   (set `label_type: text` to give your own text). `none` hides the label. `xlat_long` and `xlat_short`
   are a radio button's translate value; `image` and `message` are set in App Designer (a new control
   copied with one gets its type's default label). A `group_box: REC.FIELD` with `long` or `short`
   follows that field's label. A `push_button` is a button; `style: hyperlink` makes it a link. Leave
   `level` out: nesting sets it. A `drop_down` on a field with a prompt table (and no translate values)
   lists that table's rows: give `prompt_field:`, the table's field it shows (`DESCR`).
   The page's Use tab: `page_size` is `portal_800x600` (570 x 330) on a new standard page that
   gives neither it nor `size:`, and `custom` when only `size:` is given; a new subpage is `custom`, sized
   to its controls; `page_size: auto` is a secondary page's size, and what a new one gets (a fluid page
   can have `page_size: auto` too). `page_size: code_N` is a stored size with no name: a new page copied
   with it gets its type's default size. `adjust_layout_for_hidden_fields: true` is for any page.
   `ok_cancel_buttons`, `close_box` and `disable_modal_display_unless_domodal: true` are for secondary
   pages: a secondary page has both buttons unless the file says `false` (a fluid page has neither
   button unless the file says `true`). `popup_menu:` names a popup menu that exists (one isn't created
   from a file: make it in App Designer first), on the page or on a control.
   On a control: `field_style` and `label_style` are style classes; `rows` is how many rows a grid or
   scroll area shows; `name:` is its page field name (delivered pages give two subpages or grids the
   same one; a copy keeps that, with a warning). A control's `deferred_processing: false` turns off
   Allow Deferred Processing, which is on when left out. A new `invisible: true` control isn't modifiable
   by JavaScript unless `invisible_modifiable_by_javascript: true` says so. `display_format_code` is a
   stored number to copy from a synced control of the same type, not to compose.
3. `records/<REC>/<FIELD>.FieldChange.pcode`: a push button's code (its `action` is `peoplecode` when
   left out). It waits for your record file and is applied after it in the same Apply (page, component
   and menu PeopleCode wait for their file the same way). Run `check_files` on it.
4. `components/<COMP>.<MARKET>/component.yaml`: `component`, `market`, `description`, `search_record`
   (`INSTALLATION` when the component has no keys), `actions` (at least one) and `pages` (each `page`
   and `label`). Leave `structure`, `subpages` and `secondary_pages` out: they come from the pages, and
   no synced component.yaml has them (one synced before 2026-12-29 does; they are ignored there).
   Left out, a new component gets App Designer's Internet tab settings as: `processing_mode: deferred`;
   `toolbar` shown with `buttons` `save`, `cancel`, `refresh`, `notify` (plus `return_to_list`,
   `next_in_list`, `previous_in_list` when it has a `search_page` or its search record has keys);
   `pagebar` shown with all its links; `multi_page_navigation: {folder_tabs: true}` when more than one
   page is visible (else no tabs). The plan names each default it applies. To choose, write them:
   `toolbar: {show: true, buttons: [save, cancel, ...]}` (no `save`, no Save button),
   `multi_page_navigation: {folder_tabs: true, hyperlinks: false}` (without tabs, hyperlinks or a
   `next_page_in_component` button only the first page can be reached), `processing_mode: interactive`.
   On an existing component any of these keys left out (a whole block or a key inside it) is unchanged;
   `[]`, `0` or `false` written out clears it. `disable_save: true` hides Save whatever `buttons` says.
   `use_code` (PNLGRPUSE, on classic and fluid components, not decoded yet) is read-only: a change to it
   is refused, and a new component's isn't applied.
5. `menus/<MENU>/menu.yaml`: an item in a bar (`item`, `label`, `component`, `market`). Add it to an
   existing menu, or make a new one (`menu`, `label`, `bars`).
6. `permission_lists/<CLASSID>.yaml`: `pages` rows (`menu`, `bar`, `component`: the menu item's name,
   `page`: the page's item name on the component, `actions` and `authorized_actions`: 1 add,
   2 update/display, 4 update/display all, 8 correction). Users get it through a role
   (`roles/<ROLE>.yaml`).
7. `portal_registry/<PORTAL>/<FOLDER>/.../<CREF>.yaml`: `content_reference`, `portal`, `label`,
   `target` (`type: component`, `menu`, `component`, `market`) and `security` (`permission_lists:` or
   `roles:`, at least one). Put it in its folder's directory. Find an existing folder with
   `find_definitions` (`kinds: ["portal_folder"]`, `name` or `description` for its label, `portal` if
   not EMPLOYEE): each match gives its `contentReferenceDirectory`. Submit says where a folder is if
   the path is wrong. A portal has one content reference per component URL. A new content reference's
   name is upper case; an existing one keeps its stored case (the synced file's name).
   For a new folder, make a directory named for it inside its parent folder's directory holding
   `portal_registry/<PORTAL>/<FOLDER>/.../<FOLDER>/_folder.yaml`: `folder` (the directory's name),
   `portal`, `label`, and `security` (the permission lists or roles of the content references you put
   in it) or `public: true`. Content references and folders in it wait for it. Navigation shows a content
   reference only through its folders: each permission list or role in its `security` must also be on its
   folder and on every folder above it, unless that folder is public. Add missing ones to those folders'
   `_folder.yaml` `security` (submit warns about each). Deleting `_folder.yaml` deletes the folder once
   nothing is left in it; folders aren't moved.
   `sequence` (where a content reference or folder sorts in its parent folder) is 0 to 9999. Left out on
   a new one, it is one past the parent's highest sequence, or, when that would pass 9999, the highest
   number from 1 to 9999 that the folder's entries don't use (submit warns).

Positions: `at: [left, top]` and `size: [width, height]` are App Designer pixels, absolute on the page
(not relative to a group box). Both are optional on a new control. A missing `size` comes from the type
(an edit box's width from the field's length). A missing `at` puts the control 8 px below the one before
it in the same list, at the same left edge; the first one goes at 8, 8 on the page, or inside its
container. Grid columns have no `at`; give `size: [width, 15]` or nothing. An edit box's, drop-down's or
long edit's label sits left of its `at` (a check box's to the right); a missing `at` moves right to fit it.
Rather than work out pixels, leave them out and call `layout_page` on the file: AppRefiner measures the
labels, lines the fields up and writes `at` / `size` in. `preview_page` returns a picture of the page with
any overlaps listed; check it before you submit.

Edits: existing page controls can be moved, resized, relabelled and deleted, and new ones added anywhere.
On an existing link button (`action: external_link` or `internal_link`) `new_window: true` opens the link
in a new window, and taking it out turns that off. On an existing `html_area` with constant text, `html:`
is that text: change it and the new text replaces the stored one. Neither control is created from a file.
Existing controls, component pages and menu items keep their order. Read the schemas for what else is
refused. Deletes go in reverse order: a page a component uses, a component a menu opens, or a menu item
a permission list or content reference names is refused while that use stays.

Deleting a page, a component or a component interface takes its own PeopleCode with it (a page's is the page's
`Activate`, not the PeopleCode of a component it is on). As for a record, the delete is refused while the database
has a program of it that this session has no synced copy of, or a newer version of one: call `get_definition`
`page:<PAGE>`, `component:<COMP>.<MARKET>` or `component_interface:<CI>` first, which brings every program it has
(the ones that aren't in the project under `.refs/`), then submit the delete again. A program file of it that you
changed or deleted in the same changes is kept as yours: the developer rejects that change first.

What uses a page, and where it sits: before you change or delete a page, call `find_usages` `page:<PAGE>`. It gives
the components the page is on (itself or through other pages) with its level, scroll and rowset path in each one's
buffer, the components it is the search page of, and the pages that have it as a subpage or secondary page. Before
you write PeopleCode that walks a component's rowsets, call `get_component_structure` with `<COMP>.<MARKET>`: the
records and fields at each scroll level, with the path to each rowset. Both ask the database, so they don't show
changes you haven't had applied. The files don't have these facts: a page.yaml has no `used_by` or `embedded_in`, and
a component.yaml no `structure`, `subpages` or `secondary_pages`. A file holds only what its own definition stores,
so that a change to one definition never changes another's file. A file synced before 2026-12-29 may still have
those keys: they are as of that sync, nothing reads them, and you can leave them or take them out. Changing one
changes nothing: a component's `pages:` puts a page on it, a subpage or secondary page control on the placing page
puts a page on a page, and a component's buffer follows its pages' controls.

Text from the message catalog: a label or static text with `label_type: message` has `message_set` and
`message_number` and no text (`static_text: ""`, no `label:`). The text is the message's: read it in the
message's own file under `message_catalog/` (`get_definition` `message_catalog_entry:<SET>.<NUMBER>` fetches it).
It is shared by every page and program that names the message, and AppRefiner doesn't apply message catalog
changes: to reword it, ask the developer (the message catalog is maintained online, in PeopleTools). `layout_page` and `preview_page` read the message's text from the database to
measure and draw the control. For text of the page's own, write `label:` (or the text after `static_text:`) with
`label_type: text`. A `pages/<PAGE>/layout.txt` in a folder synced before 2026-12-29 is an old drawing: it isn't
written any more and nothing is applied from it. The next sync removes one you didn't change; one you changed
goes, with your change, when its page is read again (`get_definition` says so). Call `preview_page` for a drawing.

Fluid pages (`fluid: true`) use the same page.yaml: you give at / size, and inside the page's first group
box a control belongs to the group box whose rectangle holds it, as on classic pages. On a fluid page the
tab order is also the order on screen. `fluid_style` is the style class(es) used on every screen;
`fluid_styles` overrides them for small, medium, large or extra_large screens only.
Group boxes lay a fluid page out: a new group box on a fluid page is layout-only (`group_box_type_code: 5`).
Start a fluid page with one page-wide layout group box and list every control inside it: PIA renders
everything after the first group box inside it, whatever its at.
A component file with `fluid: true` makes a new fluid component: put fluid pages on it, and its toolbar's
`fluid_header` gets all six actions unless you name them. An existing component's `fluid` isn't changed,
and its `fluid_*_code` values and `use_code` are read-only; `small_form_factor_optimized` can be set on a fluid one.
A fluid content reference: give `fluid: true` and a parent folder under PORTAL_GROUPLETS (Fluid Pages);
a new fluid content reference gets the fluid defaults.

## Shipping an iScript

Write `records/WEBLIB_<X>/<FIELD>.FieldFormula.pcode` declaring `Function IScript_<Name>()` (and a derived
`records/WEBLIB_<X>/record.yaml` holding `<FIELD>` if the record is new), grant the function in a permission
list's `web_libraries` (`weblib`, `field`, `event: FieldFormula`, `functions`), and optionally add a content
reference with `target` `type: iscript`, `iscript: WEBLIB_<X>.<FIELD>.FieldFormula.IScript_<Name>`; it runs at
`/psc/<site>/<PORTAL>/<NODE>/s/WEBLIB_<X>.<FIELD>.FieldFormula.IScript_<Name>`.

## AppRefiner tools

While the developer's code assist session is open, AppRefiner offers MCP tools (server `apprefiner`,
set up by `.mcp.json` here). None of them saves anything to the database: a submitted definition file
is only applied when the developer clicks Apply. Only files you submit can be applied.

- `status`: the project, database and App Designer as AppRefiner sees them, and the files you have
  changed so far. Call it first.
- `check_files`: compile-checks PeopleCode files the way App Designer would, resolving types from your
  changed files first. Errors mean the change would be rejected; warnings never do. Run it on every
  `.pcode` file you change before you finish.
- `get_definition`: fetches definitions into `.refs/` (`kind:name`, e.g. `record:PSOPRDEFN`,
  `app_class:PKG:Class`, `document:PKG/DOC.VER`, `access_group:NAME`, `content_reference:PORTAL:NAME`,
  `portal_folder:PORTAL:NAME`; a tree is `tree:NAME[.DATE]`, `tree:SETID/NAME[.DATE]` or
  `tree:SETID/SETCNTRLVALUE/NAME[.DATE]`, DATE its effective date as YYYY-MM-DD and, without one, its
  latest; the read-only PeopleTools kinds are `component_interface:`, `url_definition:`, `field_format:`,
  `style:` and `color:` (names as stored, mixed case), `related_content_definition:SERVICE`,
  `related_content_service:PORTAL:CREF`, `related_content_layout:PORTAL:CREF:MENU_ID`,
  `related_content_configuration:PORTAL:CREF:SERVICE:INSTANCE`, `search_attribute:`, `search_definition:` and
  `search_category:`). Definitions outside the project aren't synced up front: fetch the classes,
  records, SQL and so on that you need to read (a class the code calls, its base class, a record's
  fields) before relying on them. `.refs/` is for reading: nothing there is applied. To change a
  definition that isn't in the project, fetch it with `add_to_project: true`: AppRefiner adds it to the
  App Designer project and writes it as a project file instead (the answer gives the path, and the
  developer saves the project), and you edit that file and submit it with `submit_changes` as usual. What
  can't be added (no project open, the insert fails, a kind with no project item) stays in `.refs/`, and
  the answer says why. A definition that's in the project is re-read from the database into
  its project files instead (not `.refs/`): use it to get a fresh copy, or the files of something added
  to the project after the sync. Files you changed are never overwritten. For an App Engine program, a
  record, a page, a component or a component interface that's in the project, the same call also brings its
  parts: every section and all the PeopleCode of the program, all the PeopleCode of the record, page, component
  or component interface, the ones that aren't in the project as read-only copies under `.refs/` (today's
  version over an older copy). A delete of any of these needs them.
  When there are too many files to name, the answer says how many more there are and in which folders.
- `find_definitions`: searches the database by name prefix (`ZZ_`, with `%` or `*` as wildcards) and/or
  description, per kind (field, record, page, component, sql, ..., role, permission_list, query,
  connected_query, service, service_operation, document, process_definition, job_definition,
  recurrence, tree, access_group; query and connected_query find public queries only, not users'
  private ones). Each match is a `kind:name` for `get_definition`. Use it to find what exists before
  naming something new or guessing a name. Kind `content_reference` (only when
  asked for; `portal` if not EMPLOYEE) lists a portal's content references, each with its project
  `path`. Kind `portal_folder` (only when asked for) lists a portal's folders with the directory a
  content reference in each goes in. The read-only PeopleTools kinds (`component_interface`, `url_definition`,
  `field_format`, `style`, `color`, the `related_content_*` kinds, `search_attribute`, `search_definition`,
  `search_category`) are searched only when asked for; the related content ones match the content reference name.
  Kind `tablespace` (only when asked for, by `name`) lists the tablespaces a table record can use.
- `get_signature`: a signature (parameter names and types, optional and repeated parameters, return type)
  instead of guessing one: a builtin function (`kind: function`), a builtin object's method or property
  (`builtin_type`, e.g. `Rowset` + `Fill`), an app class's method or property (`app_class`, `PKG:SUB:Class`,
  inherited members too; your changed files first) or a function a record program defines (`record_function`,
  `RECORD.FIELD`, with the `Declare Function` line to paste). Leave `member` out to list what's there.
- `find_usages`: what uses a definition (`page:`, `service:`, `service_operation:`, `document:`, `access_group:`,
  `record:`, `field:` or `app_engine:`, named as for `get_definition`), read from the database, not from your
  changed files. It is the only place a page's components and parent pages are listed: page.yaml doesn't have
  them. The same for a service's operations, the permission lists that may call a service operation, the messages
  on a document, and the trees and permission lists of an access group: their files don't have them. Call it before you change or delete something others may use. `exists` says whether the
  definition is there, and `problems` what couldn't be read: with any there, a use may be missing. "No uses found"
  isn't proof that nothing uses it: names in PeopleCode text, SQL text and HTML are never looked at, for a field the records
  that have it through a subrecord aren't listed (the subrecord is), and for a record the records that include it
  as a subrecord aren't. `notLookedAt` in the answer has the whole list for the kind: check those too, by searching
  the files here or asking the developer. When there are more uses than are listed, `notListed` says of which kinds,
  and `placementsIncomplete` marks a component where the page may have more places. A page's places in a component
  are worked out once and kept for up to 30 seconds, so a change saved just before may not be in them; when a page is
  on more components than an answer holds the places of, `answer` says how many are without. A use with no `definition` is part of a larger one: read it at its `file`.
- `get_component_structure`: a component's buffer (`<COMP>.<MARKET>`): the records and fields at each scroll level
  with the PeopleCode path to each rowset, and its subpages and secondary pages, worked out from its pages in the
  database. component.yaml doesn't have them. Call it before writing PeopleCode that walks the component's rowsets.
- `get_record_fields`: a record's fields with their types and lengths, and which are keys, search keys and list
  box items, from the database. record.yaml doesn't have the types. Call it before writing SQL or PeopleCode on a record. A long answer of this or
  `get_component_structure` comes in parts: when it has `parts`, call again with `part` 2, 3... for the rest.
- `sync_project`: re-reads what was saved in App Designer since the last sync, and definitions added to
  the project since. Use it when definitions may have changed without you knowing (the developer worked
  in App Designer). Your changes are kept. `conflicts` lists files you changed that were changed in the
  database too: your version would undo theirs, so tell the developer.
- `submit_changes`: asks the developer to accept files you changed, with a short summary. Only files you
  submit can be applied, so submit a file as soon as you're done with it (files that belong together in
  one call) rather than everything at the end, and carry on with the next piece. Changing a submitted
  file takes it back until you submit it again. `format_sql` and `layout_page` rewrite your file: one you
  had submitted isn't submitted any more (the result says so), so submit it again. It's refused if `check_files` finds errors, a definition
  file can't be applied as written, or someone saved the file in App Designer since your baseline (it
  then gives you the saved version to merge, as `databaseVersion`). A conflict whose `why` says the sync
  format changed is no save: copy that version over your file and make your change again in it.
  Otherwise it waits up to a minute for the answer: accepted,
  accepted with changes (re-read the file) or declined with a reason.
  - A file that fails to apply comes back once in `returnedFiles` with the error: fix it and submit it
    again. If it fails again, the developer fixes it.
  - If you can't fix an error, submit with `developerFix` explaining what you tried: the files that fail
    a check are handed to the developer (`handedToDeveloper`), who fixes them in App Designer. The
    call answers at once. To take a handed-off file back, fix it and submit it again without `developerFix`.
  - A file the developer took over after a failed apply is theirs: submitting it is refused. Don't edit
    it: you'll get their fix when they save.
- `report_progress`: call it before you start editing a set of files, and again when you move to others:
  a short note (at most 200 characters) for the files you're starting on. The developer sees it in review until you submit them.
  `status`, `check_files` and `submit_changes` add `progressReminder` when files you changed have neither a note nor a submission.
- `request_definition_work`: asks the developer for App Designer work you can't do in files (a change
  a file refuses, a kind of definition AppRefiner doesn't apply). The kinds AppRefiner applies are files: change
  those instead; one that exists but isn't in the project is added with `get_definition` and
  `add_to_project: true`, not with a request. Write ordered steps a
  developer follows in App Designer, one request per piece of work, with the reason, the definitions
  to check when it's done (`verify`, as `get_definition` takes them) and your files that depend on it.
  The developer answers done (AppRefiner checks the database and re-syncs those definitions, listing
  the files to re-read), later, or declined. Ask before writing the code that needs it, and don't
  submit that code until the request is done.
- `list_tickets`: your submissions and requests still open (with any files sent back), and recent answers.
- `format_sql`: lays out `.sql` files the way SQL is synced, rewriting them in place. Run it on SQL you
  changed before submitting it, then re-read the file. (After submitting, it takes the file back: `submitAgain`.)
- `layout_page`: gives the controls of a page file that have no `at` their position and size (labels
  measured, fields lined up after the widest label, group boxes sized to fit), writing only `at` / `size`
  into your file. Controls you placed stay put. Re-read the file after it (and submit it again if you
  had submitted it: `submitAgain`).
- `preview_page`: a picture of a page file at App Designer's pixels, with its layout problems
  (overlaps, outside the page, labels running into controls) listed, and a text sketch of it. Changes nothing.
  A label that comes from the message catalog is drawn with the message's text, read from the database.

Every answer lists `changedByAppRefiner`: files AppRefiner changed since your last call (a program
saved in App Designer and read back, a change the developer rejected) or that it has something to
tell you about (the developer is fixing a file: leave it alone; the developer fixed and saved it: the
why carries their changes to your version as a diff, `-` your lines and `+` theirs), each with why, and `ticketsClosed`: your
submissions and requests the developer answered (`ticketsDeferred`, when present, lists requests put
off until later). `returnedFiles`, when present, lists submitted files that failed to apply, each with
its ticket, path and error: fix them and submit them again. Each answer is reported once: a ticket
`list_tickets` already showed doesn't come again in `ticketsClosed`, nor a sent-back file in
`returnedFiles` (`list_tickets` shows them all again whenever you ask). Read changed files again before
working on them. If the tools aren't available, carry on without them.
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
