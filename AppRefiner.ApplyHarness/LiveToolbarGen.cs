using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync.Handlers;

// Live programs for the component toolbar fix (ZZ_CT_*, EP92U058; run by hand through pcrun-auto).
static class LiveToolbarGen
{
    const string Pg1 = "page: ZZ_CT_PG1\ndescription: CT page one\ncontrols:\n- static_text: CT first page\n- edit_box: PSOPRDEFN.OPRID\n  display_only: true\n- edit_box: PSOPRDEFN.OPRDEFNDESC\n";
    const string Pg2 = "page: ZZ_CT_PG2\ndescription: CT page two\ncontrols:\n- static_text: CT second page\n- edit_box: PSOPRDEFN.EMAILID\n";
    public const string Cmp = "component: ZZ_CT_CMP\nmarket: GBL\ndescription: CT toolbar component\nsearch_record: PSOPRDEFN_SRCH\nactions:\n- update_display\n" +
                              "pages:\n- page: ZZ_CT_PG1\n  label: CT One\n- page: ZZ_CT_PG2\n  label: CT Two\n";
    const string Menu = "menu: ZZ_CT_MENU\nlabel: CT Menu\nbars:\n- bar: USE\n  label: '&Use'\n  items:\n  - item: ZZ_CT_CMP\n    label: CT Component\n    component: ZZ_CT_CMP\n    market: GBL\n";

    public static void Run(string dir)
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPNLDEFN"] = new(),
            ["PSRECDEFN"] = new() { R("RECNAME", "PSOPRDEFN", "RECTYPE", "0"), R("RECNAME", "PSOPRDEFN_SRCH", "RECTYPE", "5") },
            ["PSRECFIELD"] = new()
            {
                R("RECNAME", "PSOPRDEFN", "FIELDNAME", "OPRID", "USEEDIT", "2337"), R("RECNAME", "PSOPRDEFN", "FIELDNAME", "OPRDEFNDESC", "USEEDIT", "0"),
                R("RECNAME", "PSOPRDEFN", "FIELDNAME", "EMAILID", "USEEDIT", "0"),
                R("RECNAME", "PSOPRDEFN_SRCH", "FIELDNAME", "OPRID", "USEEDIT", "2337"), R("RECNAME", "PSOPRDEFN_SRCH", "FIELDNAME", "OPRDEFNDESC", "USEEDIT", "48"),
            },
            ["PSDBFIELD"] = new() { R("FIELDNAME", "OPRID", "LENGTH", "30"), R("FIELDNAME", "OPRDEFNDESC", "LENGTH", "30"), R("FIELDNAME", "EMAILID", "LENGTH", "70") },
            ["PSPNLGROUP"] = new(), ["PSPNLGRPDEFN"] = new(), ["PSPNLFIELD"] = new(), ["PSPCMPROG"] = new(), ["PSCONTDEFN"] = new(),
            ["PSMENUDEFN"] = new(), ["PSMENUITEM"] = new(), ["PSAUTHITEM"] = new(), ["PSPRSMDEFN"] = new(), ["PSBCDEFN"] = new(),
        };
        var db = FakeDb.Create(tables);
        void Write(string file, IManagedDefinition type, string path, string? before, string? after)
        {
            var p = type.Plan(new ManagedContext(path, before, after, db, _ => null, _ => false, _ => new List<string>()));
            Console.WriteLine($"live {file}: canApply={p.CanApply} problems={string.Join(" | ", p.Problems)} warnings={string.Join(" | ", p.Warnings)}");
            foreach (var o in p.Operations) Console.WriteLine("   op: " + o);
            File.WriteAllText(Path.Combine(dir, file + ".pcode"), p.Program ?? "");
            File.WriteAllText(Path.Combine(dir, file + "-run.pcode"), (p.Program ?? "") + Tail(dir, file));
        }
        var pages = new PageChanges();
        Write("ct-1-pg1", pages, PageSyncHandler.PathFor("ZZ_CT_PG1"), null, Pg1);
        Write("ct-2-pg2", pages, PageSyncHandler.PathFor("ZZ_CT_PG2"), null, Pg2);
        tables["PSPNLDEFN"] = new() { R("PNLNAME", "ZZ_CT_PG1", "PNLTYPE", "0"), R("PNLNAME", "ZZ_CT_PG2", "PNLTYPE", "0") };
        var comps = new ComponentChanges();
        string cmpPath = ComponentChanges.PathFor("ZZ_CT_CMP", "GBL");
        if (Environment.GetEnvironmentVariable("CT_KEEP") != null)
        {
            // Review fix check: unknown bits (TBARBTNS 0x400, PNLNAVFLAGS 8) set on create, left out by the update: they must survive.
            string keepNew = Cmp + "toolbar:\n  other_buttons_code: 1024\nmulti_page_navigation:\n  folder_tabs: true\n  other_code: 8\n";
            Write("ck-3-cmp", comps, cmpPath, null, keepNew);
            tables["PSPNLGROUP"] = new()
            {
                R("PNLGRPNAME", "ZZ_CT_CMP", "MARKET", "GBL", "PNLNAME", "ZZ_CT_PG1", "ITEMNAME", "ZZ_CT_PG1", "SUBITEMNUM", "1"),
                R("PNLGRPNAME", "ZZ_CT_CMP", "MARKET", "GBL", "PNLNAME", "ZZ_CT_PG2", "ITEMNAME", "ZZ_CT_PG2", "SUBITEMNUM", "2"),
            };
            tables["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "ZZ_CT_CMP", "MARKET", "GBL", "TBARBTNS", "102147", "SHOWTBAR", "1", "PNLNAVFLAGS", "9", "DEFERPROC", "1") };
            string keepSynced = Cmp.Replace("actions:\n- update_display\n", "actions:\n- update_display\ndefault_action_code: 1\nprimary_action_code: 1\nprocessing_mode: deferred\n" +
                "toolbar:\n  show: true\n  buttons:\n  - save\n  - cancel\n  - refresh\n  - notify\n  - return_to_list\n  - next_in_list\n  - previous_in_list\n  other_buttons_code: 1024\n" +
                "pagebar:\n  show: true\n  links:\n  - help\n  - copy_url\n  - new_window\n  - customize_page\n" +
                "multi_page_navigation:\n  folder_tabs: true\n  hyperlinks: false\n  other_code: 8\n");
            string keepEdit = keepSynced.Replace("  - refresh\n", "").Replace("  other_buttons_code: 1024\n", "").Replace("  other_code: 8\n", "");
            Write("ck-5-cmp-upd", comps, cmpPath, keepSynced, keepEdit);
            Write("ck-9-cmp-del", comps, cmpPath, keepSynced, null);
            tables["PSPNLGRPDEFN"] = new();
            tables["PSPNLGROUP"] = new();
            Write("ck-10-pg1-del", pages, PageSyncHandler.PathFor("ZZ_CT_PG1"), Pg1, null);
            Write("ck-11-pg2-del", pages, PageSyncHandler.PathFor("ZZ_CT_PG2"), Pg2, null);
            return;
        }
        Write("ct-3-cmp", comps, cmpPath, null, Cmp);
        tables["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "ZZ_CT_CMP", "MARKET", "GBL") };
        Write("ct-4-menu", new MenuChanges(), MenuChanges.PathFor("ZZ_CT_MENU"), null, Menu);

        // Update, from the file sync writes for what ct-3 stores (defaults: 101123 / 1 / 1 / deferred).
        tables["PSPNLGROUP"] = new()
        {
            R("PNLGRPNAME", "ZZ_CT_CMP", "MARKET", "GBL", "PNLNAME", "ZZ_CT_PG1", "ITEMNAME", "ZZ_CT_PG1", "SUBITEMNUM", "1"),
            R("PNLGRPNAME", "ZZ_CT_CMP", "MARKET", "GBL", "PNLNAME", "ZZ_CT_PG2", "ITEMNAME", "ZZ_CT_PG2", "SUBITEMNUM", "2"),
        };
        tables["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "ZZ_CT_CMP", "MARKET", "GBL", "TBARBTNS", "101123", "SHOWTBAR", "1", "PNLNAVFLAGS", "1", "DEFERPROC", "1") };
        string synced = Cmp.Replace("actions:\n- update_display\n", "actions:\n- update_display\ndefault_action_code: 1\nprimary_action_code: 1\nprocessing_mode: deferred\n" +
            "toolbar:\n  show: true\n  buttons:\n  - save\n  - cancel\n  - refresh\n  - notify\n  - return_to_list\n  - next_in_list\n  - previous_in_list\n" +
            "pagebar:\n  show: true\n  links:\n  - help\n  - copy_url\n  - new_window\n  - customize_page\n" +
            "multi_page_navigation:\n  folder_tabs: true\n  hyperlinks: false\n");
        string edited = synced.Replace("processing_mode: deferred", "processing_mode: interactive").Replace("  - refresh\n", "").Replace("  - notify\n", "  - notify\n  - next_page_in_component\n")
            .Replace("  hyperlinks: false\n", "  hyperlinks: true\n").Replace("  - help\n", "");
        Write("ct-5-cmp-upd", comps, cmpPath, synced, edited);
        // Back to the defaults (so the PIA check after it sees the create's settings again).
        tables["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "ZZ_CT_CMP", "MARKET", "GBL", "TBARBTNS", (101123 - 0x800 + 0x4).ToString(), "SHOWTBAR", "5", "PNLNAVFLAGS", "3", "DEFERPROC", "0") };
        Write("ct-6-cmp-back", comps, cmpPath, edited, synced);

        // Deletes: menu (its page access removed by hand first), component, pages.
        tables["PSMENUDEFN"] = new() { R("MENUNAME", "ZZ_CT_MENU") };
        tables["PSMENUITEM"] = new() { R("MENUNAME", "ZZ_CT_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_CT_CMP", "PNLGRPNAME", "ZZ_CT_CMP", "MARKET", "GBL", "ITEMNUM", "1") };
        string menuSynced = Menu.Replace("label: CT Menu\n", "label: CT Menu\ntype: standard\ngroup_order: 9999\nmenu_order: 9999\ninstalled: true\n");
        Write("ct-8-menu-del", new MenuChanges(), MenuChanges.PathFor("ZZ_CT_MENU"), menuSynced, null);
        tables["PSMENUITEM"] = new();
        tables["PSMENUDEFN"] = new();
        Write("ct-9-cmp-del", comps, cmpPath, synced, null);
        tables["PSPNLGRPDEFN"] = new();
        tables["PSPNLGROUP"] = new();
        Write("ct-10-pg1-del", pages, PageSyncHandler.PathFor("ZZ_CT_PG1"), Pg1, null);
        Write("ct-11-pg2-del", pages, PageSyncHandler.PathFor("ZZ_CT_PG2"), Pg2, null);
    }

    static string Tail(string dir, string file)
    {
        string res = Path.Combine(dir, file + ".res").Replace('\\', '/');
        var sb = new System.Text.StringBuilder();
        sb.Append($"\nLocal File &arOut = GetFile(\"{res}\", \"W\", %FilePath_Absolute);\n&arOut.WriteLine(&result);\n");
        sb.Append("Local SQL &arQ;\nLocal string &a1, &a2, &a3, &a4, &a5, &a6, &a7, &a8;\n");
        sb.Append("&arQ = CreateSQL(\"SELECT PNLGRPNAME, TO_CHAR(TBARBTNS), TO_CHAR(SHOWTBAR), TO_CHAR(PNLNAVFLAGS), TO_CHAR(DEFERPROC), TO_CHAR(ACTIONS), SEARCHRECNAME, TO_CHAR(DISABLESAVE) FROM PSPNLGRPDEFN WHERE PNLGRPNAME LIKE 'ZZ_CT%'\");\n");
        sb.Append("While &arQ.Fetch(&a1, &a2, &a3, &a4, &a5, &a6, &a7, &a8)\n   &arOut.WriteLine(\"CMP \" | &a1 | \" TBARBTNS=\" | &a2 | \" SHOWTBAR=\" | &a3 | \" PNLNAVFLAGS=\" | &a4 | \" DEFERPROC=\" | &a5 | \" ACTIONS=\" | &a6 | \" SRCH=\" | &a7 | \" DISABLESAVE=\" | &a8);\nEnd-While;\n&arQ.Close();\n");
        sb.Append("&arQ = CreateSQL(\"SELECT 'PG', PNLNAME, ' ' FROM PSPNLDEFN WHERE PNLNAME LIKE 'ZZ_CT%' UNION ALL SELECT 'GRP', PNLGRPNAME, PNLNAME FROM PSPNLGROUP WHERE PNLGRPNAME LIKE 'ZZ_CT%' UNION ALL SELECT 'MENU', MENUNAME, ' ' FROM PSMENUDEFN WHERE MENUNAME LIKE 'ZZ_CT%' UNION ALL SELECT 'ITEM', MENUNAME, PNLGRPNAME FROM PSMENUITEM WHERE MENUNAME LIKE 'ZZ_CT%' UNION ALL SELECT 'AUTH', CLASSID, MENUNAME FROM PSAUTHITEM WHERE MENUNAME LIKE 'ZZ_CT%' UNION ALL SELECT 'PC', OBJECTVALUE1, OBJECTVALUE2 FROM PSPCMPROG WHERE OBJECTVALUE1 LIKE 'ZZ_CT%'\");\n");
        sb.Append("While &arQ.Fetch(&a1, &a2, &a3)\n   &arOut.WriteLine(\"OBJ \" | &a1 | \" \" | &a2 | \" \" | &a3);\nEnd-While;\n&arQ.Close();\n&arOut.Close();\n");
        return sb.ToString();
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
