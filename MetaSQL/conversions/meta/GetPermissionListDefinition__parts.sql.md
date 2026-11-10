# GetPermissionListDefinition / parts

Four catalog constants, run in order; the first decides whether the permission list exists.
C# (`PermissionListDefinition.Assemble`) joins the results.

## Binds
| # | CLR type | Meaning |
|--:|----------|---------|
| 1 | string | CLASSID (every query) |

## Meta-SQL
```sql
-- GetPermissionListDefinitionDefn (maxRows 1)
SELECT *
  FROM %Table(PSCLASSDEFN)
 WHERE CLASSID = :1

-- GetPermissionListDefinitionItems
SELECT *
  FROM %Table(PSAUTHITEM)
 WHERE CLASSID = :1
 ORDER BY MENUNAME, BARNAME, BARITEMNAME, PNLITEMNAME

-- GetPermissionListDefinitionServiceOperations
SELECT *
  FROM %Table(PSAUTHWS)
 WHERE CLASSID = :1
 ORDER BY IB_OPERATIONNAME

-- GetPermissionListDefinitionComponentInterfaces
SELECT *
  FROM %Table(PSAUTHBUSCOMP)
 WHERE CLASSID = :1
 ORDER BY BCNAME, BCMETHOD
```

## maxRows
1 for the definition row, MultiChunkMaxRows for the rest.

## Notes / residual risks
- PSAUTHITEM holds both menu/component/page grants and web library (iScript) grants; the
  latter have the WEBLIB_ record in MENUNAME, field in BARNAME, event in BARITEMNAME and
  function in PNLITEMNAME.
- Sign-on times, process/query/mobile access and other PS_ application tables aren't read.

## Checklist
- [x] %Table record names
- [x] positional binds only
- [x] static
- Most queries use `SELECT *` because columns vary by tools release (USEEDIT2 isn't on 8.60); C# reads a missing column as blank.
