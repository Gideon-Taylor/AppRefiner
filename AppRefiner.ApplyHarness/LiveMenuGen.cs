using AppRefiner.CodeAssist.Managed;

// Writes the live test programs for a ZZ_M4_ menu (run by hand through pcrun-auto against EP92U058).
static class LiveMenuGen
{
    public static void Run(string dir)
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "USERMAINT", "MARKET", "GBL"), R("PNLGRPNAME", "ROLEMAINT", "MARKET", "GBL") },
            ["PSRECDEFN"] = new() { R("RECNAME", "PSOPRDEFN_SRCH") },
        };
        var db = FakeDb.Create(tables);
        var type = new MenuChanges();
        string path = MenuChanges.PathFor("ZZ_M4_MENU");
        ManagedPlan Plan(string? before, string? after) => type.Plan(new ManagedContext(path, before, after, db, _ => null, _ => false, _ => new List<string>()));
        string v1 = "menu: ZZ_M4_MENU\nlabel: M4 Menu\ndescription: M4 test menu\nlong_description: First long\ngroup: M4\nbars:\n" +
                    "- bar: USE\n  label: '&Use'\n  items:\n  - item: ZZ_M4_A\n    label: M4 A\n    component: USERMAINT\n    market: GBL\n" +
                    "- bar: INQUIRE\n  label: '&Inquire'\n  items:\n  - item: ZZ_M4_B\n    label: M4 B\n    component: ROLEMAINT\n    market: GBL\n";
        void Write(string file, ManagedPlan p)
        {
            Console.WriteLine($"live {file}: canApply={p.CanApply} problems={string.Join(" | ", p.Problems)}");
            File.WriteAllText(System.IO.Path.Combine(dir, file), p.Program ?? "");
        }
        tables["PSMENUDEFN"] = new();
        Write("live1-create.pcode", Plan(null, v1));
        tables["PSMENUDEFN"] = new() { R("MENUNAME", "ZZ_M4_MENU") };
        // synced shape after create: installed true, orders 9999
        string s1 = v1.Replace("group: M4\n", "group: M4\ntype: standard\ngroup_order: 9999\nmenu_order: 9999\ninstalled: true\n");
        string v2 = s1.Replace("    component: USERMAINT\n    market: GBL\n", "    component: USERMAINT\n    market: GBL\n  - item: ZZ_M4_C\n    label: M4 C\n    component: USERMAINT\n");
        Write("live2-add.pcode", Plan(s1, v2));
        string v3 = v2.Replace("label: M4 B", "label: M4 B relabelled").Replace("label: '&Inquire'", "label: '&Inq'")
                      .Replace("    component: ROLEMAINT\n", "    component: USERMAINT\n    search_record: PSOPRDEFN_SRCH\n")
                      .Replace("installed: true\n", "installed: false\nmenu_separator: true\n").Replace("long_description: First long\n", "long_description: Second long\n")
                      .Replace("group: M4\n", "");
        Write("live3-edit.pcode", Plan(v2, v3));
        string v4 = v3.Replace("  - item: ZZ_M4_A\n    label: M4 A\n    component: USERMAINT\n    market: GBL\n", "");
        Write("live4-remove.pcode", Plan(v3, v4));
        // clearing values: search record and item label back to blank-free states, description cleared
        string v5 = v4.Replace("    search_record: PSOPRDEFN_SRCH\n", "").Replace("description: M4 test menu\n", "");
        Write("live5-clear.pcode", Plan(v4, v5));
        Write("live6-delete.pcode", Plan(v5, null));
        // Gap menu (built by hand: USE A..D, INQUIRE E numbered 1..5, then B and C deleted, so stored A1 D4 E5).
        string gpath = MenuChanges.PathFor("ZZ_M4_GAP");
        ManagedPlan GPlan(string before, string after) => type.Plan(new ManagedContext(gpath, before, after, db, _ => null, _ => false, _ => new List<string>()));
        string Item(string i, string c, string label) => $"  - item: {i}\n    label: {label}\n    type: component\n    component: {c}\n    market: GBL\n";
        string g0 = "menu: ZZ_M4_GAP\nlabel: M4 Gap\ntype: standard\ngroup_order: 9999\nmenu_order: 9999\ninstalled: true\nbars:\n" +
                    "- bar: USE\n  label: '&Use'\n  items:\n" + Item("ZZ_M4_A", "USERMAINT", "Probe ZZ_M4_A") + Item("ZZ_M4_D", "USERMAINT", "Probe ZZ_M4_D") +
                    "- bar: INQUIRE\n  label: '&Inquire'\n  items:\n" + Item("ZZ_M4_E", "ROLEMAINT", "Probe ZZ_M4_E");
        tables["PSMENUDEFN"] = new() { R("MENUNAME", "ZZ_M4_GAP") };
        void Stored(params (string Bar, string Item, int Num)[] rows) =>
            tables["PSMENUITEM"] = rows.Select(r => R("MENUNAME", "ZZ_M4_GAP", "BARNAME", r.Bar, "ITEMNAME", r.Item, "ITEMNUM", r.Num.ToString())).ToList();
        Stored(("USE", "ZZ_M4_A", 1), ("USE", "ZZ_M4_D", 4), ("INQUIRE", "ZZ_M4_E", 5));
        string g1 = g0.Replace("label: Probe ZZ_M4_E", "label: E relabelled");
        var p1 = GPlan(g0, g1);
        Console.WriteLine("gap1 ops: " + string.Join(" | ", p1.Operations));
        Write("gap1-relabel.pcode", p1);
        Stored(("USE", "ZZ_M4_A", 1), ("USE", "ZZ_M4_D", 2), ("INQUIRE", "ZZ_M4_E", 3));
        string g2 = g1.Replace("- bar: INQUIRE", Item("ZZ_M4_F", "USERMAINT", "Gap F") + "- bar: INQUIRE");
        var p2 = GPlan(g1, g2);
        Console.WriteLine("gap2 ops: " + string.Join(" | ", p2.Operations));
        Write("gap2-add.pcode", p2);
        Stored(("USE", "ZZ_M4_A", 1), ("USE", "ZZ_M4_D", 2), ("USE", "ZZ_M4_F", 3), ("INQUIRE", "ZZ_M4_E", 4));
        string g3 = g2 + Item("ZZ_M4_G", "ROLEMAINT", "Gap G");
        var p3 = GPlan(g2, g3);
        Console.WriteLine("gap3 ops: " + string.Join(" | ", p3.Operations));
        Write("gap3-add.pcode", p3);
    }


    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
