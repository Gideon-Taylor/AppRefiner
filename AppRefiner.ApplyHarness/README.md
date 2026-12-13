# AppRefiner.ApplyHarness

This is a console harness for the code assist apply path:

- the managed-apply planners in `AppRefiner/CodeAssist/Managed/*`
- review and readiness
- the connector tools
- the page layout and preview
- the agent guide and schemas

It started as a scratch project during the `project-exploration` work. It lives here so a temp-folder
cleanup can't delete it. It isn't an xUnit project yet, and it isn't in the solution.

```powershell
dotnet run --project AppRefiner.ApplyHarness            # offline checks: PASS/FAIL lines, exit code = failure count
dotnet run --project AppRefiner.ApplyHarness -- live    # writes a %Metadata program to run (rolled back) in App Designer
```

The offline checks run against `FakeDb`, a `DispatchProxy` over `IDataManager` that serves canned table
rows, so they need no database. Generated programs, PNGs and live-run output files go to the `out/`
folder next to the executable (`HarnessPaths.Out`).

The `Live*Gen.cs` modes only build programs. Running them against a database is a manual step. They
create and delete `ZZ_*` test definitions, and they're meant to be run with a rollback (see `Combine.cs`).
