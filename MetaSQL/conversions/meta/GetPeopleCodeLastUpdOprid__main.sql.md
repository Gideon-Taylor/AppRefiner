# GetPeopleCodeLastUpdOprid / main

## Binds
| # | CLR type | Meaning |
|--:|----------|---------|
| 1..14 | int, string (alternating) | OBJECTID1..7 / OBJECTVALUE1..7 (`BuildProgramFieldBinds`, unused pairs 0 / " ") |

## Meta-SQL
```sql
SELECT LASTUPDOPRID
  FROM %Table(PSPCMPROG)
 WHERE OBJECTID1 = :1 AND OBJECTVALUE1 = :2
   AND OBJECTID2 = :3 AND OBJECTVALUE2 = :4
   AND OBJECTID3 = :5 AND OBJECTVALUE3 = :6
   AND OBJECTID4 = :7 AND OBJECTVALUE4 = :8
   AND OBJECTID5 = :9 AND OBJECTVALUE5 = :10
   AND OBJECTID6 = :11 AND OBJECTVALUE6 = :12
   AND OBJECTID7 = :13 AND OBJECTVALUE7 = :14
   AND PROGSEQ = 0
```

## maxRows
1

## Notes / residual risks
- Project sync uses it to skip PeopleTools-delivered programs (LASTUPDOPRID = 'PPLTOOLS').

## Checklist
- [x] %Table record names
- [x] positional binds only
- [x] static
