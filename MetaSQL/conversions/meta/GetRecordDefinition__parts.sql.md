# GetRecordDefinition / parts

Five catalog constants, run in order; the first decides whether the record exists. C#
(`RecordDefinition.Assemble`) joins the results. View text is read separately through
GetSqlDefinitionVariants (SQLTYPE "2").

## Binds
| # | CLR type | Meaning |
|--:|----------|---------|
| 1 | string | RECNAME (every query) |

## Meta-SQL
```sql
-- GetRecordDefinitionDefn (maxRows 1)
SELECT *
  FROM %Table(PSRECDEFN)
 WHERE RECNAME = :1

-- GetRecordDefinitionFields (SELECT * on PSRECFIELD alone: the proxy can't name R.* of a join)
SELECT *
  FROM %Table(PSRECFIELD)
 WHERE RECNAME = :1
 ORDER BY FIELDNUM

-- GetRecordDefinitionFieldTypes
SELECT F.FIELDNAME, F.FIELDTYPE, F.LENGTH, F.DECIMALPOS
  FROM %Table(PSRECFIELD) R, %Table(PSDBFIELD) F
 WHERE R.RECNAME = :1
   AND F.FIELDNAME = R.FIELDNAME

-- GetRecordDefinitionIndexes
SELECT *
  FROM %Table(PSINDEXDEFN)
 WHERE RECNAME = :1
 ORDER BY INDEXID

-- GetRecordDefinitionKeys
SELECT *
  FROM %Table(PSKEYDEFN)
 WHERE RECNAME = :1
 ORDER BY INDEXID, KEYPOSN

-- GetRecordDefinitionPeopleCode
SELECT OBJECTVALUE2 AS FIELDNAME, OBJECTVALUE3 AS EVENT
  FROM %Table(PSPCMPROG)
 WHERE OBJECTID1 = 1 AND OBJECTVALUE1 = :1
   AND OBJECTID2 = 2 AND OBJECTID3 = 12 AND PROGSEQ = 0
 ORDER BY OBJECTVALUE2, OBJECTVALUE3
```

## maxRows
1 for the definition row, MultiChunkMaxRows for the rest.

## Notes / residual risks
- Subrecord rows (SUBRECORD = 'Y') name the subrecord in FIELDNAME, so the PSDBFIELD join is limited to plain fields.
- DESCRLONG is a long column; the proxy already returns long text (PSSQLTEXTDEFN.SQLTEXT).
- Numeric columns may come back as text and NULLs as empty strings; `DbValue` reads both.

## Checklist
- [x] %Table record names
- [x] positional binds only
- [x] static
- Most queries use `SELECT *` because columns vary by tools release (USEEDIT2 isn't on 8.60); C# reads a missing column as blank.
