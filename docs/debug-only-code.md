# Debug-only code un-gated for release testing

These were wrapped in `#if DEBUG` (left out of Release builds). The guards were removed so they
could be tested in a Release build. Each site carries a `// DEBUG-ONLY:` comment; find them all with:

```
git grep -n "DEBUG-ONLY:"
```

Before a public release, decide for each one: put the `#if DEBUG` back, delete it, or promote it to
a real feature (and drop the "Debug" naming and the marker).

| File | What it is | Was gated |
| --- | --- | --- |
| `AppRefiner/Commands/BuiltIn/DebugProjectOperationCommands.cs` | Debug project commands: insert/remove item, open project, restore removed items, open definition, write code at event, ... (`DebugProjectUi` above the marker was never gated; Generate Delta Projects uses it) | From the marker to end of file |
| `AppRefiner/Commands/BuiltIn/DebugMetadataFieldCommands.cs` | Debug: Metadata - Create / Delete Test Field. Runs the %Metadata field templates in App Designer through the SQL proxy (`ExecPeopleCode`) and writes to the database (commits only if every step passes) | Never gated; new, added un-gated |
| `AppRefiner/Commands/BuiltIn/DebugListOpenDefinitionsCommand.cs` | Lists definitions open in App Designer's editors | Whole file |
| `AppRefiner/Commands/BuiltIn/DebugListProjectItemsCommand.cs` | Shows the open project's live items from the hook | Whole file |
| `AppRefiner/Commands/BuiltIn/DebugOpenSequenceCommand.cs` | Probe for code assist Apply All: opens events in sequence | Whole file |
| `AppRefiner/Commands/BuiltIn/DebugImportProbeCommand.cs`, `AppRefiner.Core/ProjectSync/Import/ImportProbe.cs` | Debug: Source Control - Time an Import. Lists every definition through the SQL proxy (`DefinitionCatalog`, which stays), exports a sample, checks that each file leads back to its definition, and times it (source control experiment, 2026-12-29). The catalog uses `ImportProbe.RowCap` and `ProgramFields`: move those if this is deleted | Never gated: needed in a signed Release build. Remove or promote when source control import is built |
| `SqlProxyDataManager.ListDefinitionKeys`, `ImportProbe.Types` | Lists the names with a prefix of six kinds of definition. Used only outside this repository, by another plugin's debug commands, which decide what to delete by it: don't change what it lists (source control experiment, 2026-12-29) | Never gated. Remove when that plugin no longer uses it |
| `AppRefiner/Linters/BlockExitModeLinter.cs` | Annotates block exit modes (CompletionAnalyzer) | Whole file; inactive by default |
| `AppRefiner/Linters/UntypedExpressionLinter.cs` | Marks where type inference gave up | Whole file; inactive by default |
| `AppRefiner/Refactors/MarkStatementNumbersRefactor.cs` | Marks parser statement numbers on each line | `IsHidden` was `true` in Release |
