using AppRefiner.CodeAssist.Managed;

// Review-fix live programs for ZZ_C6_GAP.GBL (page order with gaps, long description clear, message zeroing,
// delete with component PeopleCode). Run by hand through pcrun-auto against EP92U058.
static class LiveComponentFixGen
{
    public static void Run(string dir)
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPNLDEFN"] = new() { R("PNLNAME", "ZZ_D2_PG"), R("PNLNAME", "PROJECT_00_WRK"), R("PNLNAME", "PROJ_ACT_00_WRK"), R("PNLNAME", "GM_PRJ_ACT_FA_WRK"),
                                    R("PNLNAME", "PROJECT_QUALITY_01"), R("PNLNAME", "PC_CHC_INPUT") },
            ["PSRECDEFN"] = new() { R("RECNAME", "INSTALLATION") },
            ["PSPNLGRPDEFN"] = new(),
            ["PSPNLGROUP"] = new(),
            ["PSMENUITEM"] = new(),
            ["PSPCMPROG"] = new(),
        };
        var db = FakeDb.Create(tables);
        var type = new ComponentChanges();
        string path = ComponentChanges.PathFor("ZZ_C6_GAP", "GBL");
        ManagedPlan Plan(string? before, string? after) => type.Plan(new ManagedContext(path, before, after, db, _ => null, _ => false, _ => new List<string>()));
        void Write(string file, ManagedPlan p)
        {
            Console.WriteLine($"live {file}: canApply={p.CanApply} problems={string.Join(" | ", p.Problems)} ops={string.Join(" | ", p.Operations)}");
            File.WriteAllText(System.IO.Path.Combine(dir, file), p.Program ?? "");
        }
        void Rows(params (string Page, int Num)[] rows) =>
            tables["PSPNLGROUP"] = rows.Select(r => R("PNLGRPNAME", "ZZ_C6_GAP", "MARKET", "GBL", "PNLNAME", r.Page, "ITEMNAME", r.Page, "SUBITEMNUM", r.Num.ToString())).ToList();
        string P(string page) => $"- page: {page}\n  label: L {page[..Math.Min(page.Length, 20)]}\n";

        string head = "component: ZZ_C6_GAP\nmarket: GBL\ndescription: C6 gap\nlong_description: Gap long\nsearch_record: INSTALLATION\nactions:\n- add\n- update_display\n" +
                      "search_messages:\n  add_link:\n    message_set: 124\n    message_number: 62\n";
        string v1 = head + "pages:\n" + P("ZZ_D2_PG") + P("PROJECT_00_WRK") + P("PROJ_ACT_00_WRK") + P("GM_PRJ_ACT_FA_WRK") + P("PROJECT_QUALITY_01");
        Write("c6f-1-create.pcode", Plan(null, v1));
        tables["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "ZZ_C6_GAP", "MARKET", "GBL") };
        Rows(("ZZ_D2_PG", 1), ("PROJECT_00_WRK", 2), ("PROJ_ACT_00_WRK", 3), ("GM_PRJ_ACT_FA_WRK", 4), ("PROJECT_QUALITY_01", 5));
        string v2 = head + "pages:\n" + P("ZZ_D2_PG") + P("GM_PRJ_ACT_FA_WRK") + P("PROJECT_QUALITY_01");
        Write("c6f-2-remove2.pcode", Plan(v1, v2));
        Rows(("ZZ_D2_PG", 1), ("GM_PRJ_ACT_FA_WRK", 4), ("PROJECT_QUALITY_01", 5));
        string v3 = v2 + P("PC_CHC_INPUT");
        Write("c6f-3-append.pcode", Plan(v2, v3));
        Rows(("ZZ_D2_PG", 1), ("GM_PRJ_ACT_FA_WRK", 2), ("PROJECT_QUALITY_01", 3), ("PC_CHC_INPUT", 4));
        string v4 = head + "pages:\n" + P("ZZ_D2_PG") + P("PROJECT_QUALITY_01") + P("PC_CHC_INPUT");
        Write("c6f-4-remove1.pcode", Plan(v3, v4));
        Rows(("ZZ_D2_PG", 1), ("PROJECT_QUALITY_01", 3), ("PC_CHC_INPUT", 4));
        string v5 = v4.Replace("label: L PC_CHC_INPUT", "label: Last relabelled").Replace("long_description: Gap long\n", "")
                      .Replace("search_messages:\n  add_link:\n    message_set: 124\n    message_number: 62\n", "");
        Write("c6f-5-relabel-last.pcode", Plan(v4, v5));
        Rows(("ZZ_D2_PG", 1), ("PROJECT_QUALITY_01", 2), ("PC_CHC_INPUT", 3));
        tables["PSPCMPROG"] = new()
        {
            R("OBJECTID1", "10", "OBJECTVALUE1", "ZZ_C6_GAP", "OBJECTID2", "39", "OBJECTVALUE2", "GBL", "OBJECTID3", "12", "OBJECTVALUE3", "PostBuild", "OBJECTID4", "0"),
            R("OBJECTID1", "10", "OBJECTVALUE1", "ZZ_C6_GAP", "OBJECTID2", "39", "OBJECTVALUE2", "GBL", "OBJECTID3", "1", "OBJECTVALUE3", "INSTALLATION", "OBJECTID4", "12", "OBJECTVALUE4", "RowInit", "OBJECTID5", "0"),
        };
        Write("c6f-7-delete.pcode", Plan(v5, null));
        // Follow-up: a delete planned against one program while two exist must refuse before deleting anything.
        var both = tables["PSPCMPROG"];
        tables["PSPCMPROG"] = new() { both[0] };
        Rows(("ZZ_D2_PG", 1), ("PROJECT_QUALITY_01", 2), ("PROJECT_00_WRK", 3), ("PROJ_ACT_00_WRK", 4), ("GM_PRJ_ACT_FA_WRK", 5));
        Write("c6r-1-refused.pcode", Plan(v1, null));
        tables["PSPCMPROG"] = both;
        Write("c6r-2-delete.pcode", Plan(v1, null));
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
