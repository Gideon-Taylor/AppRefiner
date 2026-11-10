# GetRoleDefinition / parts

Two catalog constants, run in order; the first decides whether the role exists. C#
(`RoleDefinition.Assemble`) joins the results. Role members (PSROLEUSER) are user data and
aren't read.

## Binds
| # | CLR type | Meaning |
|--:|----------|---------|
| 1 | string | ROLENAME (every query) |

## Meta-SQL
```sql
-- GetRoleDefinitionDefn (maxRows 1)
SELECT *
  FROM %Table(PSROLEDEFN)
 WHERE ROLENAME = :1

-- GetRoleDefinitionClasses
SELECT CLASSID
  FROM %Table(PSROLECLASS)
 WHERE ROLENAME = :1
 ORDER BY CLASSID
```

## maxRows
1 for the definition row, MultiChunkMaxRows for the permission lists.

## Notes / residual risks
- Dynamic role rule columns (query / PeopleCode / LDAP rules) aren't read yet.

## Checklist
- [x] %Table record names
- [x] positional binds only
- [x] static
- Most queries use `SELECT *` because columns vary by tools release (USEEDIT2 isn't on 8.60); C# reads a missing column as blank.
