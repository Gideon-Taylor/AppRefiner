using System.Data;
using System.Reflection;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;

static class P
{
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    static int Main(string[] args)
    {
        if (args.Length > 1 && args[0] == "wrap") { Wrap.Run(args[1]); return 0; }
        if (args.Length > 0 && args[0] == "live") { Live.Run(); return 0; }
        if (args.Length > 0 && args[0] == "pcdel") { PcDel.Run(); return 0; }
        if (args.Length > 2 && args[0] == "stub") { File.WriteAllText(args[2], ClassStub.Build(File.ReadAllText(args[1])) ?? "NULL"); return 0; }
        if (args.Length > 1 && args[0] == "dumppc") { DumpPc.Run(args[1]); return 0; }
        if (args.Length > 3 && args[0] == "c8") { LivePageEditGen.Run(args[1], args[2], args[3]); return 0; }
        var db = FakeDb.Create(new()
        {
            ["PSRECDEFN"] = new() { R("RECNAME", "ZZ_OLD", "RECTYPE", "0"), R("RECNAME", "ZZ_SBR", "RECTYPE", "3"), R("RECNAME", "ZZ_SBR2", "RECTYPE", "3"),
                                    R("RECNAME", "PSOPRDEFN", "RECTYPE", "0"), R("RECNAME", "ZZ_USED", "RECTYPE", "0") },
            ["PSDBFIELD"] = new() { R("FIELDNAME", "OPRID"), R("FIELDNAME", "DESCR"), R("FIELDNAME", "EFFDT"), R("FIELDNAME", "EFF_STATUS"), R("FIELDNAME", "ZZ_AMT") },
            ["PSDBFLDLABL"] = new() { R("FIELDNAME", "DESCR", "LABEL_ID", "DESCR60") },
            ["PSPNLFIELD"] = new() { R("RECNAME", "ZZ_USED", "FIELDNAME", "OPRID", "PNLNAME", "ZZ_PAGE") },
        });
        var type = new RecordDefinitionChanges();
        var files = new Dictionary<string, string>();
        ManagedPlan Plan(string path, string? before, string? after) =>
            type.Plan(new ManagedContext(path, before, after, db, p => files.TryGetValue(p, out var t) ? t : null));
        void Show(ManagedPlan p, string title)
        {
            Console.WriteLine($"---- {title}: {p.Action} canApply={p.CanApply}");
            foreach (var x in p.Problems) Console.WriteLine("  problem: " + x);
            foreach (var x in p.Waiting) Console.WriteLine("  waiting: " + x.Message);
            foreach (var x in p.Warnings) Console.WriteLine("  warning: " + x);
            foreach (var x in p.Operations) Console.WriteLine("  op: " + x);
            if (p.AfterApply != null) Console.WriteLine("  after: " + p.AfterApply);
        }

        // 1. create table, one field missing
        string create = """
record: ZZ_NEW
type: table
description: New "test" record
fields:
- name: OPRID
  key: true
  search_key: true
- name: zz_new_fld
  required: true
- name: DESCR
  list_box_item: true
  label_id: DESCR60
  prompt_table: PSOPRDEFN
  prompt_table_edit: true
""";
        var p1 = Plan("records/ZZ_NEW/record.yaml", null, create);
        Show(p1, "create with missing field");
        Check(p1.Waiting.Count == 1 && p1.Problems.Count == 0 && !p1.CanApply, "missing field waits");

        var p2 = Plan("records/ZZ_NEW/record.yaml", null, create.Replace("- name: zz_new_fld\n  required: true\n", "- name: ZZ_AMT\n  default_value: \"0\"\n"));
        Show(p2, "create ok");
        Check(p2.CanApply, "create applies");
        File.WriteAllText(HarnessPaths.Out("create.pcode"), p2.Program);

        // 2. view
        string view = "record: ZZ_VW\ntype: view\nfields:\n- name: OPRID\n  key: true\n";
        var p3 = Plan("records/ZZ_VW/record.yaml", null, view);
        Check(p3.Problems.Any(x => x.Contains("view.sql")), "view without SQL refused");
        files["records/ZZ_VW/view.sql"] = "SELECT OPRID\n  FROM PSOPRDEFN\n WHERE OPRID LIKE 'A%'";
        var p4 = Plan("records/ZZ_VW/record.yaml", null, view);
        Show(p4, "view");
        Check(p4.CanApply && p4.Program!.Contains("ArViewSql("), "view creates SQL");
        Check(p4.ContentFiles.SequenceEqual(new[] { "records/ZZ_VW/view.sql" }) && p3.ContentFiles.SequenceEqual(new[] { "records/ZZ_VW/view.sql" }) && p2.ContentFiles.Count == 0,
            "view: the plan names view.sql as a file whose content it saves (a table names none)");
        File.WriteAllText(HarnessPaths.Out("view.pcode"), p4.Program);

        // 3. update: reorder, remove, add, flags, subrecords
        string before = """
record: ZZ_OLD
type: table
description: Old
fields:
- name: OPRID
  type: char(30)
  key: true
  use_edit: 8390657
- name: ZZ_SBR
  subrecord: true
- name: EFFDT
  type: date
  key: true
  use_edit: 8388673
- name: EFF_STATUS
  type: char(1)
  use_edit: 8388608
- name: DESCR
  type: char(30)
  use_edit: 8388608
indexes:
- id: _
  type: key
  active: true
  keys: [OPRID, EFFDT desc]
- id: A
  type: user
  active: true
  keys: [DESCR]
""";
        string after = """
record: ZZ_OLD
type: table
description: Old, renamed
fields:
- name: DESCR
  type: char(31)
  list_box_item: true
  label_id: DESCR60
  use_edit: 8388608
- name: OPRID
  type: char(30)
  key: true
  search_key: true
  use_edit: 8390657
- name: EFFDT
  type: date
  key: true
  use_edit: 8388673
- name: ZZ_AMT
- name: ZZ_SBR
  subrecord: true
- name: ZZ_SBR2
  subrecord: true
indexes:
- id: _
  type: key
  active: true
  keys: [OPRID]
- id: A
  type: user
  active: true
  keys: [DESCR]
""";
        var p5 = Plan("records/ZZ_OLD/record.yaml", before, after);
        Show(p5, "update");
        Check(p5.CanApply, "update applies");
        File.WriteAllText(HarnessPaths.Out("update.pcode"), p5.Program ?? "");
        Simulate(before, after, p5.Program!);

        var p6 = Plan("records/ZZ_OLD/record.yaml", before, after.Replace("keys: [DESCR]", "keys: [DESCR, OPRID]"));
        Check(p6.Problems.Any(x => x.StartsWith("indexes")), "user index change refused");

        var p7 = Plan("records/ZZ_OLD/record.yaml", before, before.Replace("type: char(1)", "type: char(2)"));
        Show(p7, "type only");
        Check(p7.NothingToDo && p7.Warnings.Count > 0, "field type change is a warning, nothing to do");

        var p8 = Plan("records/ZZ_OLD/record.yaml", before, before.Replace("- name: ZZ_SBR\n  subrecord: true\n", "- name: ZZ_SBR\n"));
        Check(p8.Problems.Any(x => x.Contains("subrecord")), "subrecord flag flip refused");

        var p9 = Plan("records/ZZ_OLD/record.yaml", before, after.Replace("- name: ZZ_SBR2\n  subrecord: true\n", "- name: OPRID\n"));
        Check(p9.Problems.Any(x => x.Contains("twice")), "duplicate refused");

        // 4. delete
        var p10 = Plan("records/ZZ_USED/record.yaml", "record: ZZ_USED\ntype: table\nfields:\n- name: OPRID\n", null);
        Show(p10, "delete used");
        Check(p10.Problems.Any(x => x.Contains("ZZ_PAGE")), "delete of used record refused");
        var p11 = Plan("records/ZZ_OLD/record.yaml", before, null);
        Show(p11, "delete");
        Check(p11.CanApply, "delete applies");
        File.WriteAllText(HarnessPaths.Out("delete.pcode"), p11.Program!);

        var p12 = Plan("records/ZZ_NEWLONGNAME_X1/record.yaml", null, create.Replace("ZZ_NEW\n", "ZZ_NEWLONGNAME_X1\n"));
        Check(p12.Problems.Count > 0, "too-long name refused");
        var p13 = Plan("records/ZZ_N2/record.yaml", null, "record: ZZ_N2\ntype: table\nfields:\n- name: OPRID\n- name: PSOPRDEFN\n  subrecord: true\n");
        Check(p13.Problems.Any(x => x.Contains("not a subrecord")), "non-subrecord include refused");

        fails += FieldTests.Run();
        fails += AppClassTests.Run();
        fails += RestTests.Run();
        fails += PeopleCodeApplyTests.Run();
        fails += PageTests.Run();
        fails += PermissionPagesTests.Run();
        fails += MenuTests.Run();
        fails += CrefTests.Run();
        fails += ComponentTests.Run();
        fails += PageEditTests.Run();
        fails += SqlObjectTests.Run();
        fails += ReBaselineTests.Run();
        fails += GuideTests.Run();
        fails += ContainerWaitTests.Run();
        fails += PageLayoutTests.Run();
        fails += PortalFolderTests.Run();
        fails += E2eFixTests.Run();
        fails += E2eFixBTests.Run();
        fails += IScriptTests.Run();
        fails += TempFileTests.Run();
        fails += TablespaceTests.Run();
        fails += HtmlObjectTests.Run();
        fails += PortalFolderChangesTests.Run();
        fails += CrefReviewTests.Run();
        fails += TranslateValueTests.Run();
        fails += SignatureToolTests.Run();
        fails += DeclaredFunctionWaitTests.Run();
        fails += ComponentToolbarTests.Run();
        fails += CompileArgTests.Run();
        fails += FinalFix2Tests.Run();
        fails += TicketStoreTests.Run();
        fails += SessionLedgerTests.Run();
        fails += SubmitGateTests.Run();
        fails += ReviewPinTests.Run();
        fails += PlanCurrencyTests.Run();
        fails += ConnectorGateTests.Run();
        fails += TreatAsSubmittedTests.Run();
        fails += FailureRoutingTests.Run();
        fails += SessionHistoryTests.Run();
        fails += ReviewNamingTests.Run();
        fails += ReviewHeadlineTests.Run();
        fails += MessageBoxDialogTests.Run();
        fails += ReviewOpenTests.Run();
        fails += ReadAfterWriteTests.Run();
        fails += DefinitionCacheTests.Run();
        fails += SessionLifecycleTests.Run();
        fails += ProgramDeletionTests.Run();
        if (Environment.GetEnvironmentVariable("PD_LIVE_DIR") is { } pddir) { LivePcDelGen.Run(pddir); return 0; }
        if (Environment.GetEnvironmentVariable("CT_LIVE_DIR") is { } ctdir) { LiveToolbarGen.Run(ctdir); return 0; }
        if (Environment.GetEnvironmentVariable("PF_LIVE_DIR") is { } pfdir) { LiveFolderGen.Run(pfdir); return 0; }
        if (Environment.GetEnvironmentVariable("HT_LIVE_DIR") is { } htdir) { LiveHtmlGen.Run(htdir); return 0; }
        if (Environment.GetEnvironmentVariable("SQ_LIVE_DIR") is { } sqdir) LiveSqlGen.Run(sqdir);
        if (Environment.GetEnvironmentVariable("M4_LIVE_DIR") is { } m4dir) LiveMenuGen.Run(m4dir);
        if (Environment.GetEnvironmentVariable("FW_LIVE_DIR") is { } fwdir) { LiveFwGen.Run(fwdir); return 0; }
        if (Environment.GetEnvironmentVariable("LB_LIVE_DIR") is { } lbdir) { LiveLabelGen.Run(lbdir); return 0; }
        if (Environment.GetEnvironmentVariable("C7_LIVE_DIR") is { } c7dir) { LivePageGen.Run(c7dir); return 0; }
        if (Environment.GetEnvironmentVariable("C6F_LIVE_DIR") is { } c6fdir) { LiveComponentFixGen.Run(c6fdir); return 0; }
        if (Environment.GetEnvironmentVariable("C6_LIVE_DIR") is { } c6dir) { LiveComponentGen.Run(c6dir); return 0; }
        if (Environment.GetEnvironmentVariable("RD_LIVE_DIR") is { } rddir) { LiveRdGen.Run(rddir); return 0; }
        if (Environment.GetEnvironmentVariable("IS_LIVE_DIR") is { } isdir) { LiveIScriptGen.Run(isdir); return 0; }
        if (Environment.GetEnvironmentVariable("XL_LIVE_DIR") is { } xldir) { LiveXlatGen.Run(xldir); return 0; }
        if (Environment.GetEnvironmentVariable("C5_LIVE_DIR") is { } c5dir) { LiveCrefGen.Run(c5dir); return 0; }
        if (Environment.GetEnvironmentVariable("DF_LIVE_DIR") is { } dfdir) { LiveDfGen.Run(dfdir); return 0; }
        Console.WriteLine(fails == 0 ? "ALL PASS" : $"{fails} FAILED");
        return fails;
    }

    /// <summary>Runs the row edits in the program on a list, the way Delete_Rft/Append_Rft behave, and compares to the target.</summary>
    static void Simulate(string before, string after, string program)
    {
        List<string> Names(string yaml) => yaml.Split('\n').Where(l => l.StartsWith("- name: ")).Select(l => l[8..].Trim()).ToList();
        var rows = Names(before);
        string? pendingName = null; int pendingAt = -1;
        foreach (var raw in program.Split('\n'))
        {
            var l = raw.Trim();
            var m = System.Text.RegularExpressions.Regex.Match(l, @"^&r\.Delete_Rft\((\d+)\);");
            if (m.Success) { rows.RemoveAt(int.Parse(m.Groups[1].Value) - 1); continue; }
            m = System.Text.RegularExpressions.Regex.Match(l, @"Append_Rft\((\d+)\);");
            if (m.Success && l.StartsWith("&row = &r.")) { pendingAt = int.Parse(m.Groups[1].Value); continue; }
            m = System.Text.RegularExpressions.Regex.Match(l, "^ArSet\\(&row, \"FieldName\", \"([^\"]+)\"\\);");
            if (m.Success && pendingAt >= 0) { rows.Insert(pendingAt, m.Groups[1].Value); pendingAt = -1; }
        }
        var target = Names(after);
        Check(rows.SequenceEqual(target), $"simulated rows {string.Join(",", rows)} == {string.Join(",", target)}");
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}

public class FakeDb : DispatchProxy
{
    public Dictionary<string, List<Dictionary<string, string>>> Tables = new();

    public static IDataManager Create(Dictionary<string, List<Dictionary<string, string>>> tables)
    {
        var dm = DispatchProxy.Create<IDataManager, FakeDb>();
        ((FakeDb)(object)dm).Tables = tables;
        return dm;
    }

    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
        if (m!.Name == "QueryRecordRows")
        {
            string table = (string)a![0]!;
            var cols = (IReadOnlyList<string>)a[2]!;
            var vals = (IReadOnlyList<string>)a[3]!;
            var dt = new DataTable();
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
        if (m.Name == "get_IsConnected") return true;
        // Tablespace catalog (PSTBLSPCCAT): a delivered database's PTAPP, so a new table record has its default.
        if (m.Name == "GetTablespaces") return new List<(string, string)> { ("PTAPP", "PSFSDMO"), ("PTTBL", "PSFSDMO") };
        return m.ReturnType.IsValueType && m.ReturnType != typeof(void) ? Activator.CreateInstance(m.ReturnType) : null;
    }
}
