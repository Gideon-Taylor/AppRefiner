# GetOpenTargets / Page

## Purpose
Open-target search arm for classic Page definitions (PSPNLDEFN PNLUSE without bit 16384, the fluid bit).

## Original binds (Oracle named → will become positional)
| Order | Oracle name | CLR type | Meaning |
|------:|-------------|----------|---------|
| 1 | :id_search | string | Escaped ID search term (underscore escaped as \_); empty = no ID filter |
| 2 | :descr_search | string | Escaped description search term; empty = no description filter |

## Original Oracle SQL
```sql
SELECT 'Page' AS DEFN_TYPE, PNLNAME AS ID, DESCR AS DESCR, LASTUPDDTTM
FROM   PSPNLDEFN
WHERE  BITAND(PNLUSE, 16384) = 0
   AND (LENGTH(:id_search) = 0 OR UPPER(PNLNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
   AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
   AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)
```

## Notes
- Fluid is PNLUSE bit 16384, not PNLTYPE 7 (only the PSL_* layout pages; Metadata-Research §23.1). The meta-SQL form uses `FLOOR(PNLUSE / 16384) - 2 * FLOOR(PNLUSE / 32768)` (no bit-and in meta-SQL); SQL Server uses `(PNLUSE & 16384)`.
- Arm from GetUnionClauseForType; outer CTE/ROW_NUMBER ranking wrapper is **not** extracted (ranking moves to C#).
- Shared binds :id_search / :descr_search (and wrapper-only :max_rows_per_type, :sort_by_date) supplied by GetOpenTargets.
- Filter requires at least one of id_search/descr_search non-empty.
- maxRows: per-type limit applied by outer wrapper in Oracle; for Meta-SQL apply in C#
