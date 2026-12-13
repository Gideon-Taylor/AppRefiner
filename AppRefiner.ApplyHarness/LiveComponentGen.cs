using AppRefiner.CodeAssist.Managed;

// Writes the live test programs for ZZ_C6_CMP.GBL (run by hand through pcrun-auto against EP92U058).
static class LiveComponentGen
{
    public static void Run(string dir)
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPNLDEFN"] = new() { R("PNLNAME", "ZZ_D2_PG"), R("PNLNAME", "PROJECT_00_WRK"), R("PNLNAME", "PROJ_ACT_00_WRK"), R("PNLNAME", "GM_PRJ_ACT_FA_WRK") },
            ["PSRECDEFN"] = new() { R("RECNAME", "INSTALLATION") },
            ["PSPNLGRPDEFN"] = new(),
            ["PSPNLGROUP"] = new(),
            ["PSMENUDEFN"] = new(),
            ["PSMENUITEM"] = new(),
        };
        var db = FakeDb.Create(tables);
        var type = new ComponentChanges();
        string path = ComponentChanges.PathFor("ZZ_C6_CMP", "GBL");
        ManagedPlan Plan(string? before, string? after) => type.Plan(new ManagedContext(path, before, after, db, _ => null, _ => false, _ => new List<string>()));
        void Write(string file, ManagedPlan p)
        {
            Console.WriteLine($"live {file}: canApply={p.CanApply} problems={string.Join(" | ", p.Problems)} ops={string.Join(" | ", p.Operations)}");
            File.WriteAllText(System.IO.Path.Combine(dir, file), p.Program ?? "");
        }
        void Rows(params (string Page, string Item, int Num)[] rows) =>
            tables["PSPNLGROUP"] = rows.Select(r => R("PNLGRPNAME", "ZZ_C6_CMP", "MARKET", "GBL", "PNLNAME", r.Page, "ITEMNAME", r.Item, "SUBITEMNUM", r.Num.ToString())).ToList();

        string head = "component: ZZ_C6_CMP\nmarket: GBL\ndescription: C6 live component\nlong_description: First long\nsearch_record: INSTALLATION\nactions:\n- add\n- update_display\n";
        string p1 = "- page: ZZ_D2_PG\n  label: C6 Main\n";
        string p2 = "- page: PROJECT_00_WRK\n  item_name: ZZ_C6_ITEM2\n  label: C6 Second\n  tab_label: Second\n  hidden: true\n";
        string v1 = head + "pages:\n" + p1 + p2;
        Write("c6-1-create.pcode", Plan(null, v1));

        tables["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "ZZ_C6_CMP", "MARKET", "GBL") };
        Rows(("ZZ_D2_PG", "ZZ_D2_PG", 1), ("PROJECT_00_WRK", "ZZ_C6_ITEM2", 2));
        string synced = head + "default_action_code: 1\nprimary_action_code: 1\ndeferred_processing: true\nallow_action_mode_selection: true\ninclude_navigation: true\n" +
                        "toolbar:\n  show_code: 1\n";
        string s1 = synced + "pages:\n" + p1 + p2;
        string pMid = "- page: PROJ_ACT_00_WRK\n  label: C6 Middle\n";
        string v2 = synced + "pages:\n" + p1 + pMid + p2;
        Write("c6-2-addmid.pcode", Plan(s1, v2));

        Rows(("ZZ_D2_PG", "ZZ_D2_PG", 1), ("PROJ_ACT_00_WRK", "PROJ_ACT_00_WRK", 2), ("PROJECT_00_WRK", "ZZ_C6_ITEM2", 3));
        string p2b = "- page: PROJECT_00_WRK\n  item_name: ZZ_C6_ITEM2\n  label: C6 Second relabelled\n  tab_label: Two\n";
        string v3 = synced + "pages:\n" + p1 + pMid + p2b;
        Write("c6-3-relabel.pcode", Plan(v2, v3));

        string pMidB = "- page: GM_PRJ_ACT_FA_WRK\n  item_name: PROJ_ACT_00_WRK\n  label: C6 Middle\n";
        string v4 = synced + "pages:\n" + p1 + pMidB + p2b;
        Write("c6-4-repoint.pcode", Plan(v3, v4));

        string v5 = synced + "pages:\n" + pMidB + p2b;
        Write("c6-5-remove.pcode", Plan(v4, v5));

        Rows(("GM_PRJ_ACT_FA_WRK", "PROJ_ACT_00_WRK", 2), ("PROJECT_00_WRK", "ZZ_C6_ITEM2", 3));
        string v6 = v5.Replace("description: C6 live component\n", "description: C6 live two\n").Replace("long_description: First long\n", "long_description: Second long\n")
                      .Replace("search_record: INSTALLATION\n", "search_record: INSTALLATION\nadd_search_record: INSTALLATION\n")
                      .Replace("- update_display\n", "- update_display\n- correction\n").Replace("include_navigation: true\n", "force_search: true\ndisable_save: true\n")
                      .Replace("  show_code: 1\n", "  show_code: 1\n  buttons_code: 97267\nsearch_messages:\n  add_link:\n    message_set: 124\n    message_number: 62\n");
        Write("c6-6-header.pcode", Plan(v5, v6));

        // Delete: planning refuses while a menu item opens it; the program's own guard is run live with the item present.
        tables["PSMENUITEM"] = new() { R("MENUNAME", "ZZ_C6_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_C6_CMP", "PNLGRPNAME", "ZZ_C6_CMP", "MARKET", "GBL") };
        var blocked = Plan(v6, null);
        Console.WriteLine("live delete with menu item: problems=" + string.Join(" | ", blocked.Problems));
        tables["PSMENUITEM"] = new();
        Write("c6-9-delete.pcode", Plan(v6, null));

        // The menu for the delete test.
        var menus = new MenuChanges();
        string menuPath = MenuChanges.PathFor("ZZ_C6_MENU");
        tables["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "ZZ_C6_CMP", "MARKET", "GBL") };
        ManagedPlan MPlan(string? before, string? after) => menus.Plan(new ManagedContext(menuPath, before, after, db, _ => null, _ => false, _ => new List<string>()));
        string m1 = "menu: ZZ_C6_MENU\nlabel: C6 Menu\nbars:\n- bar: USE\n  label: '&Use'\n  items:\n  - item: ZZ_C6_CMP\n    label: C6 Component\n    component: ZZ_C6_CMP\n    market: GBL\n";
        Write("c6-7-menu-create.pcode", MPlan(null, m1));
        tables["PSMENUDEFN"] = new() { R("MENUNAME", "ZZ_C6_MENU") };
        tables["PSMENUITEM"] = new() { R("MENUNAME", "ZZ_C6_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_C6_CMP", "PNLGRPNAME", "ZZ_C6_CMP", "MARKET", "GBL", "ITEMNUM", "1") };
        string m1s = m1.Replace("label: C6 Menu\n", "label: C6 Menu\ntype: standard\ngroup_order: 9999\nmenu_order: 9999\ninstalled: true\n");
        tables["PSPNLGRPDEFN"].Add(R("PNLGRPNAME", "USERMAINT", "MARKET", "GBL"));
        string m3 = m1s.Replace("    component: ZZ_C6_CMP\n", "    component: USERMAINT\n").Replace("  - item: ZZ_C6_CMP\n", "  - item: ZZ_C6_USR\n");
        Write("c6-8-menu-remove.pcode", MPlan(m1s, m3));
        tables["PSMENUITEM"] = new() { R("MENUNAME", "ZZ_C6_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_C6_USR", "PNLGRPNAME", "USERMAINT", "MARKET", "GBL", "ITEMNUM", "1") };
        Write("c6-10-menu-delete.pcode", MPlan(m3, null));
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
