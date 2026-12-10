# Field and record changes from code assist (design)

Status: implemented 2026-12-10 (`CodeAssist/Managed/`). The generated programs were run on EP92U058 (8.63),
rolled back: create, update (move, remove, add subrecord, flags, label, prompt table), view with SQL, deletes.
Not yet run from AppRefiner's review window end to end.

## Goal

Let the agent create a record, change its fields (add, remove, reorder), set record-field properties (key, search
key, list box item, required, edits, prompt table, default, label) and record properties, and delete a record.
For a view, its SQL is a normal file change applied through review.

## Design: `record.yaml` is the request

The agent edits the file it already has and reads the schema for: `records/REC/record.yaml`. It submits with `submit_changes`.

| Agent does | Means |
|---|---|
| Adds `records/NEW/record.yaml` | Create the record |
| Edits `records/REC/record.yaml` | Change record properties and fields (field order = list order) |
| Deletes `records/REC/record.yaml` | Delete the record |
| Adds `records/REC/view.sql` with a new view's `record.yaml` | The view's SQL, saved by the record's Apply |
| Edits `records/REC/view.sql` of an existing view | Applied into App Designer's SQL editor as today |

No new MCP tool. Fields follow the same pattern (`fields/FIELD.yaml`, module `FieldDefinitionChanges`), which replaced
the earlier `request_field_change` tool (removed 2026-12-10): a new field is submitted with the record that uses it.

### Submit (check)

AppRefiner diffs the agent's `record.yaml` against the baseline (or nothing, for a new record). It produces an
operation list, and refuses the submission with what to fix if:

- a field doesn't exist and isn't created by a `fields/FIELD.yaml` among the agent's changes, or a name is too long;
- a key it can't apply changed: `indexes`, field `type` (a copy of the field definition), `peoplecode`, `raw`,
  `owner_id`, `query`;
- an included subrecord doesn't exist or isn't a subrecord (RECTYPE 3), or a row switches between field and
  subrecord;
- a new record's type isn't one it creates (`table`, `view`, `derived`, `subrecord`), or an existing record's
  type or name changes;
- a new view has no `view.sql`;
- delete: the record is used anywhere. Blockers:
  - a page field (PSPNLFIELD);
  - a component's search, add or override record;
  - a subrecord row, prompt table (EDITTABLE) or default record of another record;
  - parent, related-language or audit record of another record;
  - record PeopleCode (PSPCMPROG with OBJECTID1 = 1). `DeleteDefn` was not shown to remove it.

### Review and Apply

In the review window, `record.yaml` becomes an applyable Definition item. It shows the diff plus the operation
list. **Apply** runs one %Metadata program (all-or-nothing, `CommitOnOk`), then re-syncs the record, which settles
the file like a save read-back. The result says to **Build** the record in App Designer: %Metadata doesn't create
or alter tables.

For a new view, Apply saves the agent's `view.sql` as the view's generic SQL definition in the same program, and the
read-back settles `view.sql` with the record. A missing field is not a refusal at submit when the agent's changes
include its `fields/FIELD.yaml`: the record waits in review until the field is applied (a `ManagedDependency` names
the file that satisfies it). Likewise a field delete waits for the agent's record changes that take it off records.

### Fields (`FieldDefinitionChanges`)

The file comparison becomes a `FieldChange` and reuses `FieldChanges` (validation, operation text, program from the
field templates verified 2026-12-09). Create: type, `length` (the stored length; numbers count integer digits +
decimals, +1 with decimals, +1 if signed), `decimals`, description, labels. Update: size, description, labels
(add, change, delete, default). Refused: type change, rename, `translate_values` (no template yet), deleting the
default label without naming another. Ignored with a note: format keys, `use_edit`, `owner_id`. Delete: refused
while a record has the field, unless the agent's changes take it off those records (then it waits for them).
`format` is optional in the field schema so a new file needn't carry it.

## Modules: one class per definition type

The shared part (`CodeAssist/Managed/`) knows nothing about records. A type implements `IManagedDefinition`:

- `Kind`, `Owns(path)`: which file is the type's request (`records/REC/record.yaml`).
- `ItemFor(path)`: the definition as a project item, for read-back and for adding a new one to the project.
- `Plan(context)`: compares the agent's file with the baseline, checks the database, and returns a `ManagedPlan`:
  the operations (what Apply will do, shown in review), `Problems` (refuse), `Waiting` (definitions that must exist
  first, e.g. a field), `Warnings`, `AfterApply` (what the developer still does, e.g. Build), and the %Metadata
  `Program`. Planning never changes anything.

Registering a type in `ManagedDefinitions.All` is all it takes. The rest is shared:

- review: `ReviewPlanner` gives the file a Definition item with the plan (ready, waiting, or can't apply);
- submit: `submit_changes` refuses a plan with problems, or one waiting for a definition nobody asked for;
- Apply: `ManagedApplier` plans again from the files and database as they are now, refuses if the definition was
  saved in App Designer since the sync, runs the program (all or nothing), adds a new definition to the open
  project, and settles the file through the Mark Done read-back (`ReviewResolver`);
- read-back of a definition the agent created uses `ItemFor`, since it isn't in the sync manifest yet.

Each type's programs are generated from its own helper template (`Metadata/Templates/<type>-helpers.pcode`) plus one
generated function, with every literal escaped by `MetadataTemplates.Str`. Generated code checks its starting state
(the record's rows are the synced ones) and its result (the rows came out as planned) before saving.

Next types would follow the same shape: menus, components, pages. Each needs its probes first: what its manager
fills in by itself, what delivered rows hold that %Metadata leaves at 0, and what its delete leaves behind.

## Verified %Metadata behaviour (EP92U058, 8.63, all in rolled-back transactions)

Manager `%Metadata:RecordDefn:RecordDefn_Manager`, key `Key(Key:Class_Record, name)`.

- **Create:**
  - `CreateDefn()`; set `RecName`, `RecType`, `RecDescr`, `BuildSeqNo = 1`.
  - For each field, `Append_Rft(n)`: set `FieldName`, `UseEdit`, `DefGUICtl = 99`, and optionally `LabelID`,
    `EditTable`, `DefRecName`/`DefFieldName`. The save fills in the field's type and length; we don't set them.
  - `SaveNewDefn()`. PSRECDEFN.FIELDCOUNT and PSRECFIELD FIELDNUM order come out right.
- **Key index:** `_` (PSINDEXDEFN / PSKEYDEFN) is generated from the key flags on create and regenerated on update
  when keys change. Descending (`UseEdit` 64) is honoured.
- **Update:**
  - `GetDefnToUpdate(key)` → edit `Rft` → `UpdateDefn()`.
  - Reorder = `Delete_Rft(i)` then `Append_Rft(after)`, with the row's properties copied over.
    `Append_Rft(0)` = first.
- **Subrecords:**
  - `GetDefnToUpdate` returns **unexpanded** rows: the subrecord is one row, named by the subrecord.
  - `GetDefnFromDB` returns the subrecord's fields **expanded**. Don't use it for updates.
  - A no-change `UpdateDefn` keeps the subrecord row as it was (SUBRECORD = Y, USEEDIT 0, DEFGUICONTROL 0).
  - **`FieldType = 7` marks a subrecord row** (corrected 2026-12-09; the earlier "no row property" finding came
    from looking at expanded `GetDefnFromDB` rows). Delivered subrecord rows read back from `GetDefnToUpdate` with
    FieldType 7, Length 0, UseEdit 0, DefGUICtl 0. The native save (`pssys!rdmupd.cpp`, 8.61 `0x180436270`)
    writes `SUBRECORD = (type == 7) ? 'Y' : 'N'`, the same rule App Designer itself uses.
  - Verified on EP92U058 (probe5, rolled back): a row with only `FieldName = <subrecord>` and `FieldType = 7` works
    through both `SaveNewDefn` (new record) and `GetDefnToUpdate` + `Append_Rft` + `UpdateDefn` (existing record).
    Both wrote `SUBRECORD = 'Y'`, USEEDIT 0, DEFGUICONTROL 0, exactly like delivered rows; the key index was
    regenerated.
  - Live run 2026-12-10 (generated program, rolled back): appending ACV_CONFIG_SBR to an existing record with
    `FieldType = 7` wrote SUBRECORD Y, USEEDIT 0, DEFGUICONTROL 0. Moving a subrecord row (delete + append) is the
    same operation; not run separately yet.
  - Not yet tested: a subrecord whose own fields are keys (does the "_" index include them?).
- **`UseEdit` bit 0x800000 (8388608):** set ⇔ the row has no label override (LABEL_ID blank).
  - Delivered rows: 1,142,647 have the bit and no label, 37,140 have a label and no bit; 165 + 1 exceptions.
  - %Metadata does **not** maintain it, so Apply sets it when `label_id` is empty and clears it when set.
  - The other bits are the ones `record.yaml` decodes (Key 1 … AutoUpdate 32768).
- **Defaults to set:** delivered rows have DEFGUICONTROL 99 and records BUILDSEQNO 1. Unset, %Metadata writes 0.
- **Delete:** `DeleteDefn(key)` removes PSRECDEFN, PSRECFIELD, PSINDEXDEFN and PSKEYDEFN, but **not the view's SQL**
  (corrected 2026-12-10: the live run left PSSQLTEXTDEFN behind; probe 1 had deleted the SQL separately). Apply
  deletes it with `SqlRepositoryDefn_Manager.DeleteDefn(Key(Class_Sql, name, Class_SqlType, "2"))`. As for fields,
  `DeleteDefn` returns True even for a record that doesn't exist, so check first.
- **View SQL stub:**
  - Manager `%Metadata:SqlRepositoryDefn`, key `Key(Key:Class_Sql, name, Key:Class_SqlType, "2")`.
  - `CreateDefn()`, `SqlId = name`, `SqlType = "2"`, then `Append_StmtT(0)` with `Market = "GBL"`,
    **`DbType = 32`** (generic, stored `' '`), `EffDt = Date3(1900,1,1)` and `SqlText`.
  - The default DbType 0 stores `?`, which is a platform variant that review refuses.
  - `SaveNewDefn()`. A record `SaveNewDefn` with `RecType = 1` does not create it.
- `GetDefnFromDB` / `GetDefn` straight after a save in the same session can return Null (cached miss), as for
  fields. Read back with SQL.

## Open points (to check during implementation)

- Whether App Designer opens a %Metadata-created record and view SQL without complaint. Check live once applied,
  as was done for fields.
- Record properties beyond the description (parent, related language, query security, audit record, set control
  field, long description): set through `ArSet` by their catalog names (`ParentRecName`, `RelLangRecName`,
  `QrySecRecName`, `AuditRecName`, `SetCntrlFld`, `DescrLong`), not run live yet. A wrong name fails the Apply
  cleanly ("no property X"), nothing saved.
- A moved row keeps its properties through `ArStash`/`ArRestore` (GetFieldValue/SetFieldValue by name). The live run
  moved DESCR with UseEdit and label intact; the time zone and currency properties weren't set on any moved row yet.
- Adding the new record to the open project (`InsertProjectItemAsync`) after a create.

Probe programs: `861/docs/metadata/record-probes/` (copies of the scratch probes).
