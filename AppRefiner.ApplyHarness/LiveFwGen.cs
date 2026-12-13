using AppRefiner.CodeAssist.Managed;

// Final DEMO-2: live programs for ALLPAGES page access edits (add, in-place change, Delete_Ait) on a throwaway ZZ_FW_ menu item.
static class LiveFwGen
{
    public static void Run(string dir)
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "USERMAINT", "MARKET", "GBL") },
            ["PSCLASSDEFN"] = new() { R("CLASSID", "ALLPAGES") },
            ["PSMENUDEFN"] = new(),
            ["PSMENUITEM"] = new(),
            ["PSPNLGROUP"] = new()
            {
                R("PNLGRPNAME", "USERMAINT", "MARKET", "GBL", "ITEMNAME", "USER_GENERAL", "PNLNAME", "USER_GENERAL"),
                R("PNLGRPNAME", "USERMAINT", "MARKET", "GBL", "ITEMNAME", "USER_ROLES", "PNLNAME", "USER_ROLES"),
            },
            ["PSAUTHITEM"] = new(), ["PSPRSMDEFN"] = new(), ["PSPCMPROG"] = new(),
        };
        var db = FakeDb.Create(tables);
        void Write(string file, ManagedPlan p)
        {
            Console.WriteLine($"live {file}: canApply={p.CanApply} problems={string.Join(" | ", p.Problems)} waiting={p.Waiting.Count} ops={string.Join(" | ", p.Operations)}");
            File.WriteAllText(Path.Combine(dir, file), p.Program ?? "");
        }
        string menuPath = MenuChanges.PathFor("ZZ_FW_MNU");
        ManagedPlan Menu(string? before, string? after) => new MenuChanges().Plan(new ManagedContext(menuPath, before, after, db, _ => null, _ => false, _ => new List<string>()));
        string menu = "menu: ZZ_FW_MNU\nlabel: FW Menu\nbars:\n- bar: USE\n  label: '&Use'\n  items:\n  - item: ZZ_FW_ITEM\n    label: FW Item\n    component: USERMAINT\n    market: GBL\n";
        Write("fw-1-menu-create.pcode", Menu(null, menu));
        tables["PSMENUDEFN"].Add(R("MENUNAME", "ZZ_FW_MNU"));
        tables["PSMENUITEM"].Add(R("MENUNAME", "ZZ_FW_MNU", "BARNAME", "USE", "ITEMNAME", "ZZ_FW_ITEM", "PNLGRPNAME", "USERMAINT", "MARKET", "GBL", "ITEMNUM", "1"));

        const string PlPath = "permission_lists/ALLPAGES.yaml";
        ManagedPlan Pl(string before, string after) => new PermissionListChanges().Plan(new ManagedContext(PlPath, before, after, db, _ => null, _ => false, _ => new List<string>()));
        const string Head = "permission_list: ALLPAGES\ndescription: ALLPAGES\ntimeout_minutes: 0\npages:\n";
        string Row(string page, bool displayOnly, int actions, params string[] names) =>
            $"- menu: ZZ_FW_MNU\n  bar: USE\n  component: ZZ_FW_ITEM\n  page: {page}\n" + (displayOnly ? "  display_only: true\n" : "") +
            "  actions:\n" + string.Concat(names.Select(n => $"  - {n}\n")) + $"  authorized_actions: {actions}\n";
        string general3 = Row("USER_GENERAL", false, 3, "add", "update_display");
        string roles2 = Row("USER_ROLES", true, 2, "update_display");
        string general6 = Row("USER_GENERAL", true, 6, "update_display", "update_display_all");
        string empty = Head.Replace("pages:\n", "pages: []\n");
        Write("fw-2-pl-add.pcode", Pl(empty, Head + general3 + roles2));
        Write("fw-3-pl-change.pcode", Pl(Head + general3 + roles2, Head + general6 + roles2));
        Write("fw-4-pl-remove-change.pcode", Pl(Head + general6 + roles2, Head + general3));
        Write("fw-5-pl-remove.pcode", Pl(Head + general3, empty));
        Write("fw-6-menu-delete.pcode", Menu(menu, null));
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
