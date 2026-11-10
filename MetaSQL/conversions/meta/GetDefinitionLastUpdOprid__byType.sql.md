# GetDefinitionLastUpdOprid / byType

One catalog constant per `DefinitionOwnerType`; each returns at most one row.

## Binds
| # | CLR type | Meaning |
|--:|----------|---------|
| 1 | string | Definition name (SQLID, CONTNAME, RECNAME, FIELDNAME, ROLENAME or CLASSID) |

## Meta-SQL
```sql
-- GetDefinitionLastUpdOpridSql
SELECT LASTUPDOPRID
  FROM %Table(PSSQLDEFN)
 WHERE SQLID = :1
   AND SQLTYPE = '0'

-- GetDefinitionLastUpdOpridHtml
SELECT LASTUPDOPRID
  FROM %Table(PSCONTDEFN)
 WHERE CONTNAME = :1
   AND CONTTYPE = 4

-- GetDefinitionLastUpdOpridRecord
SELECT LASTUPDOPRID
  FROM %Table(PSRECDEFN)
 WHERE RECNAME = :1

-- GetDefinitionLastUpdOpridField
SELECT LASTUPDOPRID
  FROM %Table(PSDBFIELD)
 WHERE FIELDNAME = :1

-- GetDefinitionLastUpdOpridRole
SELECT LASTUPDOPRID
  FROM %Table(PSROLEDEFN)
 WHERE ROLENAME = :1

-- GetDefinitionLastUpdOpridPermissionList
SELECT LASTUPDOPRID
  FROM %Table(PSCLASSDEFN)
 WHERE CLASSID = :1
```

## maxRows
1

## Notes / residual risks
- Project sync uses it to skip PeopleTools-delivered definitions (LASTUPDOPRID = 'PPLTOOLS').
- PSCONTDEFN can hold several rows per CONTNAME (language/alternate content); the first row is used.

## Checklist
- [x] %Table record names
- [x] positional binds only
- [x] static
