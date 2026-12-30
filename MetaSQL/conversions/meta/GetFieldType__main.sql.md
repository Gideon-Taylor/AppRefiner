# GetFieldType / main

## Binds
| # | CLR type | Meaning |
|--:|----------|---------|
| 1 | string | FIELDNAME |

## Meta-SQL
```sql
SELECT FIELDTYPE, FIELDNAME
  FROM %Table(PSDBFIELD)
 WHERE FIELDNAME = :1
```

## maxRows
1 expected

## Notes / residual risks
- FIELDNAME is selected so that the proxy's row for no match (zeros and blanks) can be told from a real one.
- C# maps FIELDTYPE decimal codes to PeopleCodeType enum.

## Checklist
- [x] %Table record names
- [x] positional binds only
- [x] static
