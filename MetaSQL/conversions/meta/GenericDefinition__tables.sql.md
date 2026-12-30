# GetRecordsWithField / QueryRecordRows (generic definitions)

Used by `GenericDefinitionReader` for definitions read table by table (Integration Broker,
process scheduler). The table lists live in `GenericDefinitions` (ProjectSync/Handlers).

## Binds
GetRecordsWithField: 1 = FIELDNAME.
QueryRecordRows: one string bind per key column, in key order.

## Meta-SQL
```sql
-- GetRecordsWithField (MultiChunkMaxRows)
SELECT D.RECNAME, D.SQLTABLENAME
  FROM %Table(PSRECFIELDDB) R, %Table(PSRECDEFN) D
 WHERE R.FIELDNAME = :1
   AND D.RECNAME = R.RECNAME
   AND D.RECTYPE = 0
 ORDER BY D.RECNAME

-- QueryRecordRowsTemplate (maxRows = GenericDefinitionReader.MaxRowsPerTable)
SELECT *
  FROM %Table({RECNAME})
 WHERE {WHERE}            -- KEY1 = :1 [AND KEY2 = :2]
```

## Notes / residual risks
- Not static: {RECNAME} and the key column names come from the fixed table lists in
  `GenericDefinitions` and are checked against ^[A-Z0-9_#@$]+$ before use. Values are always bound.
- GetRecordsWithField reads PSRECFIELDDB so columns that come from a subrecord count (documents are keyed
  through PSLSDEFNKEY_SBR: IB_PACKAGEID, IB_SCHEMANAME, IB_VARIANTNAME).
- Only tables that GetRecordsWithField reports for every key column are queried, so a table
  missing on a tools release is skipped instead of failing.
- When nothing matches, the proxy can answer with one row: zeros in the number columns, blanks in the rest.
  SqlProxyDataManager drops a result's only row when its key columns can't be the values bound.
- Oracle/SQL Server build the table name themselves: SQLTABLENAME, else RECNAME for PS* records,
  else PS_ + RECNAME.

## Checklist
- [x] %Table record names
- [x] positional binds only
- [ ] static (template; see notes)
