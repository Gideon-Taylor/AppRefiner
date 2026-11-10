# GetAppEngineDefinition / parts

Seven catalog constants, run in order; the first decides whether the program exists. C#
(`AppEngineDefinition.Assemble`) joins sections, steps and actions on (AE_SECTION, MARKET,
DBTYPE) and, where steps/actions carry EFFDT, keeps the latest one per section. PSAESECTDEFN has
no EFFDT, so no query names it. Action SQL text is read separately
through GetSqlDefinitionVariants (the action's SQLID, SQLTYPE "1").

## Binds
| # | CLR type | Meaning |
|--:|----------|---------|
| 1 | string | AE_APPLID (every query) |

## Meta-SQL
```sql
-- GetAppEngineDefinitionDefn (maxRows 1)
SELECT * FROM %Table(PSAEAPPLDEFN) WHERE AE_APPLID = :1

-- GetAppEngineDefinitionState
SELECT * FROM %Table(PSAEAPPLSTATE) WHERE AE_APPLID = :1

-- GetAppEngineDefinitionTempTables
SELECT * FROM %Table(PSAEAPPLTEMPTBL) WHERE AE_APPLID = :1

-- GetAppEngineDefinitionSections
SELECT * FROM %Table(PSAESECTDEFN) WHERE AE_APPLID = :1

-- GetAppEngineDefinitionSteps
SELECT * FROM %Table(PSAESTEPDEFN) WHERE AE_APPLID = :1

-- GetAppEngineDefinitionActions
SELECT * FROM %Table(PSAESTMTDEFN) WHERE AE_APPLID = :1

-- GetAppEngineDefinitionPeopleCode
SELECT OBJECTID1, OBJECTVALUE1, ..., OBJECTID7, OBJECTVALUE7
  FROM %Table(PSPCMPROG)
 WHERE OBJECTID1 = 66 AND OBJECTVALUE1 = :1 AND PROGSEQ = 0
 ORDER BY OBJECTVALUE2, OBJECTVALUE3, OBJECTVALUE4, OBJECTVALUE5, OBJECTVALUE6
```

## maxRows
1 for the program row, MultiChunkMaxRows for the rest.

## Notes / residual risks
- `SELECT *` on purpose: AE columns vary by tools release. Only AE_SECTION, MARKET, DBTYPE, EFFDT (when present),
  AE_STEP, AE_SEQ_NUM, AE_STMT_TYPE and SQLID are read by name; every other column
  goes into a properties map.

## Checklist
- [x] %Table record names
- [x] positional binds only
- [x] static
