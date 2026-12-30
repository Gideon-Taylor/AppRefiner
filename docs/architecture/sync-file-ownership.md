# Project sync: what each file holds

Project sync writes each PeopleSoft definition to a file of its own. The rule those files follow:

> A file holds only what its own definition stores, so changing one definition never changes another definition's file.

This is what makes the files usable in git: a commit that changes a field's label touches the field's file and no
record, page or query that uses the field. A file names the definitions it uses (a page names its records and fields, a
role its permission lists); it doesn't copy anything from them.

This document says, for every handler, which tables it reads and whose rows they are. It is checked: the tables below
are also data in a test in another plugin's test suite. The test exports definitions through every handler twice over:

- against a database that records each read (table, key columns, key values), and
- through the real SQL proxy data manager, over a channel that records every statement it sends. This is what holds
  the data manager's own readers (a field, a role, a permission list, an App Engine program, a SQL object, an HTML
  object, a PeopleCode program) to the list: their SQL is in the data manager, and a join added there is a table in a
  statement. The direct Oracle and SQL Server data managers aren't run by the test; they were checked by reading, and
  have the same tables, joins and keys.

It fails when

- a handler is registered that has no row here, or a row here has no handler;
- a handler reads a table its row doesn't list, or reads a listed table by a key that isn't the definition's own;
- a statement the SQL proxy data manager sends names a table, joined ones included, that the row doesn't list, has a
  table that isn't written `%Table(...)`, binds a column the row doesn't give as a key, binds a value that isn't the
  definition's own or a name its rows give, or binds one the test can't give a column (it reads `=`, `<>`, `<`, `>`,
  `<=`, `>=`, `LIKE` and `IN` lists);
- a row lists a table no export reads;
- a file changes when every row that isn't the definition's own is changed, or when the database returns its rows in
  another order, or between two exports of the same data;
- one of the exceptions below stops being true;
- the tables read and not written (Known gaps) aren't the ones listed there.

## How the list was made

From the registry, not from the files somebody happened to open: `ProjectSyncEngine.DefaultHandlers`
(`AppRefiner.Core/ProjectSync/ProjectSyncEngine.cs`) is the list of handlers sync has, 23 with readers of their own and
the 24 of `GenericDefinitions.All`. Each handler's `Export` was read to the end, with every reader it calls, down to the
SQL of the three data managers (direct Oracle, direct SQL Server, SQL proxy). For the 24 table-by-table handlers the
tables are the handler's `Spec`, and the test compares them with this list.

Project items that have no handler of their own are written in another definition's file, and are that definition's
parts (`ProjectSyncEngine.IncludedIn`): indexes in the record's file; translate values in the field's; an App Engine
action's SQL and XSLT beside its section; a view's SQL beside its record; a service operation's handlers, versions and
routings in the operation's file; a document's formats, dependencies and stored schemas with the document. A part has
no file of its own, so its rows are "own" below.

## The handlers

Own: tables read by the definition's own key, holding its rows and its parts' rows. Other: tables read by a key that
names another definition. Key columns come first, then the tables read by them. A handler whose "Other" is `none` reads
nothing but its own definition, whatever its file names.

| Handler (`Kind`) | Files | Own | Other | Verdict |
|---|---|---|---|---|
| `PeopleCode` | `<owner folder>/.../<EVENT>.pcode`, application classes under `app_packages/` | `OBJECTVALUE1-7`: `PSPCMPROG`, `PSPCMNAME` | none | own. The text has the names it refers to written out, decoded from `PSPCMNAME`: the program's own reference rows, kept |
| `SQL` | `sql/<SQLID>[.<PLATFORM>].sql` | `SQLID,SQLTYPE`: `PSSQLTEXTDEFN` | none | own. Latest effective date of each market and platform |
| `HTML` | `html/<NAME>.html` | `CONTNAME`: `PSCONTDEFN`, `PSCONTENT` | none | own |
| `Record` | `records/<REC>/record.yaml`, `view.sql` | `RECNAME`: `PSRECDEFN`, `PSRECFIELD`, `PSINDEXDEFN`, `PSKEYDEFN`, `PSRECTBLSPC`, `PSRECDDLPARM`, `PSIDXDDLPARM`; `SQLID,SQLTYPE`: `PSSQLTEXTDEFN` | none | own. Fields, keys, edits, defaults and indexes are the record's rows; no field type, no PeopleCode list. See finding 5 for `tablespace` |
| `Field` | `fields/<FIELD>.yaml` | `FIELDNAME`: `PSDBFIELD`, `PSDBFLDLABL`, `PSXLATITEM` | none | own. Labels and translate values are parts of the field with no file of their own |
| `Role` | `roles/<ROLE>.yaml` | `ROLENAME`: `PSROLEDEFN`, `PSROLECLASS` | none | own. Permission lists by name only |
| `Permission List` | `permission_lists/<LIST>.yaml` | `CLASSID`: `PSCLASSDEFN`, `PSAUTHITEM`, `PSAUTHWS`, `PSAUTHBUSCOMP`, `SCRTY_ACC_GRP` | none | own. Every grant is a row keyed by the list; what it grants is named, never described |
| `App Engine` | `app_engines/<AE>/program.yaml` | `AE_APPLID`: `PSAEAPPLDEFN`, `PSAEAPPLSTATE`, `PSAEAPPLTEMPTBL` | none | own. No section and no PeopleCode list |
| `App Engine Section` | `app_engines/<AE>/<SECTION>.section.yaml`, each SQL or XSLT action's file | `AE_APPLID`: `PSAEAPPLDEFN`, `PSAEAPPLSTATE`, `PSAEAPPLTEMPTBL`, `PSAESECTDEFN`, `PSAESECTDTLDEFN`, `PSAESTEPDEFN`, `PSAESTMTDEFN`; `OBJECTID1,OBJECTVALUE1`: `PSPCMPROG`; `SQLID,SQLTYPE`: `PSSQLTEXTDEFN` | none | own. The whole program is read in one call. `PSAEAPPLDEFN`, `PSAEAPPLSTATE` and `PSAEAPPLTEMPTBL` are the program's, read and not written here (they are in `program.yaml`); of `PSPCMPROG` nothing is written either. Of the section tables only this section's rows are written; an action's SQL is stored under the action's own id |
| `Component` | `components/<COMPONENT>.<MARKET>/component.yaml` | `PNLGRPNAME,MARKET`: `PSPNLGRPDEFN`, `PSPNLGROUP` | none | own. Pages by name and the component's own item labels |
| `Page` | `pages/<PAGE>/page.yaml` | `PNLNAME`: `PSPNLDEFN`, `PSPNLFIELD`, `PSPNLHTMLAREA`, `PSPNLFIELDEXT` | none | own. Subpages by name, not expanded. A label is the page's stored copy (`LBLTEXT`); a message catalog label is its set and number, without the text |
| `Message Schema` | `integration_broker/messages/<MSG>.<VERSION>.xsd` | `MSGNAME,APMSGVER`: `PSIBMSGSCHEMA` | none | own. The schema as PeopleTools stored it |
| `Query` | `queries/<QUERY>.yaml` and `.sql` | `OPRID,QRYNAME`: `PSQRYDEFN`, `PSQRYSELECT`, `PSQRYRECORD`, `PSQRYFIELD`, `PSQRYEXPR`, `PSQRYCRITERIA`, `PSQRYBIND`, `PSQRYDEFNLANG`, `PSQRYFIELDLANG`, `PSQRYBINDLANG`, `PSQRYFIELDDEP`, `PSQRYHDFTTEXT`, `PSQRYXFORM` | `RECNAME`: `PSRECDEFN`, `PSRECFIELDDB`; `FIELDNAME`: `PSDBFIELD` | exception (finding 1): the `.yaml` is own; the `.sql` beside it is rebuilt from the records' table names, keys and security fields and the fields' types. The six tables from `PSQRYDEFNLANG` on are read only to say whether the query has rows there (`has:`) |
| `Connected Query` | `connected_queries/<NAME>.yaml` | `OPRID,CONQRSNAME`: `PSCONQRSDEFN`, `PSCONQRSMAP`, `PSCONQRSFLDREL`, `PSCONQRSPROP`, `PSCONQRSDEFNLAN`, `PSCONQRSXFORM` | none | own. Member queries by name. `PSCONQRSDEFNLAN` and `PSCONQRSXFORM` are read only to say whether there are rows (`has:`) |
| `Tree` | `trees/[<SETID>/][<VALUE>/]<TREE>.<EFFDT>.yaml` | `SETID,SETCNTRLVALUE,TREE_NAME`: `PSTREEDEFN`, `PSTREENODE`, `PSTREELEAF`, `PSTREELEVEL` | none | own. Read by SetID, set control value and tree name, every effective date, then narrowed to the date; whole or not written (finding 10). Groups, nodes and records by name |
| `Access Group` | `access_groups/<GROUP>.yaml` | `ACCESS_GROUP`: `ACCESS_GRP_TBL` | none | own |
| `Tree Structure` | `tree_structures/<STRUCTURE>.yaml` | `TREE_STRCT_ID`: `PSTREESTRCT` | none | own. Records and fields by name |
| `BIP Report Definition` | `bi_publisher/reports/<REPORT>.yaml` | `REPORT_DEFN_ID`: `PSXPRPTDEFN`, `PSXPRPTOUTFMT`, `PSXPRPTTMPL`, `PSXPRPTTMPLCTRL`, `PSXPRPTVIEWER`, `PSXPRPTPROP`, `PSXPRPTSRCHKEYS`, `PSXPRPTSCOPEFLD` | none | own. Templates and the data source by name; `data_source.file` is a path made from the report's own columns |
| `BIP Template Definition` | `bi_publisher/templates/<TEMPLATE>/template.yaml` | `TMPLDEFN_ID`: `PSXPTMPLDEFN`, `PSXPTMPLFILEDEF`, `PSXPTMPLTRINFO` | `FILEID`: `PSFILEDEFN` | open (finding 3): the path it gives for each version's file ends in the file definition's file name |
| `BIP File Definition` | `bi_publisher/templates/<TEMPLATE>/[<EFFDT>.][<LANG>.]<file name>`, or `bi_publisher/files/<FILEID>/<file name>` | `FILEID`: `PSFILEDEFN`, `PSFILEDATA` | `TEMPLATE_FILEID`: `PSXPTMPLFILEDEF`; `MAPFILE_FILEID`: `PSXPTMPLFILEDEF`; `PSXP_XSD_FILEID`: `PSXPTMPLFILEDEF`; `PSXP_XSLT_FILEID`: `PSXPTMPLFILEDEF`; `XLIFF_FILEID`: `PSXPTMPLTRINFO`; `TMPLDEFN_ID`: `PSXPTMPLFILEDEF`, `PSXPTMPLTRINFO`; `FILEID`: `PSFILEDEFN` | open (finding 4): the content is own; the path comes from the template that uses the file and from its other files' names |
| `BIP Data Source Definition` | `bi_publisher/data_sources/<TYPE>/<ID>/data_source.yaml`, the schema and sample files | `DS_TYPE,DS_ID,OPRID`: `PSXPDATASRC`, `PSXPSCHEMAFLMN`, `PSXPSMPLDTMN` | none | own |
| `Style Sheet` | `style_sheets/<NAME>.css` or `.yaml` | `CONTNAME`: `PSCONTDEFN`, `PSCONTENT`; `STYLESHEETNAME`: `PSSTYLSHEETDEFN`, `PSSTYLECLASS`, `PSSTYLECLASSFNT` | none | own. Parent and included style sheets by name, not expanded |
| `Image` | `images/<NAME>.<format>` | `CONTNAME`: `PSCONTDEFN`, `PSCONTENT` | none | own |
| `Service` | `integration_broker/services/<SERVICE>.yaml` | `IB_SERVICENAME`: `PSSERVICE` | none | own. No operation list |
| `Service Operation` | `integration_broker/service_operations/<OPERATION>.yaml` | `IB_OPERATIONNAME`: `PSOPERATION`, `PSOPRVERDFN`, `PSOPRHDLR`, `PSOPERATIONAC`, `PSOPERATIONAE`, `PSOPERATIONCI`, `PSOPERATIONURI`, `PSOPRURIDATA`, `PSOPRVERDFNPARM`, `PSOPRVDCONTTYPE`, `PSOPRVDPARMTYPE`, `PSOPRGENRTGPARM`, `PSOPRVERQUEPARM`, `PSOPERATIONDMS`, `PSSERVICEOPR`, `PSIBRTNGDEFN`, `PSIBRTNGSUBDEFN` | none | own. Versions, handlers and routings are parts with no file of their own; no permission list |
| `Message` | `integration_broker/messages/<MSG>.yaml` | `MSGNAME`: `PSMSGDEFN`, `PSMSGVER`, `PSMSGREC`, `PSMSGFLDOVR`, `PSMSGPARTS`, `PSMSGSCHEMA`, `PSMSGNRSCHEMA` | none | own. Records and fields by name. See Known gaps for parts and stored schemas |
| `Document` | `integration_broker/documents/<PACKAGE>/<DOCUMENT>.<VERSION>.yaml`, `.xsd`, `.schema.json` | `IB_PACKAGEID,IB_SCHEMANAME,IB_VARIANTNAME`: `PSLSDEFN`, `PSLSDEFNBODY`, `PSPHYSSCHDEFN`, `PSPHYSSCHBODY`, `PSDOCSCMADFN`, `PSDOCSCMADATA`, `PSDOCJSCMADATA`, `PSLSDEPDEFN`, `PSLSDEPCHLDDFN` | none | own. The schemas are the ones PeopleTools stored; no message list |
| `Process Definition` | `process_definitions/<TYPE>/<PROCESS>.yaml` | `PRCSTYPE,PRCSNAME`: `PRCSDEFN`, `PRCSDEFNPNL`, `PRCSDEFNGRP`, `PRCSDEFNNOTIFY`, `PRCSDEFNMESSAGE`, `PRCSDEFNCNTDIST`, `PRCSDEFNURL`, `PRCSDEFNXFER`, `PRCSDEFNCOND`, `PRCSDEFNMETA`, `PRCSDEFNURLKEY` | none | own |
| `Recurrence` | `recurrences/<NAME>.yaml` | `RECURNAME`: `PRCSRECUR`, `PRCSRECUREXEMPT`, `PRCSRECURDATE` | none | own |
| `Portal Registry Entry` | `portal_registry/<PORTAL>/<folders>/<NAME>.yaml`; a folder is `portal_registry/<PORTAL>/<folders>/<FOLDER>/_folder.yaml` | `PORTAL_NAME,PORTAL_REFTYPE,PORTAL_OBJNAME`: `PSPRSMDEFN`, `PSPRSMPERM`, `PSPRSMSYSATTR`, `PSPRSMSYSATTRVL`, `PSPRSMATTR`, `PSPRSMATTRVAL`, `PSPRSMNUI`, `PSPRSMHIDDEN`, `PSPRSMNAVINFO`, `PSPRSMHPASGPGLT` | `PORTAL_NAME,PORTAL_REFTYPE,PORTAL_OBJNAME`: `PSPRSMDEFN` | exception (finding 2): the content is own; the path is the chain of parent folders. `security` is the entry's own rows (finding 8) |
| `Message Catalog Entry` | `message_catalog/<SET>/<NBR>.yaml` | `MESSAGE_SET_NBR,MESSAGE_NBR`: `PSMSGCATDEFN` | none | own |
| `File Layout` | `file_layouts/<LAYOUT>.yaml` | `FLDDEFNNAME`: `PSFLDDEFN`, `PSFLDSEGDEFN`, `PSFLDFIELDDEFN` | none | own |
| `Job Definition` | `job_definitions/<JOB>.yaml` | `PRCSJOBNAME`: `PRCSJOBDEFN`, `PRCSJOBITEM`, `PRCSJOBPNL`, `PRCSJOBGRP`, `PRCSJOBMESSAGE`, `PRCSJOBNOTIFY`, `PRCSJOBCNTDIST` | none | own. Processes by name |
| `Menu` | `menus/<MENU>/menu.yaml` | `MENUNAME`: `PSMENUDEFN`, `PSMENUITEM`, `PSXFERITEM` | none | own. Components by name |
| `IB Queue` | `integration_broker/queues/<QUEUE>.yaml` | `QUEUENAME`: `PSQUEUEDEFN`, `PSQUEUEPART`, `PSQUEUEOVRD` | none | own |
| `URL Definition` | `url_definitions/<ID>.yaml` | `URL_ID`: `PSURLDEFN` | none | own |
| `Component Interface` | `component_interfaces/<CI>/component_interface.yaml` | `BCNAME`: `PSBCDEFN`, `PSBCITEM` | none | own. The component by name; properties are the interface's own rows |
| `Style` | `styles/<STYLE>.yaml` | `STYLENAME`: `PSSTYLEDEFN` | none | own |
| `Color` | `colors/<COLOR>.yaml` | `COLORNAME`: `PSCOLORDEFN` | none | own. The row with no user; when a color has none, the first of its users' rows (in the order of their content), with its `oprid`. Other users' rows aren't written |
| `Field Format` | `field_formats/<FAMILY>.yaml` | `FORMATFAMILY`: `PSFMTDEFN`, `PSFMTITEM` | none | own |
| `Related Content Definition` | `related_content/services/<ID>.yaml` | `PTCS_SERVICEID`: `PSPTCSSRVDEFN`, `PSPTCS_PARAMS` | none | own |
| `Related Content Service` | `related_content/content_references/<PORTAL>/<CREF>/related_content.yaml` | `PORTAL_NAME,PORTAL_OBJNAME`: `PSPTCS_SRVCFG` | none | own |
| `Related Content Configuration` | `related_content/content_references/<PORTAL>/<CREF>/<SERVICE>.<INSTANCE>.yaml` | `PORTAL_NAME,PORTAL_OBJNAME,PTCS_SERVICEID,PTCS_INSTANCEID`: `PSPTCSSRVCONF`, `PSPTCS_MAPFLDS` | none | own |
| `Related Content Layout` | `related_content/content_references/<PORTAL>/<CREF>/<MENU>.layout.yaml` | `PORTAL_NAME,PORTAL_OBJNAME,PTCS_MENUID`: `PSPTCS_MENU_TBL`, `PSPTCS_MNUFLDRS`, `PSPTCS_MNULINKS`, `PSPTCS_MENULOC` | none | own |
| `Search Attribute` | `search/attributes/<NAME>.yaml` | `PTSF_SRCATTR_NAME`: `PSPTSF_ATTRS` | none | own |
| `Search Definition` | `search/definitions/<NAME>.yaml` | `PTSF_SBO_NAME`: `PSPTSF_SD`, `PSPTSF_SD_ATTR`, `PSPTSF_SRCHATTR`, `PSPTSF_SD_ATTRH`, `PSPTSF_SD_SRACL`, `PSPTSF_SD_DCATR`, `PSPTSF_SD_DCACL`, `PSPTSF_SD_PNLGP`, `PSPTSF_RECORDS`, `PSPTSF_ADD_PRMS`, `PSPTSF_ATT_PROP`, `PSPTSF_TMPLATES`, `PSPTSF_GN_DCATR`, `PSPTSF_GN_DSMAP`, `PSPTSF_GN_DSPRC` | none | own. Queries, records and components by name |
| `Search Category` | `search/categories/<NAME>.yaml` | `PTSF_SRCCAT_NAME`: `PSPTSF_SRCCAT`, `PSPTSF_SRCCATAT`, `PSPTSF_CATDSPFD`, `PSPTSF_CATADVFD`, `PSPTSF_CATSRTFD`, `PSPTSF_CATFACET`, `PSPTSF_FACET_DT` | none | own. Search definitions by name |

`OBJECTVALUE1-7` is the seven key values of a PeopleCode program. `PSPCMPROG` by `OBJECTID1,OBJECTVALUE1` is every
program of one App Engine (object id 66 and the program's name).

Besides these, an export may ask which tables exist. Those reads are of the schema, not of a definition:

- `GetRecordsWithField(<key column>)` (`PSRECFIELDDB` joined to `PSRECDEFN`): the tables that have a key column, once
  for each data manager. A table-by-table handler reads only the tables of its spec that are in that answer.
- `PSRECDEFN` by `RECNAME` = the name of one of the handler's own tables (`OptionalTables`, `DefinitionVersions.RowExists`):
  whether a table the release may not have is there.

## Shared readers

| Reader | What it reads | Used by |
|---|---|---|
| `GenericDefinitionReader` | every table of a spec by the spec's key columns and the definition's key values (`QueryRecordRows`); rows sorted by content | the 24 table-by-table handlers, and component and message schema among the others |
| `DefinitionRows`, `RowView`, `DbValue` | nothing: they shape rows already read. `DbValue.Properties` leaves out `VERSION`, `LASTUPDDTTM`, `LASTUPDOPRID` and the effective date columns | most handlers |
| `OptionalTables` | whether a table exists (above) | query, connected query, style sheet |
| `AppEngineLayout` | one program, whole (`GetAppEngineDefinition`), kept 30 seconds | App Engine section |
| `PortalRegistryLayout` | `PSPRSMDEFN` of each parent folder, kept 60 seconds, for the path | portal registry entry |
| `BipLayout` | a table by one key column; for a file, the template rows that name it | the four BI Publisher handlers |
| `SqlTextFormatter` | nothing: formats SQL text | SQL, record views, App Engine actions |

The data manager methods that aren't a plain table read, and the tables their SQL reads. The three data managers read
the same tables with the same joins and keys.

| Method | Tables |
|---|---|
| `QueryRecordRows(table, columns, values)` | the table, where each column equals its value; no `ORDER BY` |
| `LoadPeopleCodeItemContent` | `PSPCMPROG`, `PSPCMNAME` by the program's keys |
| `GetSqlDefinitionVariants` | `PSSQLTEXTDEFN` by `SQLID`, `SQLTYPE`; the latest effective date of each market and platform |
| `GetHtmlDefinition` | `PSCONTENT` joined to `PSCONTDEFN` by `CONTNAME`, content type 4 |
| `GetFieldDefinition` | `PSDBFIELD`, `PSDBFLDLABL`, `PSXLATITEM` by `FIELDNAME` |
| `GetRoleDefinition` | `PSROLEDEFN`, `PSROLECLASS` by `ROLENAME` |
| `GetPermissionListDefinition` | `PSCLASSDEFN`, `PSAUTHITEM`, `PSAUTHWS`, `PSAUTHBUSCOMP` by `CLASSID` |
| `GetAppEngineDefinition` | `PSAEAPPLDEFN`, `PSAEAPPLSTATE`, `PSAEAPPLTEMPTBL`, `PSAESECTDEFN`, `PSAESECTDTLDEFN` (where the release has it), `PSAESTEPDEFN`, `PSAESTMTDEFN` by `AE_APPLID`; `PSPCMPROG` by object id 66 and the program's name |

No handler writes a value that depends on today's date or on who is signed on. Where a definition has several effective
dates the latest is read, not the one current today. Related language tables aren't written: a query's and a connected
query's are read only to say whether there are rows (`has: language_rows`); no other handler reads one.

## Findings

Fixed with this audit:

- **Tree: `leaves`.** A node's detail values were written in the order the database returned the rows. They are written
  in the order of their values.
- **BI Publisher report: `search_keys`, `security.scope_fields`, `viewers.other`.** The same; written in the order of
  their names.

- **BI Publisher template and file: which date a file's name gets.** When two of a template's files have one name, each
  is written with its version's date in front. A file two versions name got the date of whichever row the database
  returned first, and two files could be given one path. The rows are put in order (date, then file id) first, so the
  file takes the earliest date.
- **BI Publisher file: which template's folder.** A file two templates use went with whichever row the database returned
  first. It goes with the template that names it as a template file, else as a map file, a schema, an XSLT, a
  translation, in that order; among several that name it the same way, the first by name.
- **BI Publisher template: two files, one path.** One version names up to four files (template, map, schema, XSLT) and
  all have that version's date, so two of them with one stored name were both written as `<date>.<name>` and one was
  lost; so was a file whose stored name is `template.yaml`, or is another file's name with its date. Names are now
  compared without regard to case (Windows doesn't tell them apart) once they are made, and the files that would still
  share a path, and only those, get their file id in front: `<FILEID>.<date>.<name>`. `template.yaml`, the file's own
  path and the path mapping all come from the one function, so they agree.
- **BI Publisher data source: schema and sample of one name.** The two attached files are named by their stored names;
  with one name, or the name `data_source.yaml`, one was lost. Those that clash get `schema.` or `sample_data.` in
  front. A data source's attachment rows are in the order of chunk, then file name.
- **BI Publisher report: `template_control`.** Ordered by the control value only; rows with one value are now in the
  order of template and language.
- **BI Publisher data source: the attached file's name.** Taken from whichever chunk row came first; it is the first
  chunk's (`FILE_SEQ`).

Each could give two different files, or paths, for one unchanged definition. A file synced before the fix changes once
if the database happened to return the rows in another order than the one now used.

What was looked at for the same fault in the handlers with readers of their own: every `Rows[0]`, `First()`,
`FirstOrDefault()`, `TryAdd`, dictionary built from rows, and every sort, for a key that isn't unique among the rows it
orders. The ones left are single rows read by a whole key, or sorts by a column that is part of the table's key
(a page's `FIELDNUM`, a query's select, record, field, expression, criterion and prompt numbers, a connected query's
`SEQNUM` and `SELCOUNT`, a tree's node and level numbers, a record's `FIELDNUM`, `INDEXID` and `KEYPOSN`, a style
class's `SEQNO` then name, a content row's `ALTCONTNUM` and `SEQNUM`, an App Engine step's sequence then name and
one action of each type in a step). The table-by-table handlers get their rows sorted by content from the reader. The
test exports each of these with two or more rows wherever a list is written, with the rows in both orders.

Exceptions, decided:

1. **Query: the `.sql` file.** The SQL beside a query is rebuilt by sync, and what it says comes from other
   definitions: each record's table name, key fields and row-level security field (`PSRECDEFN`, `PSRECFIELDDB`), and each
   field's type for how a constant is written (`PSDBFIELD`). A change to one of those records or fields changes the
   query's `.sql`. This is the one known exception in a file's content: the `.sql` is there to be read, is never applied,
   and the query's `.yaml`, which is what is applied, has none of it.
2. **Portal registry entry: the path.** An entry's file is under its parent folders, read from each folder's
   `PSPRSMDEFN` row. Moving a folder moves the files of everything below it. No file's content changes.

Open:

3. **BI Publisher template: file names in `template.yaml`.** Each version's `file`, `map_file`, `xsd_file`, `xslt_file`
   and each translation's `file` is the path of the file definition's file, and that path ends in the file definition's
   file name (`PSFILEDEFN.USERFILENAME`). Renaming a file definition's file changes the template's `template.yaml`. Left
   as it is: the layout keeps a template's files in the template's folder under their stored names, the guide tells
   readers to follow these paths, and no lookup gives a template's files another way.
4. **BI Publisher file: the path.** A file used by a template is written in that template's folder
   (`PSXPTMPLFILEDEF`, `PSXPTMPLTRINFO`, by the file's id), with the version's effective date in front when another file
   of the template has the same name. Its content is its own; its path changes when the template stops using it, or when
   another of the template's files takes or gives up its name. A file two templates use is in one folder only (which
   one: see the fixed findings), and the other template's `template.yaml` still gives a path in its own folder, where
   nothing is written. To give the real path a template would have to read the other templates that use each of its
   files. Left as it is, for the reason in 3.
5. **Record: `tablespace` differs between data managers.** A record with no tablespace row for all platforms has one
   for each platform. The direct Oracle connection takes Oracle's row, the direct SQL Server connection SQL Server's,
   and the SQL proxy, which doesn't know the platform, the first by platform code. The same record can give two files.
6. **Dates differ in form between data managers.** A direct connection returns a date column as a date, written as
   `yyyy-MM-dd` (with the time when it has one); the SQL proxy returns the text the database's session format gives.
   Handlers that write a date column as it comes (a portal entry's `effective_date` and `expires`, related content's
   `valid_from` and `valid_to`, an App Engine program's `as_of_date`, which is also compared with `1900-01-01` to leave
   the default out) can therefore write it two ways. Recurrences and effective dates go through a normaliser and
   don't. Not checked against a database.
7. **HTML: empty content.** The direct Oracle reader takes the content column as bytes; the SQL proxy reader skips a
   row whose content isn't bytes. An HTML definition with a null content row may read differently. Not checked against a
   database.
8. **Portal registry entry: `security`.** The permission lists and roles of a content reference are the entry's own
   rows (`PSPRSMPERM`), so they are in its file. PeopleTools itself rewrites those rows when the component's menu
   security is synchronised, so a permission list's change can reach the entry's file through PeopleTools, not through
   sync.
9. **Caches.** An App Engine program read is kept 30 seconds and a portal folder's parent 60 seconds. An export inside
   that time after a change to another section, or after a folder moved, writes what was read before.
10. **A file is whole or it isn't written.** The SQL proxy returns at most 10,000 rows of one query, whatever is asked
   for. A tree's node, leaf and level tables are read by SetID, set control value and tree name (so never another
   SetID's tree of the same name), all effective dates together, and the date wanted is picked from those. When that
   is 10,000 rows or more of a table, the rows are counted and read again in ranges of the node number (the level
   number for levels), and the tree is written only when as many rows were read as were counted; 10,000 leaves or
   more under one node, or a count that doesn't match, fails the tree: sync reports it and writes no file. A
   permission list's page, service operation and component interface grants are read the same way, in ranges of the
   menu, the operation and the component interface. On a direct connection a tree table is read in one query of up
   to 200,000 rows and fails at that many. Every other table a file is made from is read up to 10,000 rows for one
   definition (it was 2,000, and for a table-by-table definition a warning), and a read that long fails the
   definition instead of writing part of it. Not done: the effective date isn't in the tree's query, so a tree with
   many dates is read with all of them.
11. **BI Publisher template: a file named twice counts as two.** A file that two versions of a template name is treated
   as two files with one name, so it gets a date in front though no other file has its name. Left: changing it renames
   files already synced.

Kept on purpose, and not exceptions:

- **PeopleCode references.** A `.pcode` file's text names records, fields and other definitions. Those names are stored
  with the program (`PSPCMNAME`), keyed by the program: they are the program's own rows. Renaming a field in Application
  Designer rewrites the programs that use it, which is PeopleTools changing those programs.
- **Page labels.** A page field's label text is the page's stored copy (`PSPNLFIELD.LBLTEXT`), written when the page was
  saved. It is in the page's file; the field's current label isn't looked up.
- **Stored generated schemas.** A message version's schema and a document's XSD and JSON schema are written as
  PeopleTools stored them (`PSIBMSGSCHEMA`, `PSDOCSCMADATA`, `PSDOCJSCMADATA`). Sync builds none.
- **Paths inside a file.** A file may give the path of another file (`file:` on an App Engine PeopleCode action, a BI
  Publisher report's `data_source.file`). Each is made from columns of the file's own definition, apart from finding 3.

## Known gaps

Stored values that are real content and aren't in any file yet, so a change to them doesn't show in a diff.

Tables a handler reads and writes nothing of. The test works this list out from the handlers and fails when it isn't
the one here: a table is on it when the handler's format never asks for it, or when every value in the definition's
rows of it can change (the keys, and the columns rows are picked by, apart) without a file changing. A column a format
marks as left out on purpose counts as not written.

| Handler | Read and not written | What they are |
|---|---|---|
| `App Engine Section` | `PSAEAPPLDEFN`, `PSAEAPPLSTATE`, `PSAEAPPLTEMPTBL`, `PSPCMPROG` | the program's own rows, which are in `program.yaml`, and the list of its PeopleCode programs: not a gap, read because the program is read whole |
| `Connected Query` | `PSCONQRSDEFNLAN`, `PSCONQRSXFORM` | language rows and XSLT: the file says only that there are some (`has:`) |
| `Document` | `PSDOCSCMADFN`, `PSLSDEPDEFN` | the stored schema's target location and publisher (the schema itself is written); a dependency's description and owner (the documents depended on are written, from another table) |
| `HTML` | `PSCONTDEFN` | the HTML object's description and other properties; the file is the content alone |
| `IB Queue` | `PSQUEUEOVRD` | a queue's overrides |
| `Menu` | `PSXFERITEM` | a menu's transfer items: lost |
| `Message` | `PSMSGNRSCHEMA`, `PSMSGPARTS`, `PSMSGSCHEMA` | a container message's parts, and the schemas stored with the message |
| `Portal Registry Entry` | `PSPRSMHIDDEN`, `PSPRSMHPASGPGLT`, `PSPRSMNAVINFO`, `PSPRSMSYSATTR` | where an entry is hidden, its homepage pagelet assignments, and its navigation rows: lost. `PSPRSMSYSATTR` has the system attributes' names only, and they are written with their values from `PSPRSMSYSATTRVL`: not a gap |
| `Process Definition` | `PRCSDEFNCOND`, `PRCSDEFNMETA`, `PRCSDEFNURL`, `PRCSDEFNURLKEY`, `PRCSDEFNXFER` | a process's conditions, metadata, URL with its keys, and page transfer |
| `Query` | `PSQRYBINDLANG`, `PSQRYDEFNLANG`, `PSQRYFIELDDEP`, `PSQRYFIELDLANG`, `PSQRYHDFTTEXT`, `PSQRYXFORM` | language rows, field dependencies, header and footer text, XSLT: the file says only that there are some (`has:`) |
| `Search Category` | `PSPTSF_FACET_DT` | facet details |
| `Search Definition` | `PSPTSF_GN_DCATR`, `PSPTSF_GN_DSMAP`, `PSPTSF_GN_DSPRC` | generic data source attributes, mapping and process |
| `Service Operation` | `PSIBRTNGSUBDEFN`, `PSOPERATIONAE`, `PSOPERATIONCI`, `PSOPERATIONDMS`, `PSOPRURIDATA`, `PSOPRVDCONTTYPE`, `PSOPRVERQUEPARM` | real content, lost: an operation's App Engine, component interface and Data Mover rows (`PSOPERATIONAE`, `PSOPERATIONCI`, `PSOPERATIONDMS`); routing sub-definitions, REST URI data, a version's content types and queue parameters |
| `Style Sheet` | `PSCONTDEFN` | a free form style sheet's description and other properties; the file is the content alone |

Sync says so when it happens: a table-by-table handler and an App Engine section give a warning naming the tables and
columns of the definition that have a value and aren't in its file, and a query and a connected query one naming what
`has:` lists.

Columns and rows not written, in tables that are:

- an App Engine section's and step's long description, which developers use as comments;
- a color's rows for users other than the one written;
- related language rows of every definition (not read, apart from the two above).

## Adding or changing a handler

1. Read only tables keyed by the definition's own key. If the file needs to say something another definition stores,
   name the definition and leave the value out; a lookup can give it when asked.
2. Give every list an order that comes from the rows, never from the database.
3. Add the handler's row here and to the test's list, with a definition for the test to export. If a read of another
   definition's rows can't be avoided, list it under "Other", say here what it changes and why it stays, and add the
   check that shows it changes nothing else.
