# Record changes from code assist (design)

Status: design agreed 2026-12-10, %Metadata behaviour verified on EP92U058 (8.63) with three rolled-back probes.
Not implemented yet.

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
| Adds/edits `records/REC/view.sql` next to it | The view's SQL, applied into App Designer's SQL editor as today |

No new MCP tool. New fields themselves still come from `request_field_change`. The record only references them.

### Submit (check)

AppRefiner diffs the agent's `record.yaml` against the baseline (or nothing, for a new record). It produces an
operation list, and refuses the submission with what to fix if:

- a field doesn't exist (create it with `request_field_change` first), or a name is too long;
- a key it can't apply changed: `indexes`, field `type` (a copy of the field definition), `peoplecode`, `raw`,
  `owner_id`, `query`;
- a subrecord row was added or moved (see Findings), or a field was moved across a subrecord row;
- the record type changes to or from a kind it doesn't handle (v1: `table`, `view`, `derived`; not `subrecord`,
  `dynamic_view`, `query_view`, `temporary_table`);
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

The `view.sql` item stays Waiting ("record has no view SQL yet") until the record is applied. For a new view, Apply
also writes a stub SQL definition, after which `view.sql` is Ready and applies into the SQL editor as today.
Order: record first, then view SQL.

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
  - No row property marks a subrecord, so we can't create or re-insert one. v1 leaves subrecord rows in place and
    refuses edits that would move or add them.
- **`UseEdit` bit 0x800000 (8388608):** set ⇔ the row has no label override (LABEL_ID blank).
  - Delivered rows: 1,142,647 have the bit and no label, 37,140 have a label and no bit; 165 + 1 exceptions.
  - %Metadata does **not** maintain it, so Apply sets it when `label_id` is empty and clears it when set.
  - The other bits are the ones `record.yaml` decodes (Key 1 … AutoUpdate 32768).
- **Defaults to set:** delivered rows have DEFGUICONTROL 99 and records BUILDSEQNO 1. Unset, %Metadata writes 0.
- **Delete:** `DeleteDefn(key)` removes PSRECDEFN, PSRECFIELD, PSINDEXDEFN, PSKEYDEFN **and the view's SQL**
  (PSSQLDEFN/PSSQLTEXTDEFN). As for fields, it returns True even for a record that doesn't exist, so check first.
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
- Record properties beyond the basics (parent, related language, query security, audit record, set control
  field): their property names are in the catalog but not exercised yet.
- Rows that copy field-row properties: confirm every property `record.yaml` carries survives a reorder (copy
  `UseEdit`, `UseEdit2`, `EditTable`, `DefRecName`, `DefFieldName`, `SetCntrlFld`, `LabelID`, `DefGUICtl`,
  `TimeZoneUse`, `TimeZoneFieldName`, `CurrencyCtlUse`, `RelTmDtFieldName`, `CurCtlFieldName`).

Probe programs: `861/docs/metadata/record-probes/` (copies of the scratch probes).
