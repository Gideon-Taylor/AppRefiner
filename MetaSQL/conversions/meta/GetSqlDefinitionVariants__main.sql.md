# GetSqlDefinitionVariants / main

## Binds
| # | CLR type | Meaning |
|--:|----------|---------|
| 1 | string | SQLID |
| 2 | string | SQLTYPE ("0" SQL object, "1" App Engine statement, "2" view text) |

## Meta-SQL
```sql
SELECT MARKET, DBTYPE, %DateOut(EFFDT) AS EFFDT, SEQNUM, SQLTEXT
  FROM %Table(PSSQLTEXTDEFN)
 WHERE SQLID = :1
   AND SQLTYPE = :2
 ORDER BY MARKET, DBTYPE, EFFDT DESC, SEQNUM
```

## maxRows
MultiChunkMaxRows (all SEQNUM chunks of every variant)

## Notes / residual risks
- C# (`SqlDefinitionVariant.Assemble`) keeps the latest EFFDT per (MARKET, DBTYPE) and concatenates its chunks.
- EFFDT comes back as YYYY-MM-DD text so the three managers compare it the same way.

## Checklist
- [x] %Table record names
- [x] positional binds only
- [x] static
