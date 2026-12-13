using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync;

static class SqlObjectTests
{
    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSSQLDEFN"] = new() { R("SQLID", "ZZ_X", "SQLTYPE", "0") },
            ["PSSQLTEXTDEFN"] = new() { R("SQLID", "ZZ_X", "SQLTYPE", "0", "MARKET", "GBL", "DBTYPE", " ", "SEQNUM", "0") },
            ["PSPCMNAME"] = new(),
        };
        var db = FakeDb.Create(tables);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var type = new SqlObjectChanges();
        ManagedPlan Plan(string path, string? before, string? after) =>
            type.Plan(new ManagedContext(path, before, after, db, p => files.TryGetValue(p, out var t) ? t : null, p => changed.Contains(p),
                folder => files.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList()));
        void Show(ManagedPlan p, string title)
        {
            Console.WriteLine($"---- {title}: {p.Action} canApply={p.CanApply} nothing={p.NothingToDo}");
            foreach (var x in p.Problems) Console.WriteLine("  problem: " + x);
            foreach (var x in p.Waiting) Console.WriteLine($"  waiting: {x.Message} [{x.SatisfiedBy}]");
            foreach (var x in p.Warnings) Console.WriteLine("  warning: " + x);
            foreach (var x in p.Operations) Console.WriteLine("  op: " + x);
        }
        void Dump(string file, string? program) => File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, file), program ?? "");

        // ---- Ownership, registration, open target; the SQL editor no longer claims sql/*.sql (view SQL is untouched).
        Check(type.Owns("sql/ZZ_X.sql") && type.Owns("sql/ZZ_X.ORACLE.sql") && type.Owns("sql/ZZ_X.CAN.ORACLE.sql"), "Owns every sql/*.sql");
        Check(!type.Owns("records/ZZ_REC/view.sql") && !type.Owns("sql/sub/ZZ_X.sql") && !type.Owns("sql/ZZ_X.txt"), "doesn't own view SQL or other files");
        Check(ManagedDefinitions.For("sql/ZZ_X.ORACLE.sql") is SqlObjectChanges, "registered in ManagedDefinitions.All");
        Check(type.OpenTarget("ZZ_X") == "SQL.ZZ_X.SQLTYPE.0", "OpenTarget: SQL.<name>.SQLTYPE.0 (as the SQL editor target)");
        Check(type.ItemFor("sql/ZZ_X.ORACLE.sql") is { } item && item.ObjectType == ProjectObjectType.Sql && item.Keys.Count == 2 && item.Keys[0].Value == "ZZ_X" && item.Keys[1].Value == "0",
            "ItemFor: the SQL object (SQL + SQLTYPE 0 keys), also for a variant file");
        Check(TextDefinition.FromPath("sql/ZZ_X.sql", out _) == null && TextDefinition.FromPath("sql/ZZ_X.ORACLE.sql", out _) == null,
            "EditorTargets no longer routes sql/*.sql to the SQL editor");
        Check(TextDefinition.FromPath("records/ZZ_REC/view.sql", out _) is { Kind: TextKind.ViewSql }, "view SQL still goes to the SQL editor");

        // ---- New object.
        string sqlText = "SELECT 'A'\r\nFROM PS_INSTALLATION\r\nWHERE 1 = 1 -- \"quoted\"\r\n";
        var create = Plan("sql/ZZ_NEW.sql", null, sqlText);
        Show(create, "new sql/ZZ_NEW.sql");
        Check(create.CanApply && create.Operations.Contains("Create SQL object ZZ_NEW") && create.Program!.Contains("SaveNewDefn") && create.Program.Contains("\"DbType\", 32"),
            "new sql/ZZ_NEW.sql: Create SQL object ZZ_NEW (GBL, generic DbType 32)");
        Check(create.Program!.Contains("\"\"quoted\"\"") && !create.Program.Contains("\r"), "SQL text goes in escaped (quotes doubled, no raw line breaks)");
        Dump("sq-create.pcode", create.Program);
        var dup = Plan("sql/ZZ_X.sql", null, sqlText);
        Check(!dup.CanApply && dup.Problems.Any(p => p.Contains("already exists")), "new sql/ZZ_X.sql for an existing object: problem");
        var bad = Plan("sql/ZZ_'X.sql", null, sqlText);
        Check(!bad.CanApply && bad.Problems.Count > 0, "a name with a quote is refused");
        var empty = Plan("sql/ZZ_NEW.sql", null, "  \r\n");
        Check(!empty.CanApply && empty.Problems.Count > 0, "empty SQL text is refused");

        // ---- Variant of an existing object.
        var variant = Plan("sql/ZZ_X.ORACLE.sql", null, "SELECT 'O' FROM DUAL");
        Show(variant, "new sql/ZZ_X.ORACLE.sql");
        Check(variant.CanApply && variant.Operations.Contains("Add ORACLE variant") && variant.Program!.Contains("Append_StmtT") && variant.Program.Contains("\"DbType\", 50"),
            "new sql/ZZ_X.ORACLE.sql: Add ORACLE variant (DbType 50)");
        Dump("sq-variant.pcode", variant.Program);
        var mkt = Plan("sql/ZZ_X.CAN.sql", null, "SELECT 'C' FROM DUAL");
        Check(mkt.CanApply && mkt.Operations.Contains("Add CAN variant") && mkt.Program!.Contains("\"CAN\""), "new sql/ZZ_X.CAN.sql: Add CAN variant (market)");
        var both = Plan("sql/ZZ_X.CAN.MSSQL.sql", null, "SELECT 'C'");
        Check(both.CanApply && both.Operations.Contains("Add CAN MSSQL variant") && both.Program!.Contains("\"DbType\", 55"), "new sql/ZZ_X.CAN.MSSQL.sql: market and platform");
        var gblSuffix = Plan("sql/ZZ_X.GBL.ORACLE.sql", null, "SELECT 'O'");
        Check(!gblSuffix.CanApply && gblSuffix.Problems.Count > 0, "a .GBL suffix is refused (sync writes NAME.ORACLE.sql)");

        // Variant for an object that doesn't exist: waits for the agent's base file, else refused.
        files["sql/ZZ_NEW.sql"] = sqlText;
        changed.Add("sql/ZZ_NEW.sql");
        var waitBase = Plan("sql/ZZ_NEW.ORACLE.sql", null, "SELECT 'O' FROM DUAL");
        Show(waitBase, "variant of a new object");
        Check(!waitBase.CanApply && waitBase.Problems.Count == 0 && waitBase.Waiting.Count == 1 && waitBase.Waiting[0].SatisfiedBy == "sql/ZZ_NEW.sql",
            "variant of an object the agent's base file creates: Waiting on sql/ZZ_NEW.sql");
        files.Clear(); changed.Clear();
        var noBase = Plan("sql/ZZ_NONE.ORACLE.sql", null, "SELECT 'O' FROM DUAL");
        Check(!noBase.CanApply && noBase.Problems.Count > 0, "variant of an object that doesn't exist (no base file): problem");

        // ---- Edit of an existing object's base file.
        string synced = "SELECT 'A'\nFROM PS_INSTALLATION";
        var update = Plan("sql/ZZ_X.sql", synced, "SELECT 'B'\nFROM PS_INSTALLATION\n");
        Show(update, "edit sql/ZZ_X.sql");
        Check(update.CanApply && update.Operations.Contains("Update SQL object ZZ_X") && update.Program!.Contains("GetDefnToUpdate") && update.Program.Contains("\"SqlText\""),
            "edit sql/ZZ_X.sql: Update SQL object ZZ_X (GetDefnToUpdate, StmtT SqlText)");
        Dump("sq-update.pcode", update.Program);
        var same = Plan("sql/ZZ_X.sql", synced, synced.Replace("\n", "\r\n") + "\r\n");
        Check(same.NothingToDo, "edit that only changes line endings / trailing space: nothing to do");
        tables["PSSQLTEXTDEFN"].Add(R("SQLID", "ZZ_X", "SQLTYPE", "0", "MARKET", "GBL", "DBTYPE", "2", "SEQNUM", "0"));
        var updVariant = Plan("sql/ZZ_X.ORACLE.sql", "SELECT 1 FROM DUAL", "SELECT 2 FROM DUAL");
        Check(updVariant.CanApply && updVariant.Operations.Contains("Update ORACLE variant"), "edit sql/ZZ_X.ORACLE.sql: Update ORACLE variant");
        Dump("sq-update-variant.pcode", updVariant.Program);
        var dupVariant = Plan("sql/ZZ_X.ORACLE.sql", null, "SELECT 2 FROM DUAL");
        Check(!dupVariant.CanApply && dupVariant.Problems.Count > 0, "new variant file for a variant that exists: problem");

        // ---- Delete a variant file.
        var removeVariant = Plan("sql/ZZ_X.ORACLE.sql", "SELECT 1 FROM DUAL", null);
        Show(removeVariant, "delete sql/ZZ_X.ORACLE.sql");
        Check(removeVariant.CanApply && removeVariant.Operations.Contains("Remove ORACLE variant") && removeVariant.Program!.Contains("Delete_StmtT"),
            "deleted sql/ZZ_X.ORACLE.sql: Remove ORACLE variant");
        Dump("sq-remove-variant.pcode", removeVariant.Program);

        // ---- Delete the base file.
        files["sql/ZZ_X.ORACLE.sql"] = "SELECT 1 FROM DUAL";
        var leftVariant = Plan("sql/ZZ_X.sql", synced, null);
        Show(leftVariant, "delete base with variant file left");
        Check(!leftVariant.CanApply && leftVariant.Problems.Any(p => p.Contains("sql/ZZ_X.ORACLE.sql")), "base file deleted with a variant file left: problem");
        files.Clear();
        var delete = Plan("sql/ZZ_X.sql", synced, null);
        Show(delete, "delete base, variants deleted too");
        Check(delete.CanApply && delete.Operations.Any(o => o.StartsWith("Delete SQL object ZZ_X")) && delete.Program!.Contains("DeleteDefn"),
            "base file deleted (variant files too): Delete SQL object ZZ_X");
        Check(delete.Program!.IndexOf("PSPCMNAME", StringComparison.Ordinal) < delete.Program.IndexOf("DeleteDefn(", StringComparison.Ordinal),
            "delete program checks references before deleting");
        Dump("sq-delete.pcode", delete.Program);

        // Referenced by stored PeopleCode outside the agent's changes → problem; the agent's edit drops the reference → Waiting.
        tables["PSPCMNAME"].Add(R("RECNAME", "SQL", "REFNAME", "ZZ_X", "OBJECTID1", "1", "OBJECTVALUE1", "ZZ_REC", "OBJECTID2", "2", "OBJECTVALUE2", "ZZ_FLD",
            "OBJECTID3", "12", "OBJECTVALUE3", "FieldChange", "OBJECTID4", "0", "OBJECTVALUE4", " "));
        var referenced = Plan("sql/ZZ_X.sql", synced, null);
        Show(referenced, "delete while PeopleCode references it");
        Check(!referenced.CanApply && referenced.Problems.Any(p => p.Contains("ZZ_REC")), "delete while PSPCMNAME references it: problem");
        string pcPath = "records/ZZ_REC/ZZ_FLD.FieldChange.pcode";
        changed.Add(pcPath);
        files[pcPath] = "Local string &s;\nSQLExec(\"SELECT 1 FROM DUAL\", &s);\n";
        var dropRef = Plan("sql/ZZ_X.sql", synced, null);
        Show(dropRef, "delete when the agent's PeopleCode edit drops the reference");
        Check(dropRef.Problems.Count == 0 && dropRef.Waiting.Count == 1 && dropRef.Waiting[0].SatisfiedBy == pcPath,
            "delete when the agent's change removes the reference: Waiting on that program file");
        files[pcPath] = "SQLExec(SQL.ZZ_X, &s);\n";
        var keepsRef = Plan("sql/ZZ_X.sql", synced, null);
        Check(!keepsRef.CanApply && keepsRef.Problems.Count > 0, "delete when the agent's version still uses SQL.ZZ_X: problem");
        changed.Clear(); files.Clear();
        tables["PSPCMNAME"].Clear();

        // ---- Review fixes.
        // 1. A removed variant settles: the object still exports (its base file) but not the deleted path.
        Check(ReviewResolver.DeletedFileGone(AppRefiner.CodeAssist.FileChange.Deleted, new[] { "sql/ZZ_X.sql" }, "sql/ZZ_X.ORACLE.sql"),
            "fix 1: deleted variant file the database no longer exports settles");
        Check(!ReviewResolver.DeletedFileGone(AppRefiner.CodeAssist.FileChange.Deleted, new[] { "sql/ZZ_X.sql", "sql/ZZ_X.ORACLE.sql" }, "sql/ZZ_X.ORACLE.sql"),
            "fix 1: deleted file still exported doesn't settle");
        Check(!ReviewResolver.DeletedFileGone(AppRefiner.CodeAssist.FileChange.Modified, new[] { "sql/ZZ_X.sql" }, "sql/ZZ_X.ORACLE.sql"),
            "fix 1: an edited (not deleted) file missing from the export doesn't settle");
        Check(!ReviewResolver.DeletedFileGone(AppRefiner.CodeAssist.FileChange.Deleted, Array.Empty<string>(), "sql/ZZ_X.ORACLE.sql"),
            "fix 1: only when the definition still exists (exports something)");
        // 2. Layout-only edit: nothing to do.
        string oneLine = "SELECT 'A', B FROM PS_INSTALLATION WHERE 1 = 1";
        string formatted = AppRefiner.Shared.SQL.SqlTextFormatter.TryFormat(oneLine);
        Console.WriteLine("formatted: " + formatted.Replace("\n", "\\n"));
        Check(Plan("sql/ZZ_X.sql", formatted, oneLine).NothingToDo && Plan("sql/ZZ_X.sql", oneLine, formatted).NothingToDo,
            "fix 2: an edit that only changes the layout (same once formatted) is nothing to do");
        Check(Plan("sql/ZZ_X.sql", formatted, oneLine.Replace("'A'", "'B'")).CanApply, "fix 2: a real change still applies");
        // 3. Sibling sweep after a SQL delete: only the same object's variant files, and only after the base delete.
        tables["PSSQLTEXTDEFN"].Add(R("SQLID", "ZZ_X", "SQLTYPE", "0", "MARKET", "GBL", "DBTYPE", "2", "SEQNUM", "0"));
        var baseDelete = Plan("sql/ZZ_X.sql", synced, null);
        var variantDelete = Plan("sql/ZZ_X.ORACLE.sql", "SELECT 1 FROM DUAL", null);
        Check(ManagedApplier.SettlesWithDelete(baseDelete, "sql/ZZ_X.sql", "sql/ZZ_X.ORACLE.sql") &&
              !ManagedApplier.SettlesWithDelete(baseDelete, "sql/ZZ_X.sql", "sql/ZZ_Y.sql") &&
              !ManagedApplier.SettlesWithDelete(baseDelete, "sql/ZZ_X.sql", "sql/ZZ_XY.ORACLE.sql"),
            "fix 3: a SQL object delete settles only its own variant files");
        Check(!ManagedApplier.SettlesWithDelete(variantDelete, "sql/ZZ_X.ORACLE.sql", "sql/ZZ_X.CAN.sql"),
            "fix 3: removing a variant settles no other file");
        var menuDelete = new MenuChanges().Plan(new ManagedContext("menus/ZZ_M/menu.yaml", "menu: ZZ_M\n", null, db, _ => null));
        Check(ManagedApplier.SettlesWithDelete(menuDelete, "menus/ZZ_M/menu.yaml", "menus/ZZ_M/USE.A.ItemSelected.pcode") &&
              !ManagedApplier.SettlesWithDelete(menuDelete, "menus/ZZ_M/menu.yaml", "menus/ZZ_N/menu.yaml"),
            "fix 3: other kinds keep the folder rule");
        // Final MINOR-6: a content reference delete settles no other file of its folder (other crefs, subfolders, _folder.yaml);
        // flat folders (permission_lists/...) don't settle other definitions of the kind; a page's layout.txt still settles.
        var crefDelete = new ManagedPlan(new ContentReferenceChanges(), "ZZ_A", ManagedAction.Delete);
        Check(!ManagedApplier.SettlesWithDelete(crefDelete, "portal_registry/EMPLOYEE/ZZ_F/ZZ_A.yaml", "portal_registry/EMPLOYEE/ZZ_F/ZZ_B.yaml") &&
              !ManagedApplier.SettlesWithDelete(crefDelete, "portal_registry/EMPLOYEE/ZZ_F/ZZ_A.yaml", "portal_registry/EMPLOYEE/ZZ_F/ZZ_SUB/ZZ_C.yaml") &&
              !ManagedApplier.SettlesWithDelete(crefDelete, "portal_registry/EMPLOYEE/ZZ_F/ZZ_A.yaml", "portal_registry/EMPLOYEE/ZZ_F/_folder.yaml"),
            "final MINOR-6: a cref delete settles no other cref, subfolder file or _folder.yaml under its folder");
        var plDelete = new ManagedPlan(new PermissionListChanges(), "ZZ_PL", ManagedAction.Delete);
        Check(!ManagedApplier.SettlesWithDelete(plDelete, "permission_lists/ZZ_PL.yaml", "permission_lists/ZZ_PL2.yaml"),
            "final MINOR-6: a permission list delete doesn't settle another deleted permission list");
        var pageDelete = new ManagedPlan(new PageChanges(), "ZZ_P", ManagedAction.Delete);
        Check(ManagedApplier.SettlesWithDelete(pageDelete, "pages/ZZ_P/page.yaml", "pages/ZZ_P/layout.txt") &&
              ManagedApplier.SettlesWithDelete(pageDelete, "pages/ZZ_P/page.yaml", "pages/ZZ_P/Activate.pcode"),
            "final MINOR-6: a page delete still settles its layout.txt and PeopleCode");
        // Final MINOR-7: the "deleted file the definition no longer exports" settle is for SQL object variants only.
        Check(!ReviewResolver.DeletedFileGone(AppRefiner.CodeAssist.FileChange.Deleted, new[] { "pages/ZZ_P/page.yaml" }, "pages/ZZ_P/layout.txt"),
            "final MINOR-7: another kind's deleted file missing from its export doesn't settle");
        // 4. Saved text compared after formatting for SQL objects.
        Check(SaveResync.SameSavedText("sql/ZZ_X.sql", oneLine, formatted), "fix 4: unformatted agent SQL equals the formatted export");
        Check(!SaveResync.SameSavedText("sql/ZZ_X.sql", oneLine.Replace("'A'", "'B'"), formatted), "fix 4: different SQL still differs");
        Check(!SaveResync.SameSavedText("html/ZZ_H.html", oneLine, formatted) || oneLine == formatted, "fix 4: other files compare as before");
        // 5. A variant added to an object that exists isn't added to the project again.
        tables["PSSQLTEXTDEFN"].RemoveAll(r => r["DBTYPE"] == "2");
        Check(!Plan("sql/ZZ_X.ORACLE.sql", null, "SELECT 'O' FROM DUAL").AddsToProject && Plan("sql/ZZ_NEW.sql", null, sqlText).AddsToProject,
            "fix 5: only a new SQL object is added to the project");
        // 6. Only statement and no base row: the message doesn't point at a base file that isn't there.
        tables["PSSQLDEFN"].Add(R("SQLID", "ZZ_O", "SQLTYPE", "0"));
        tables["PSSQLTEXTDEFN"].Add(R("SQLID", "ZZ_O", "SQLTYPE", "0", "MARKET", "GBL", "DBTYPE", "2", "SEQNUM", "0"));
        var only = Plan("sql/ZZ_O.ORACLE.sql", "SELECT 1 FROM DUAL", null);
        Show(only, "remove the only (ORACLE) statement");
        Check(!only.CanApply && only.Problems.Count == 1 && !only.Problems[0].Contains("sql/ZZ_O.sql"), "fix 6: only-statement message without a base row");
        return fails;
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
