using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;

static class PermissionPagesTests
{
    const string Path0 = "permission_lists/ZZ_PL.yaml";
    const string Head = "permission_list: ZZ_PL\ndescription: Demo\ntimeout_minutes: 0\n";
    const string RowA = "- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_COMP\n  page: ZZ_PAGE\n  actions:\n  - add\n  - update_display\n  authorized_actions: 3\n";
    const string RowB = "- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_COMP\n  page: ZZ_PAGE2\n  display_only: true\n  actions:\n  - update_display\n  authorized_actions: 2\n";

    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSCLASSDEFN"] = new() { R("CLASSID", "ZZ_PL") },
            ["PSMENUITEM"] = new()
            {
                R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_COMP", "PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL"),
                R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_OTHER", "PNLGRPNAME", "ZZ_OTHER", "MARKET", "GBL"),
            },
            ["PSPNLGROUP"] = new()
            {
                R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "ITEMNAME", "ZZ_PAGE", "PNLNAME", "ZZ_PAGE"),
                R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "ITEMNAME", "ZZ_PAGE2", "PNLNAME", "ZZ_PAGE2"),
                R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "ITEMNAME", "ZZ_PAGE3", "PNLNAME", "ZZ_PAGE3"),
                R("PNLGRPNAME", "ZZ_NEWC", "MARKET", "GBL", "ITEMNAME", "ZZ_NPAGE", "PNLNAME", "ZZ_NPAGE"),
            },
        };
        var db = FakeDb.Create(tables);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var type = new PermissionListChanges();
        ManagedPlan Plan(string before, string after) =>
            type.Plan(new ManagedContext(Path0, before, after, db, p => files.TryGetValue(p, out var t) ? t : null, p => changed.Contains(p),
                folder => files.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList()));
        void Show(ManagedPlan p, string title)
        {
            Console.WriteLine($"---- {title}: {p.Action} canApply={p.CanApply} nothing={p.NothingToDo}");
            foreach (var x in p.Problems) Console.WriteLine("  problem: " + x);
            foreach (var x in p.Waiting) Console.WriteLine($"  waiting: {x.Message}");
            foreach (var x in p.Warnings) Console.WriteLine("  warning: " + x);
            foreach (var x in p.Operations) Console.WriteLine("  op: " + x);
        }
        string menuPath = SyncPaths.Relative("menus", "ZZ_MENU", "menu.yaml");
        string baseline = Head + "pages:\n" + RowA + RowB;

        // Add one row for an existing menu item, page on the component.
        string rowC = "- menu: zz_menu\n  bar: USE\n  component: ZZ_COMP\n  page: ZZ_PAGE3\n  actions:\n  - add\n  - update_display\n  authorized_actions: 3\n";
        var add = Plan(baseline, baseline + rowC);
        Show(add, "add a row");
        Check(add.CanApply && add.Operations.Count == 1 && add.Operations[0].StartsWith("Give access to page ZZ_MENU.USE.ZZ_COMP.ZZ_PAGE3"),
            "add a row for an existing menu item: one op \"Give access to page ...\"");
        Check(add.Related.Contains(menuPath), "add: Related has the menu file");
        string prog = add.Program ?? "";
        Check(prog.Contains("Append_Ait") && prog.Contains("\"MenuName\"") && prog.Contains("\"PnlItemName\"") && prog.Contains("UpdateDefn"),
            "add: program appends an Ait row and updates");
        File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "perm-pages-add.pcode"), prog);

        // Remove one row and change another, in one program.
        string rowBChanged = RowB.Replace("  display_only: true\n", "").Replace("  - update_display\n  authorized_actions: 2", "  - update_display\n  - correction\n  authorized_actions: 10");
        var edit = Plan(baseline, Head + "pages:\n" + rowBChanged);
        Show(edit, "remove + change");
        Check(edit.CanApply && edit.Operations.Any(o => o.StartsWith("Remove access to page ZZ_MENU.USE.ZZ_COMP.ZZ_PAGE")) &&
              edit.Operations.Any(o => o.StartsWith("Page ZZ_MENU.USE.ZZ_COMP.ZZ_PAGE2")), "remove + change: ops");
        string prog2 = edit.Program ?? "";
        Check(prog2.Contains("Delete_Ait") && prog2.Contains("\"AuthorizedActions\"") && prog2.Contains("\"DisplayOnly\""), "remove + change: program deletes and edits in place");
        File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "perm-pages-edit.pcode"), prog2);

        // Only authorized_actions given (the schema requires it; actions is optional) → used as is.
        string onlyRaw = "- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_COMP\n  page: ZZ_PAGE3\n  authorized_actions: 2\n";
        var oa = Plan(baseline, baseline + onlyRaw);
        Show(oa, "only authorized_actions");
        Check(oa.CanApply && (oa.Program ?? "").Contains("\"AuthorizedActions\", 2"), "only authorized_actions given: used as is");

        // Menu item the agent's menu file creates → Waiting on the menu path.
        files[menuPath] = "menu: ZZ_MENU\nbars:\n- bar: USE\n  items:\n  - item: ZZ_NEWC\n    component: ZZ_NEWC\n    market: GBL\n";
        changed.Add(menuPath);
        string rowNew = "- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_NEWC\n  page: ZZ_NPAGE\n  authorized_actions: 3\n";
        var wait = Plan(baseline, baseline + rowNew);
        Show(wait, "menu item from agent's menu file");
        Check(wait.Problems.Count == 0 && wait.Waiting.Count == 1 && wait.Waiting[0].SatisfiedBy == menuPath && !wait.CanApply,
            "menu item the agent's menu file creates: Waiting on that path");

        // Page on a component only via the agent's component file → Waiting on it.
        string compPath = ComponentSyncHandler.PathFor("ZZ_COMP", "GBL");
        files[compPath] = "component: ZZ_COMP\nmarket: GBL\npages:\n- page: ZZ_PAGE\n- page: ZZ_PAGE4\n";
        changed.Add(compPath);
        string rowP4 = "- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_COMP\n  page: ZZ_PAGE4\n  authorized_actions: 3\n";
        var waitC = Plan(baseline, baseline + rowP4);
        Show(waitC, "page from agent's component file");
        Check(waitC.Problems.Count == 0 && waitC.Waiting.Count == 1 && waitC.Waiting[0].SatisfiedBy == compPath, "page the agent's component file adds: Waiting on it");

        // Neither the menu item nor the page anywhere → problems.
        changed.Clear();
        var nope = Plan(baseline, baseline + "- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_NONE\n  page: ZZ_X\n  authorized_actions: 3\n");
        Show(nope, "unknown menu item");
        Check(nope.Problems.Count == 1 && nope.Program == null, "unknown menu item: a problem");
        var nope2 = Plan(baseline, baseline + "- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_COMP\n  page: ZZ_NOT_ON\n  authorized_actions: 3\n");
        Show(nope2, "page not on component");
        Check(nope2.Problems.Count == 1 && nope2.Program == null, "page not on the component: a problem");

        // actions disagree with authorized_actions → problem.
        string bad = "- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_COMP\n  page: ZZ_PAGE3\n  actions:\n  - add\n  authorized_actions: 2\n";
        var dis = Plan(baseline, baseline + bad);
        Show(dis, "actions disagree");
        Check(dis.Problems.Count >= 1 && dis.Program == null, "actions: [add] with authorized_actions: 2 is a problem");

        // Duplicate row → problem.
        var dup = Plan(baseline, baseline + RowA.Replace("ZZ_MENU", "zz_menu"));
        Check(dup.Problems.Count >= 1, "a row listed twice is a problem");

        // Reordering only → NothingToDo.
        var reorder = Plan(baseline, Head + "pages:\n" + RowB + RowA.Replace("ZZ_PAGE\n", "zz_page\n"));
        Show(reorder, "reorder");
        Check(reorder.NothingToDo && reorder.Program == null, "reordering rows only: NothingToDo");

        // ---- Review fix 1: synced rows with bits above 8 (sync decodes only 1-8 into actions).
        string rowHigh = "- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_COMP\n  page: ZZ_PAGE3\n  actions:\n  - add\n  - update_display\n  authorized_actions: 19\n";
        string baseHigh = Head + "service_operations: []\npages:\n" + RowA + rowHigh;
        var descOnly = Plan(baseHigh, baseHigh.Replace("description: Demo", "description: Demo 2"));
        Show(descOnly, "description edit, untouched high-bit row");
        Check(descOnly.Problems.Count == 0 && descOnly.CanApply && !descOnly.Operations.Any(o => o.Contains("page")),
            "fix1: an untouched synced row with bits above 8 doesn't block other edits");
        var removeHigh = Plan(baseHigh, Head + "service_operations: []\npages:\n" + RowA);
        Show(removeHigh, "remove high-bit row");
        Check(removeHigh.CanApply && removeHigh.Operations.Any(o => o.StartsWith("Remove access to page ZZ_MENU.USE.ZZ_COMP.ZZ_PAGE3")),
            "fix1: removing a synced row with bits above 8 is applied, not dropped");
        var displayHigh = Plan(baseHigh, Head + "service_operations: []\npages:\n" + RowA + rowHigh.Replace("  actions:", "  display_only: true\n  actions:"));
        Show(displayHigh, "display_only on high-bit row");
        Check(displayHigh.CanApply && (displayHigh.Program ?? "").Contains("\"AuthorizedActions\", 19"),
            "fix1: changing display_only on a high-bit row keeps its raw authorized actions");
        var actionsHigh = Plan(baseHigh, Head + "service_operations: []\npages:\n" + RowA +
            rowHigh.Replace("  - update_display\n  authorized_actions: 19", "  - update_display\n  - correction\n  authorized_actions: 27"));
        Show(actionsHigh, "add correction to high-bit row");
        Check(actionsHigh.CanApply && (actionsHigh.Program ?? "").Contains("\"AuthorizedActions\", 27"),
            "fix1: actions compared with authorized_actions & 15; high bits carried");

        // ---- Review fix 2: PNLITEMNAME is the component's item name (PSPNLGROUP.ITEMNAME), not the page name.
        tables["PSPNLGROUP"].Add(R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "ITEMNAME", "ZZ_ITEM5", "PNLNAME", "ZZ_PAGE5"));
        changed.Clear();
        var byPnl = Plan(baseline, baseline + "- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_COMP\n  page: ZZ_PAGE5\n  authorized_actions: 3\n");
        Show(byPnl, "page by PNLNAME");
        Check(byPnl.Program == null && byPnl.Problems.Count == 1 && byPnl.Problems[0].Contains("ZZ_ITEM5"),
            "fix2: a page named by PNLNAME (item name differs) is a problem naming the item name");
        var byItem = Plan(baseline, baseline + "- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_COMP\n  page: ZZ_ITEM5\n  authorized_actions: 3\n");
        Check(byItem.CanApply && (byItem.Program ?? "").Contains("\"PnlItemName\", \"ZZ_ITEM5\""), "fix2: the item name is accepted and written");
        files[compPath] = "component: ZZ_COMP\nmarket: GBL\npages:\n- page: ZZ_PG6\n  item_name: ZZ_IT6\n- page: ZZ_PG7\n";
        changed.Add(compPath);
        var fileByPnl = Plan(baseline, baseline + "- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_COMP\n  page: ZZ_PG6\n  authorized_actions: 3\n");
        Show(fileByPnl, "agent component file, page name");
        Check(fileByPnl.Waiting.Count == 0 && fileByPnl.Problems.Count == 1 && fileByPnl.Problems[0].Contains("ZZ_IT6"),
            "fix2: agent's component file: page name with a different item_name is a problem");
        var fileByItem = Plan(baseline, baseline + "- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_COMP\n  page: ZZ_IT6\n  authorized_actions: 3\n");
        Check(fileByItem.Problems.Count == 0 && fileByItem.Waiting.Count == 1, "fix2: agent's component file: item_name waits");
        var fileNoItem = Plan(baseline, baseline + "- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_COMP\n  page: ZZ_PG7\n  authorized_actions: 3\n");
        Check(fileNoItem.Problems.Count == 0 && fileNoItem.Waiting.Count == 1, "fix2: agent's component file: blank item_name falls back to page");
        changed.Clear();

        // ---- Minor: an add whose row is already in PSAUTHITEM stops before the save.
        Check(prog.Contains("already has page"), "minor: add checks PSAUTHITEM for the row before appending");

        // ---- Final MINOR-1: a stored row's odd key (a quote) only reaches the program through Str().
        string odd = "- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_COMP\n  page: 'ZZ\"PG'\n  actions:\n  - add\n  authorized_actions: 1\n";
        string oddBase = Head + "pages:\n" + RowA + odd;
        var oddRemove = Plan(oddBase, Head + "pages:\n" + RowA);
        Show(oddRemove, "remove an odd stored row");
        string orp = oddRemove.Program ?? "";
        Check(oddRemove.CanApply && orp.Contains("\"ZZ_MENU.USE.ZZ_COMP.ZZ\"\"PG\"") && !orp.Contains("ZZ_COMP.ZZ\"PG"),
            "final MINOR-1: removing a stored row with a quote in its key: the key only appears through Str()");
        var oddChange = Plan(oddBase, oddBase.Replace("  - add\n  authorized_actions: 1\n", "  - add\n  - update_display\n  authorized_actions: 3\n"));
        Show(oddChange, "change an odd stored row");
        string ocp = oddChange.Program ?? "";
        Check(oddChange.CanApply && !ocp.Contains("ZZ_COMP.ZZ\"PG"), "final MINOR-1: changing a stored row with a quote in its key: the key only appears through Str()");
        File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "perm-pages-oddremove.pcode"), orp);
        File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "perm-pages-oddchange.pcode"), ocp);
        var oddAdd = Plan(baseline, baseline + odd);
        Check(!oddAdd.CanApply && oddAdd.Program == null, "final MINOR-1: adding a row with a quote in its key is refused");

        return fails;
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
