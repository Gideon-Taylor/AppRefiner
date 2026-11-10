# GetFieldDefinition / parts

Three catalog constants, run in order; the first decides whether the field exists. C#
(`FieldDefinition.Assemble`) joins the results.

## Binds
| # | CLR type | Meaning |
|--:|----------|---------|
| 1 | string | FIELDNAME (every query) |

## Meta-SQL
```sql
-- GetFieldDefinitionDefn (maxRows 1)
SELECT *
  FROM %Table(PSDBFIELD)
 WHERE FIELDNAME = :1

-- GetFieldDefinitionLabels
SELECT *
  FROM %Table(PSDBFLDLABL)
 WHERE FIELDNAME = :1
 ORDER BY LABEL_ID

-- GetFieldDefinitionTranslates
SELECT X.*, %DateOut(X.EFFDT) AS EFFDT_TEXT
  FROM %Table(PSXLATITEM) X
 WHERE X.FIELDNAME = :1
 ORDER BY FIELDVALUE, EFFDT
```

## maxRows
1 for the definition row, MultiChunkMaxRows for the rest.

## Notes / residual risks
- Every effective-dated translate row is returned, not just the current one.
- EFFDT comes back as YYYY-MM-DD text so the three managers agree.

## Checklist
- [x] %Table record names
- [x] positional binds only
- [x] static
- Most queries use `SELECT *` because columns vary by tools release (USEEDIT2 isn't on 8.60); C# reads a missing column as blank.
