# Source control experiments: results

Plan: `docs/superpowers/plans/2026-12-29-source-control-experiments.md`

## Import timing (ISDEV1, RDP server, signed Release build, SQL proxy, 2026-12-29)

Prefixes `IS_, FUNCLIB_IS_, WEBLIB_IS_`, every definition of six types. **10,275 definitions in 136 s, no failures, nothing cut off.**

| Type | Definitions | Time | Each | Size |
|---|---|---|---|---|
| Record | 2,048 | 51.5 s | 25 ms | 3,576 KB |
| Field | 2,675 | 24.2 s | 9 ms | 1,763 KB |
| Page | 465 | 26.0 s | 56 ms | 2,338 KB |
| SQL | 1,485 | 7.7 s | 5 ms | 396 KB |
| App Engine | 40 | 2.0 s | 49 ms | 437 KB |
| PeopleCode | 3,562 | 24.8 s | 7 ms | 12,898 KB |

- App Designer's longest measured wait was under 0.05 s. Its memory went from 40 to 65 MB.
- The sample of 50 per type took 12 s and estimated 3.5 min, so it overestimates.
- Largest listing: 3,562 rows, against the proxy's limit of 10,000.
- Not measured: other types (components, menus, message catalog and so on), writing files and committing them.
- With a second App Designer open on the master database, the report named the right database.
- Not run: Stop.

**Conclusion:** import one definition at a time. No batched reads or restartable portions are needed for a database this size.

## Restore without a session (EP92U058, 2026-12-29)

Code Assist's applier ran on a throwaway folder: no agent or session window, and no change to
the code that writes to the database. Tested on a field, record, page, SQL definition, record PeopleCode and app classes.

| # | Change undone | Result | Time |
|---|---|---|---|
| 1 | Edited PeopleCode, SQL and two classes, one using the other | 4 of 4, in dependency order | 1.0 s |
| 2 | Field length, a field added to the record, a control moved on the page | 3 of 4; the record was refused, then went back on a second run | 0.6 s |
| 3 | New class and new SQL | Both deleted, nothing else touched | 0.4 s |
| 4 | Deleted SQL | Created again and added to the project | 0.3 s |
| 2 again, after the fix below | Same changes | 4 of 4 in one run | 0.9 s |
| 6, after the fix | A new field with its own PeopleCode on an existing record | 3 of 3: the code, then the record, then the field | 0.6 s |
| 5 | Edited SQL and a class left open in its editor | SQL went back; the class was refused as open | 0.2 s |

Found:

- **False "changed since it was synced" on the record (2).** `record.yaml` holds a copy of each field's type, so
  restoring the field changed the record's file. Code Assist sessions could hit this too. Fixed for records, pages,
  components, services, service operations, documents and App Engine programs (AppRefinerCodeAssist `0c34308`); only the
  record fix was tried live.
- **Still open:** App Engine section variants. Changing `public` on two variants of a section together refuses one of them.
- **Warnings about reference-only content** (a field's type, the PeopleCode list) appear in the plan although the
  developer didn't change those. Removing generated content settles this too.
- **`layout.txt` shows in the plan as "can't apply"** although it comes right by itself when the page is restored.
  Removing generated files settles this.
- **A deleted definition stays in the App Designer project.** Undo has to take it out, or say so.
- **A definition created again is only added to the open project:** the developer must save the project.
- **The messages speak to Code Assist's agent** ("the agent's version", "as you wrote it"). Source control needs its own.

**Conclusion:** `IDefinitionApplier` can wrap this. The remaining definition types weren't tried.
