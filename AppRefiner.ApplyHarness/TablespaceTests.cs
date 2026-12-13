using System.Data;
using System.Reflection;
using AppRefiner.CodeAssist.Connector;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.ProjectSync.Handlers;

/// <summary>Record tablespace (PSRECTBLSPC): sync key, create/edit plans, default choice, find_definitions kind, stale message.</summary>
static class TablespaceTests
{
    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

        var catalog = new List<(string Name, string DbName)> { ("PTAPP", "PSFSDMO"), ("PTTBL", "PSFSDMO"), ("FSAPP", "PSFSDMOF"), ("GLAPP", "PSFSDMOG"), ("PSIMAGE2", "PSFSDMOX") };

        // ---- list cleaning and the default
        var cleaned = RecordTablespaces.Clean(new List<(string, string)> { ("", ""), (" ", " "), ("ptapp ", "PSFSDMO "), ("PTAPP", "PSFSDMO"), ("FSAPP", "PSFSDMOF") });
        Check(cleaned.Count == 2 && cleaned[0] == ("FSAPP", "PSFSDMOF") && cleaned[1] == ("PTAPP", "PSFSDMO"), "Clean: blank rows dropped (the proxy's empty row), trimmed, upper, distinct, sorted");
        Check(RecordTablespaces.Clean(null).Count == 0, "Clean(null): empty");
        Check(RecordTablespaces.Choose(catalog, null) == ("PTAPP", "PSFSDMO"), "Choose: PTAPP when present");
        Check(RecordTablespaces.Choose(catalog, "glapp") == ("GLAPP", "PSFSDMOG"), "Choose: the remembered space when it's in the list");
        Check(RecordTablespaces.Choose(catalog, "NOPE") == ("PTAPP", "PSFSDMO"), "Choose: a remembered space not in the list falls back to PTAPP");
        var noPtapp = catalog.Where(c => c.Name != "PTAPP").OrderBy(c => c.Name).ToList();
        Check(RecordTablespaces.Choose(noPtapp, null) == noPtapp[0], "Choose: the first when there's no PTAPP");
        Check(RecordTablespaces.Choose(new List<(string, string)>(), null) == null, "Choose: nothing in an empty list");

        // ---- remembered per database
        string s1 = RecordTablespaces.Remember(null, "EP92U058", "GLAPP");
        string s2 = RecordTablespaces.Remember(s1, "HRDMO", "FSAPP");
        string s3 = RecordTablespaces.Remember(s2, "ep92u058", "PTTBL");
        Check(RecordTablespaces.Remembered(s3, "EP92U058") == "PTTBL" && RecordTablespaces.Remembered(s3, "HRDMO") == "FSAPP", "Remember: one entry per database (case-insensitive), replaced");
        Check(RecordTablespaces.Remembered(s3, "OTHER") == null && RecordTablespaces.Remembered("", "X") == null && RecordTablespaces.Remembered("garbage", "X") == null,
            "Remembered: null for an unknown database or an odd setting");

        // ---- close matches
        var close = RecordTablespaces.CloseMatches(catalog, "PTAP");
        Check(close.Count > 0 && close.Count <= 5 && close[0] == "PTAPP", "CloseMatches: nearest first, a few at most");

        // ---- sync: tablespace from PSRECTBLSPC
        string Synced(int recType, params (string DbType, string Space)[] rows)
        {
            var db = TsDb.Create(new RecordDefinition { RecName = "ZZ_TB_S", RecType = recType }, rows, catalog);
            var files = new RecordSyncHandler().Export(RecordDefinitionChanges.ProjectItem("ZZ_TB_S"), db);
            return files.First().Content.Replace("\r\n", "\n");
        }
        string generic = Synced(0, ("1", "PSIMAGE2"), (" ", "PTTBL"), ("4", "PSIMAGE2"));
        Check(generic.Contains("\ntablespace: PTTBL\n"), "sync: table writes the generic (DBTYPE ' ') row's space");
        Check(Synced(7, (" ", "PTAPP")).Contains("\ntablespace: PTAPP\n"), "sync: temporary table writes it too");
        Check(Synced(0, ("4", "GLAPP"), ("1", "FSAPP")).Contains("\ntablespace: FSAPP\n"), "sync: only platform rows (platform unknown): the first by DBTYPE");
        Check(!Synced(0).Contains("tablespace:"), "sync: a table with no row writes no key");
        Check(!Synced(1, (" ", "PSMATVW")).Contains("tablespace:"), "sync: a view (even a materialized one with a row) writes no key");
        Check(!Synced(0, ("", "")).Contains("tablespace:"), "sync: the proxy's blank row is ignored");
        int at = generic.IndexOf("tablespace:"), typeAt = generic.IndexOf("\ntype:"), rawAt = generic.IndexOf("raw:");
        Check(at > typeAt && at < rawAt, "sync: tablespace comes after the record's own keys, before fields and raw");

        // ---- plans
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSRECDEFN"] = new() { R("RECNAME", "ZZ_TB_OLD", "RECTYPE", "0"), R("RECNAME", "ZZ_TB_TMP", "RECTYPE", "7"), R("RECNAME", "ZZ_TB_VW", "RECTYPE", "1"),
                                    R("RECNAME", "ZZ_TB_P", "RECTYPE", "0") },
            ["PSRECTBLSPC"] = new() { R("RECNAME", "ZZ_TB_P", "DBTYPE", " ", "DDLSPACENAME", "PTAPP", "DBNAME", "PSFSDMO"),
                                      R("RECNAME", "ZZ_TB_P", "DBTYPE", "2", "DDLSPACENAME", "PTTBL", "DBNAME", "PSFSDMO"),
                                      R("RECNAME", "", "DBTYPE", "", "DDLSPACENAME", "", "DBNAME", "") },
            ["PSDBFIELD"] = new() { R("FIELDNAME", "OPRID"), R("FIELDNAME", "DESCR") },
        };
        var pdb = TsDb.Create(null, Array.Empty<(string, string)>(), catalog, tables);
        var type = new RecordDefinitionChanges();
        var files = new Dictionary<string, string> { ["records/ZZ_TB_V2/view.sql"] = "SELECT OPRID FROM PSOPRDEFN" };
        ManagedPlan Plan(string path, string? before, string? after, (string, string)? chosen = null, bool noDefault = false)
        {
            var context = new ManagedContext(path, before, after, pdb, p => files.TryGetValue(p, out var t) ? t : null);
            if (chosen != null) context = new ManagedContext(path, before, after, pdb, p => files.TryGetValue(p, out var t) ? t : null) { DefaultTablespace = () => chosen };
            if (noDefault) context = new ManagedContext(path, before, after, pdb, p => files.TryGetValue(p, out var t) ? t : null) { DefaultTablespace = () => null };
            return type.Plan(context);
        }
        void Show(ManagedPlan p, string title)
        {
            Console.WriteLine($"---- {title}: {p.Action} canApply={p.CanApply} nothing={p.NothingToDo}");
            foreach (var x in p.Problems) Console.WriteLine("  problem: " + x);
            foreach (var x in p.Warnings) Console.WriteLine("  warning: " + x);
            foreach (var x in p.Operations) Console.WriteLine("  op: " + x);
            if (p.AfterApply != null) Console.WriteLine("  after: " + p.AfterApply);
        }
        void Dump(string file, string? program) => File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, file), program ?? "");

        string table = "record: ZZ_TB_NEW\ntype: table\ndescription: tablespace test\nfields:\n- name: OPRID\n  key: true\n- name: DESCR\n";
        var c1 = Plan("records/ZZ_TB_NEW/record.yaml", null, table);
        Show(c1, "create, no key: default");
        Check(c1.CanApply && c1.Operations.Any(o => o.Contains("Tablespace: PTAPP (PSFSDMO)") && o.Contains("review window")),
            "create without tablespace: the plan shows the default it uses (PTAPP, from the review window)");
        Check(c1.Program!.Contains("ArSpace(&r, \"PTAPP\", \"PSFSDMO\");") && c1.Program.Contains("ArSpaceIs(\"ZZ_TB_NEW\", \"PTAPP\")"),
            "create: ArSpace (generic Spct row) before the save, ArSpaceIs read-back after");
        Check(c1.UsesDefaultTablespace, "create without the key: UsesDefaultTablespace (the review window shows its dropdown)");
        Dump("tb-create-default.pcode", c1.Program);
        int spaceAt = c1.Program.IndexOf("ArSpace(&r"), saveAt = c1.Program.IndexOf("SaveNewDefn()");
        Check(spaceAt > 0 && spaceAt < saveAt, "create: the Spct row is set before SaveNewDefn");

        var c2 = Plan("records/ZZ_TB_NEW/record.yaml", null, table, chosen: ("GLAPP", "PSFSDMOG"));
        Check(c2.CanApply && c2.Operations.Any(o => o.Contains("Tablespace: GLAPP (PSFSDMOG)")) && c2.Program!.Contains("ArSpace(&r, \"GLAPP\", \"PSFSDMOG\");"),
            "create: the review window's choice is used");

        var c3 = Plan("records/ZZ_TB_NEW/record.yaml", null, table + "tablespace: FSAPP\n", chosen: ("GLAPP", "PSFSDMOG"));
        Show(c3, "create, explicit");
        Check(c3.CanApply && c3.Operations.Any(o => o.Contains("Tablespace: FSAPP (PSFSDMOF)") && !o.Contains("review window")) &&
              c3.Program!.Contains("ArSpace(&r, \"FSAPP\", \"PSFSDMOF\");") && !c3.UsesDefaultTablespace,
            "create with tablespace: that one (DBNAME from PSTBLSPCCAT), not the default");
        var lower = Plan("records/ZZ_TB_NEW/record.yaml", null, table + "tablespace: fsapp\n");
        Check(!lower.CanApply && lower.Problems.Any(p => p.StartsWith("record.yaml:") && p.Contains("tablespace")),
            "fix 5: a lower-case tablespace fails the schema (names are upper case, like PSTBLSPCCAT's)");
        Dump("tb-create-explicit.pcode", c3.Program);

        var c4 = Plan("records/ZZ_TB_NEW/record.yaml", null, table + "tablespace: PTAP\n");
        Show(c4, "create, unknown");
        Check(!c4.CanApply && c4.Problems.Any(p => p.Contains("PTAP") && p.Contains("PSTBLSPCCAT") && p.Contains("PTAPP")), "unknown tablespace: a problem naming close matches");

        var c5 = Plan("records/ZZ_TB_NEW/record.yaml", null, table, noDefault: true);
        Show(c5, "create, no default");
        Check(!c5.CanApply && c5.Problems.Any(p => p.Contains("PSTBLSPCCAT lists no tablespaces") && p.Contains("give tablespace: in record.yaml") && p.Contains("ask the DBA")),
            "part B 4: no key and an empty catalog: problem 'PSTBLSPCCAT lists no tablespaces; give tablespace: in record.yaml or ask the DBA'");

        var c6 = Plan("records/ZZ_TB_V2/record.yaml", null, "record: ZZ_TB_V2\ntype: view\ntablespace: PTAPP\nfields:\n- name: OPRID\n");
        Check(!c6.CanApply && c6.Problems.Any(p => p.StartsWith("tablespace:")), "view with a tablespace: a problem");
        foreach (string t in new[] { "derived", "subrecord" })
        {
            var c = Plan("records/ZZ_TB_D/record.yaml", null, $"record: ZZ_TB_D\ntype: {t}\ntablespace: PTAPP\nfields:\n- name: OPRID\n");
            Check(c.Problems.Any(p => p.StartsWith("tablespace:")), $"{t} with a tablespace: a problem");
        }
        var c7 = Plan("records/ZZ_TB_D/record.yaml", null, "record: ZZ_TB_D\ntype: derived\nfields:\n- name: OPRID\n", noDefault: true);
        Show(c7, "derived no key");
        Check(c7.CanApply && !c7.Program!.Contains("ArSpace(&r, \"") && !c7.Program.Contains("ArSpaceIs(\"") && !c7.Operations.Any(o => o.Contains("Tablespace")) && !c7.UsesDefaultTablespace,
            "derived record without the key: no tablespace (and no default needed)");
        var c8 = Plan("records/ZZ_TB_V2/record.yaml", null, "record: ZZ_TB_V2\ntype: view\nfields:\n- name: OPRID\n");
        Show(c8, "view no key");
        Check(c8.CanApply && !c8.Program!.Contains("ArSpace(&r, \""), "view without the key: no tablespace row");

        // ---- edits
        string old = "record: ZZ_TB_OLD\ntype: table\ntablespace: PTAPP\nfields:\n- name: OPRID\n  key: true\n  use_edit: 8390657\n";
        var e1 = Plan("records/ZZ_TB_OLD/record.yaml", old, old.Replace("PTAPP", "GLAPP"));
        Show(e1, "edit tablespace");
        Check(e1.CanApply && e1.Operations.Any(o => o.Contains("tablespace: PTAPP -> GLAPP")) && e1.Program!.Contains("ArSpace(&r, \"GLAPP\", \"PSFSDMOG\");") &&
              e1.Program.Contains("UpdateDefn()") && e1.Program.Contains("ArSpaceIs(\"ZZ_TB_OLD\", \"GLAPP\")"),
            "edit: changes the generic row (ArSpace), UpdateDefn, read-back");
        Check(e1.AfterApply != null && e1.AfterApply.Contains("Alter"), "edit: the plan says the table must be rebuilt (Alter)");
        Dump("tb-edit.pcode", e1.Program);
        var e2 = Plan("records/ZZ_TB_OLD/record.yaml", old, old.Replace("tablespace: PTAPP\n", ""));
        Show(e2, "edit removes key");
        Check(e2.NothingToDo && e2.Warnings.Any(w => w.Contains("tablespace") && w.Contains("PTAPP")), "edit: removing the key changes nothing (a warning says it stays PTAPP)");
        var e3 = Plan("records/ZZ_TB_OLD/record.yaml", old, old.Replace("PTAPP", "NOSUCH"));
        Check(!e3.CanApply && e3.Problems.Any(p => p.Contains("NOSUCH")), "edit: unknown tablespace is a problem");
        string noKey = old.Replace("tablespace: PTAPP\n", "");
        var e4 = Plan("records/ZZ_TB_OLD/record.yaml", noKey, old.Replace("PTAPP", "FSAPP"));
        Check(e4.CanApply && e4.Operations.Any(o => o.Contains("tablespace: FSAPP")) && e4.Program!.Contains("ArSpace(&r, \"FSAPP\", \"PSFSDMOF\");"),
            "edit: a record with no row gets one (ArSpace appends)");
        var e5 = Plan("records/ZZ_TB_OLD/record.yaml", old, old.Replace("PTAPP", "ptapp"));
        Check(!e5.CanApply && e5.Problems.Any(p => p.StartsWith("record.yaml:")), "edit: a tablespace in lower case fails the schema (fix 5)");
        string tmp = "record: ZZ_TB_TMP\ntype: temporary_table\ntablespace: PTAPP\nfields:\n- name: OPRID\n  use_edit: 8388608\n";
        var e6 = Plan("records/ZZ_TB_TMP/record.yaml", tmp, tmp.Replace("PTAPP", "PTTBL"));
        Check(e6.CanApply && e6.Program!.Contains("ArSpace(&r, \"PTTBL\", \"PSFSDMO\");"), "edit: a temporary table's tablespace changes too");
        string vw = "record: ZZ_TB_VW\ntype: view\nfields:\n- name: OPRID\n  use_edit: 8388608\n";
        var e7 = Plan("records/ZZ_TB_VW/record.yaml", vw, vw.Replace("type: view\n", "type: view\ntablespace: PTAPP\n"));
        Check(!e7.CanApply && e7.Problems.Any(p => p.StartsWith("tablespace:")), "edit: a view given a tablespace is a problem");
        var e8 = Plan("records/ZZ_TB_OLD/record.yaml", old, old.Replace("PTAPP", "GLAPP") + "- name: DESCR\n");
        Check(e8.CanApply && e8.Program!.Contains("ArSpace(&r, \"") && e8.Program.Contains("Append_Rft("), "edit: tablespace with a field added, one program");
        Dump("tb-edit-field.pcode", e8.Program);

        // ---- fix 2: leaving the key out keeps the stored one: the read-back filling it back in is the agent's version saved
        const string recPath = "records/ZZ_TB_OLD/record.yaml";
        string kept = "record: ZZ_TB_OLD\ntype: table\ntablespace: PTAPP\nfields:\n- name: OPRID\n";
        string leftOut = "record: ZZ_TB_OLD\ntype: table\nfields:\n- name: OPRID\n";
        var filled = AppRefiner.CodeAssist.YamlDefaults.FilledIn(leftOut, kept, kept, recPath);
        Check(filled != null && filled.SequenceEqual(new[] { "tablespace" }), "fix 2: tablespace left out, read back as the baseline had it: filled in");
        Check(AppRefiner.CodeAssist.YamlDefaults.FilledIn(leftOut, kept.Replace("PTAPP", "GLAPP"), kept, recPath) == null,
            "fix 2: read back with another tablespace than the baseline's: a difference");
        Check(AppRefiner.CodeAssist.YamlDefaults.FilledIn(leftOut, kept, kept, "pages/P/page.yaml") == null, "fix 2: only record.yaml");
        string withDescr = "record: ZZ_TB_OLD\ntype: table\ndescription: D\nfields:\n- name: OPRID\n";
        Check(AppRefiner.CodeAssist.YamlDefaults.FilledIn(leftOut, withDescr, withDescr, recPath) == null, "fix 2: other removed keys still differ");
        string nested = "record: ZZ_TB_OLD\ntype: table\nfields:\n- name: OPRID\n  tablespace: PTAPP\n";
        Check(AppRefiner.CodeAssist.YamlDefaults.FilledIn(leftOut, nested, nested, recPath) == null, "fix 2: only the top-level key");

        // ---- fix 6: no database name: nothing remembered
        Check(RecordTablespaces.Remember(s3, "", "GLAPP") == s3 && RecordTablespaces.Remember(s3, "  ", "GLAPP") == s3 && RecordTablespaces.Remembered(s3, "") == null,
            "fix 6: a blank database name isn't remembered");

        // ---- part B 8: a platform-specific row is what the build uses on that platform
        string plat = old.Replace("ZZ_TB_OLD", "ZZ_TB_P");
        var e9 = Plan("records/ZZ_TB_P/record.yaml", plat, plat.Replace("PTAPP", "GLAPP"));
        Show(e9, "edit with a platform row");
        Check(e9.CanApply && e9.Warnings.Any(w => w.Contains("DBTYPE 2") && w.Contains("PTTBL") && w.Contains("platform")),
            "part B 8: a record with a platform-specific row (DBTYPE 2): a warning that the build on that platform uses it");
        Check(!e1.Warnings.Any(w => w.Contains("platform")), "part B 8: no platform rows, no warning");
        Check(!Plan("records/ZZ_TB_P/record.yaml", plat, plat.Replace("PTAPP", "PTAPP") + "- name: DESCR\n").Warnings.Any(w => w.Contains("platform")),
            "part B 8: only when the tablespace changes");

        // ---- find_definitions' tablespace kind
        var found = TablespaceSearch.Find(catalog, "PT", 10, out bool truncated);
        Check(found.Select(f => f.Name).SequenceEqual(new[] { "PTAPP", "PTTBL" }) && !truncated, "find tablespace: name prefix");
        var any = TablespaceSearch.Find(catalog, "%APP", 2, out truncated);
        Check(any.Count == 2 && truncated, "find tablespace: % wildcard, limit and truncated");
        Check(TablespaceSearch.Find(catalog, "", 10, out _).Count == 0, "find tablespace: blank name finds nothing (no descriptions)");
        Check(TablespaceSearch.Kind == "tablespace", "find tablespace: kind key");

        // ---- stale message: a newly synced tablespace: key
        string syncedOld = "record: ZZ_TB_OLD\ntype: table\nfields:\n- name: OPRID\n";
        string syncedNow = "record: ZZ_TB_OLD\ntype: table\ntablespace: PTAPP\nfields:\n- name: OPRID\n";
        string stale = ManagedApplier.StaleText("Record ZZ_TB_OLD", syncedOld, syncedNow);
        Check(stale.Contains("tablespace:") && stale.Contains("sync now writes"), "stale: only a new tablespace: key names a sync format difference");
        string pageOld = "page: P\ncontrols:\n- type: push_button\n";
        string pageStale = ManagedApplier.StaleText("Page P", pageOld, "page: P\ncontrols:\n- type: push_button\n  style: hyperlink\n");
        Check(pageStale.Contains("(style:)") && !pageStale.Contains("tablespace"), "stale: page style: message unchanged");
        string real = ManagedApplier.StaleText("Record ZZ_TB_OLD", syncedOld, syncedNow.Replace("type: table", "type: view"));
        Check(!real.Contains("sync now writes"), "stale: a real difference keeps the plain message");

        if (Environment.GetEnvironmentVariable("TB_LIVE_DIR") is { } liveDir) Live(liveDir);
        return fails;
    }

    /// <summary>Programs for the live run on EP92U058 (its real PSTBLSPCCAT values), written to <paramref name="dir"/>.</summary>
    static void Live(string dir)
    {
        var live = new List<(string Name, string DbName)> { ("FSAPP", "PSFSDMOR"), ("GLAPP", "PSFSDMOK"), ("PTAPP", "PSFSDMO"), ("PTTBL", "PSFSDMO") };
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSRECDEFN"] = new(),
            ["PSDBFIELD"] = new() { R("FIELDNAME", "OPRID"), R("FIELDNAME", "DESCR") },
        };
        var db = TsDb.Create(null, Array.Empty<(string, string)>(), live, tables);
        var type = new RecordDefinitionChanges();
        string Gen(string file, string name, string? before, string? after)
        {
            var plan = type.Plan(new ManagedContext($"records/{name}/record.yaml", before, after, db, _ => null));
            Console.WriteLine($"LIVE {file}: {plan.Action} {plan.Display}: {string.Join(" | ", plan.Operations)} problems={string.Join("; ", plan.Problems)}");
            if (!plan.CanApply) throw new Exception(file + ": " + string.Join("; ", plan.Problems));
            File.WriteAllText(System.IO.Path.Combine(dir, file), plan.Program);
            return plan.Program!;
        }
        string Rec(string name, string? space) =>
            $"record: {name}\ntype: table\ndescription: tablespace live test\n{(space == null ? "" : $"tablespace: {space}\n")}" +
            "fields:\n- name: OPRID\n  key: true\n  use_edit: 8390657\n- name: DESCR\n  use_edit: 8388608\n";
        Gen("tb1-create-a-default.pcode", "ZZ_TB_A", null, Rec("ZZ_TB_A", null));
        Gen("tb2-create-b-glapp.pcode", "ZZ_TB_B", null, Rec("ZZ_TB_B", "GLAPP"));
        // An older AppRefiner's record (no PSRECTBLSPC row): the create program without its ArSpace line.
        string noRow = Gen("tb4-create-c-norow.pcode", "ZZ_TB_C", null, Rec("ZZ_TB_C", "FSAPP"));
        File.WriteAllText(System.IO.Path.Combine(dir, "tb4-create-c-norow.pcode"),
            string.Join("\n", noRow.Split('\n').Where(l => !l.Contains("ArSpace(&r, \"") && !l.Contains("ArSpaceIs(\"ZZ_TB_C\""))));
        tables["PSRECDEFN"].AddRange(new[] { R("RECNAME", "ZZ_TB_A", "RECTYPE", "0"), R("RECNAME", "ZZ_TB_B", "RECTYPE", "0"), R("RECNAME", "ZZ_TB_C", "RECTYPE", "0") });
        Gen("tb3-edit-a-pttbl.pcode", "ZZ_TB_A", Rec("ZZ_TB_A", "PTAPP"), Rec("ZZ_TB_A", "PTTBL"));
        Gen("tb5-edit-c-append-fsapp.pcode", "ZZ_TB_C", Rec("ZZ_TB_C", null), Rec("ZZ_TB_C", "FSAPP"));
        foreach (string n in new[] { "A", "B", "C" })
            Gen($"tb9-delete-{n.ToLowerInvariant()}.pcode", "ZZ_TB_" + n, Rec("ZZ_TB_" + n, null), null);
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}

/// <summary>A data manager with a record definition, its PSRECTBLSPC rows, the tablespace catalog and other tables (QueryRecordRows).</summary>
public class TsDb : DispatchProxy
{
    public RecordDefinition? Record;
    public (string DbType, string Space)[] Rows = Array.Empty<(string, string)>();
    public List<(string Name, string DbName)> Catalog = new();
    public Dictionary<string, List<Dictionary<string, string>>> Tables = new();

    public static IDataManager Create(RecordDefinition? record, (string DbType, string Space)[] rows, List<(string Name, string DbName)> catalog,
        Dictionary<string, List<Dictionary<string, string>>>? tables = null)
    {
        var dm = DispatchProxy.Create<IDataManager, TsDb>();
        var me = (TsDb)(object)dm;
        me.Record = record;
        me.Rows = rows;
        me.Catalog = catalog;
        me.Tables = tables ?? new();
        return dm;
    }

    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
        switch (m!.Name)
        {
            case "GetRecordDefinition": return Record;
            case "GetTablespaces": return Catalog.ToList();
            case "GetSqlDefinitionVariants": return new List<SqlDefinitionVariant>();
            case "get_IsConnected": return true;
            case "QueryRecordRows":
            {
                string table = (string)a![0]!;
                var cols = (IReadOnlyList<string>)a[2]!;
                var vals = (IReadOnlyList<string>)a[3]!;
                var dt = new DataTable();
                if (table == "PSRECTBLSPC" && !Tables.ContainsKey(table))
                {
                    foreach (var c in new[] { "DDLSPACENAME", "DBNAME", "RECNAME", "DBTYPE", "TEMPTBLINST" }) dt.Columns.Add(c);
                    foreach (var (dbType, space) in Rows)
                        dt.Rows.Add(space, space.Length == 0 ? "" : "PSFSDMO", space.Length == 0 ? "" : Record?.RecName ?? "", dbType, space.Length == 0 ? "" : "N");
                    return dt;
                }
                var rows = Tables.TryGetValue(table, out var t) ? t : new();
                foreach (var c in rows.SelectMany(r => r.Keys).Concat(cols).Distinct(StringComparer.OrdinalIgnoreCase)) dt.Columns.Add(c);
                foreach (var r in rows.Where(r => cols.Select((c, i) => r.TryGetValue(c, out var v) && v == vals[i]).All(x => x)))
                {
                    var row = dt.NewRow();
                    foreach (var kv in r) row[kv.Key] = kv.Value;
                    dt.Rows.Add(row);
                }
                return dt;
            }
        }
        return m.ReturnType.IsValueType && m.ReturnType != typeof(void) ? Activator.CreateInstance(m.ReturnType) : null;
    }
}
