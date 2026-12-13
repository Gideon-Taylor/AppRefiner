using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;

static class ComponentTests
{
    const string Synced =
        "component: ZZ_COMP\nmarket: GBL\ndescription: Demo component\nsearch_record: INSTALLATION\n" +
        "actions:\n- add\n- update_display\ndefault_action_code: 1\nprimary_action_code: 1\n" +
        "deferred_processing: true\nallow_action_mode_selection: true\ninclude_navigation: true\n" +
        "toolbar:\n  show_code: 1\nowner_id: PPT\n" +
        "pages:\n- page: ZZ_PG1\n  label: Page One\n- page: ZZ_PG2\n  item_name: ZZ_ITEM2\n  label: Page Two\n  hidden: true\n" +
        "subpages:\n- ZZ_SUB\n" +
        "structure:\n  primary_record: INSTALLATION\n  rowset: GetLevel0()\n  records:\n  - record: INSTALLATION\n    type: table\n    fields:\n    - X\n";

    const string NewFile =
        "component: ZZ_NEW\nmarket: GBL\ndescription: New component\nsearch_record: INSTALLATION\nactions:\n- add\n- update_display\n" +
        "pages:\n- page: ZZ_PG1\n  label: Page One\n";

    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL") },
            ["PSPNLGROUP"] = new()
            {
                R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "PNLNAME", "ZZ_PG1", "ITEMNAME", "ZZ_PG1", "SUBITEMNUM", "1"),
                R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "PNLNAME", "ZZ_PG2", "ITEMNAME", "ZZ_ITEM2", "SUBITEMNUM", "2"),
            },
            ["PSPNLDEFN"] = new() { R("PNLNAME", "ZZ_PG1"), R("PNLNAME", "ZZ_PG2"), R("PNLNAME", "ZZ_PG3") },
            ["PSRECDEFN"] = new() { R("RECNAME", "INSTALLATION"), R("RECNAME", "ZZ_ADD_SRCH") },
            ["PSMENUITEM"] = new(),
            ["PSAUTHITEM"] = new(),
            ["PSPRSMDEFN"] = new(),
            ["PSPCMPROG"] = new(),
            ["PSBCDEFN"] = new(),
        };
        var db = FakeDb.Create(tables);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var type = new ComponentChanges();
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
        bool NoWrites(string p) => !p.Contains("INSERT") && !p.Contains("UPDATE PS") && !p.Contains("DELETE FROM") && !p.Contains("GetDefn(");

        // ---- Identity.
        string path = ComponentChanges.PathFor("ZZ_COMP", "GBL");
        Check(path == "components/ZZ_COMP.GBL/component.yaml" && path == ComponentSyncHandler.PathFor("ZZ_COMP", "GBL"), "PathFor: components/ZZ_COMP.GBL/component.yaml");
        Check(type.Owns(path) && !type.Owns("components/ZZ_COMP.GBL/ZZ_COMP.GBL.PreBuild.pcode") && !type.Owns("components/ZZ_COMP/component.yaml"),
            "Owns only component.yaml under COMP.MKT (not the component PeopleCode)");
        Check(type.ItemFor(path) is { } item && item.ObjectType == ProjectObjectType.Component && item.Keys.Count == 2 &&
              item.Keys[0].Value == "ZZ_COMP" && item.Keys[1].Value == "GBL", "ItemFor: a Component project item keyed by name and market");
        Check(type.OpenTarget("ZZ_COMP.GBL") == "COMPONENT.ZZ_COMP", "OpenTarget: COMPONENT.<name> (what the Open Definition results use)");
        Check(ManagedDefinitions.For(path) is ComponentChanges, "registered in ManagedDefinitions.All");
        Check(type.Kind == "component", "Kind component");

        // ---- New component, its page from the agent's files → Waiting on the page file.
        string newPath = ComponentChanges.PathFor("ZZ_NEW", "GBL");
        string pagePath = PageSyncHandler.PathFor("ZZ_NEWPG");
        files[pagePath] = "page: ZZ_NEWPG\n";
        changed.Add(pagePath);
        var wait = Plan(newPath, null, NewFile.Replace("page: ZZ_PG1", "page: ZZ_NEWPG"));
        Show(wait, "new component, page from agent's files");
        Check(wait.Problems.Count == 0 && wait.Waiting.Count == 1 && wait.Waiting[0].SatisfiedBy == pagePath && !wait.CanApply,
            "new component whose page is in the agent's files: Waiting on the page file");
        changed.Clear();
        var noPage = Plan(newPath, null, NewFile.Replace("page: ZZ_PG1", "page: ZZ_NOPE"));
        Check(noPage.Problems.Any(p => p.Contains("ZZ_NOPE")) && noPage.Program == null, "new component with a page nobody creates: a problem");

        // ---- New component, existing page → ops and a create program.
        var create = Plan(newPath, null, NewFile);
        Show(create, "new component, existing page");
        Check(create.CanApply && create.Operations.Any(o => o.StartsWith("Create component ZZ_NEW.GBL")) && create.Operations.Any(o => o.StartsWith("Add page ZZ_PG1")),
            "new component with an existing page: ops \"Create component\", \"Add page ZZ_PG1\"");
        string cp = create.Program ?? "";
        Check(cp.Contains("CreateDefn()") && cp.Contains("\"PnlGrpName\", \"ZZ_NEW\"") && cp.Contains("\"Market\", \"GBL\"") && cp.Contains("\"LanguageCd\", \"ENG\"") &&
              cp.Contains("\"DeferProcMode\", True") && cp.Contains("\"InclNavigation\", True") && cp.Contains("\"AllowActModeSel\", True") &&
              cp.Contains("\"ShowTbar\", 1") && cp.Contains("\"Use\", 1") && cp.Contains("\"SearchRecName\", \"INSTALLATION\"") && cp.Contains("\"Actions\", 3") &&
              cp.Contains("\"PgmDescr\", \"New component\""),
            "create program: CreateDefn and the new-component defaults (ENG, deferred, navigation, action mode, ShowTbar 1, Use 1), search record, actions 3, PgmDescr");
        Check(cp.Contains("Append_Pgt(") && cp.Contains("\"ItemName\", \"ZZ_PG1\"") && cp.Contains("\"PnlName\", \"ZZ_PG1\"") && cp.Contains("\"ItemLabel\", \"Page One\"") && cp.Contains("SaveNewDefn"),
            "create program: Append_Pgt (ItemName, ItemLabel, PnlName) and SaveNewDefn");
        Check(cp.Contains("PSPNLGRPDEFN") && cp.Contains("PSPNLGROUP") && !cp.Contains("Return \"ERR: SaveNewDefn"),
            "create program: judged by read-back (PSPNLGRPDEFN, PSPNLGROUP), not by SaveNewDefn's return value");
        Check(cp.Contains("SecCount1(\"PSPNLDEFN\""), "create program checks the page exists before saving");
        Check(create.Related.Contains(PageSyncHandler.PathFor("ZZ_PG1")), "final IMPORTANT-1: a new component lists each page's page.yaml in Related (used_by changes)");
        Check(NoWrites(cp), "create program: no SQL writes, no GetDefn");
        Dump("comp-create.pcode", cp);

        // ---- New component refusals.
        var noPages = Plan(newPath, null, NewFile.Replace("pages:\n- page: ZZ_PG1\n  label: Page One\n", ""));
        Check(noPages.Problems.Any(p => p.Contains("pages")), "new component with no pages: a problem");
        var noSearch = Plan(newPath, null, NewFile.Replace("search_record: INSTALLATION\n", ""));
        Check(noSearch.Problems.Any(p => p.Contains("search_record")), "new component with no search record: a problem");
        var noActions = Plan(newPath, null, NewFile.Replace("actions:\n- add\n- update_display\n", ""));
        Check(noActions.Problems.Any(p => p.Contains("actions")), "new component with no actions: a problem");
        var exists = Plan(path, null, Synced);
        Check(exists.Problems.Any(p => p.Contains("already exists")), "creating a component that exists: a problem");
        var badRec = Plan(newPath, null, NewFile.Replace("search_record: INSTALLATION", "search_record: ZZ_NOREC"));
        Check(badRec.Problems.Any(p => p.Contains("ZZ_NOREC")), "unknown search record: a problem");
        string recPath = RecordSyncHandler.PathFor("ZZ_NEWREC");
        files[recPath] = "record: ZZ_NEWREC\n";
        changed.Add(recPath);
        var recWait = Plan(newPath, null, NewFile.Replace("search_record: INSTALLATION", "search_record: ZZ_NEWREC"));
        Check(recWait.Problems.Count == 0 && recWait.Waiting.Count == 1 && recWait.Waiting[0].SatisfiedBy == recPath, "search record from the agent's record file: Waiting on it");
        changed.Clear();
        var fluidNew = Plan(newPath, null, NewFile + "fluid: true\n");
        Check(fluidNew.Problems.Any(p => p.Contains("fluid")), "a new fluid component: a problem");
        var badName = Plan(newPath, null, NewFile.Replace("page: ZZ_PG1", "page: 'ZZ\"PG'"));
        Check(badName.Problems.Any(p => p.Contains("A-Z")) && badName.Program == null, "a page name with a quote: a problem");
        var twice = Plan(newPath, null, NewFile + "- page: ZZ_PG1\n  item_name: ZZ_OTHER\n");
        Check(twice.Problems.Any(p => p.Contains("ZZ_PG1")), "the same page twice on a component: a problem (PNLNAME is in the unique key)");
        var mismatch = Plan(newPath, null, NewFile.Replace("component: ZZ_NEW", "component: ZZ_ELSE"));
        Check(mismatch.Problems.Any(p => p.Contains("component:")), "component: disagreeing with the path: a problem");

        // ---- Update: relabel → Status 2.
        var relabel = Plan(path, Synced, Synced.Replace("label: Page Two", "label: Page Two B"));
        Show(relabel, "relabel a page");
        string rp = relabel.Program ?? "";
        Check(relabel.CanApply && relabel.Operations.Any(o => o.Contains("ZZ_ITEM2") && o.Contains("Page Two B")), "relabel: an op naming the item and the label");
        Check(rp.Contains("GetDefnToUpdate(create %metadata:Key(10, \"ZZ_COMP\", 39, \"GBL\"))") && rp.Contains("\"ItemLabel\", \"Page Two B\"") && rp.Contains("\"Status\", 2") &&
              !rp.Contains("Append_Pgt") && !rp.Contains("Delete_Pgt"), "relabel: GetDefnToUpdate Key(10..39..), ItemLabel + Status 2, no rows added or removed");
        Check(rp.Contains("ITEMLABEL") && NoWrites(rp), "relabel: read back ITEMLABEL; no writes");
        Dump("comp-relabel.pcode", rp);

        // ---- Tab label and unhide.
        var tab = Plan(path, Synced, Synced.Replace("  label: Page Two\n  hidden: true\n", "  label: Page Two\n  tab_label: Second\n"));
        Show(tab, "tab label + unhide");
        string tp = tab.Program ?? "";
        Check(tab.CanApply && tp.Contains("\"ItemTab\", \"Second\"") && tp.Contains("\"Hidden\", False") && tp.Contains("FOLDERTABLABEL") && tp.Contains("HIDDEN = 0"),
            "tab label + unhide: ItemTab and Hidden set, read back FOLDERTABLABEL and HIDDEN");

        // ---- Add a page at the end, and in the middle.
        var addEnd = Plan(path, Synced, Synced.Replace("subpages:", "- page: ZZ_PG3\n  label: Three\nsubpages:"));
        Show(addEnd, "add a page at the end");
        string ap = addEnd.Program ?? "";
        Check(addEnd.CanApply && addEnd.Operations.Any(o => o.StartsWith("Add page ZZ_PG3")) && ap.Contains("&at = ArPgtIndex(&d, \"ZZ_ITEM2\")") && ap.Contains("Append_Pgt(&at)") && !ap.Contains("Delete_Pgt"),
            "add a page at the end: Append_Pgt after the item before it (ZZ_ITEM2)");
        Check(!ap.Contains("\"Status\", 2"), "add at the end of a component numbered 1..n: no other row written");
        Check(ap.Contains("PSPNLGROUP") && ap.Contains("PNLNAME = :3"), "add: checks the page isn't on the component already, and reads it back");
        Dump("comp-add.pcode", ap);
        var addMid = Plan(path, Synced, Synced.Replace("- page: ZZ_PG2\n", "- page: ZZ_PG3\n  label: Three\n- page: ZZ_PG2\n"));
        Show(addMid, "add a page in the middle");
        string mp = addMid.Program ?? "";
        Check(addMid.CanApply && mp.Contains("&at = ArPgtIndex(&d, \"ZZ_PG1\")") && addMid.Operations.Any(o => o.StartsWith("Renumber page ZZ_ITEM2")) &&
              mp.Contains("When \"ZZ_ITEM2\"\n            SecSet(&row, \"Status\", 2);"),
            "add in the middle: inserted after ZZ_PG1; ZZ_ITEM2 (stored 2, now at 3) is written so numbers don't repeat");
        var addFirst = Plan(path, Synced, Synced.Replace("\npages:\n", "\npages:\n- page: ZZ_PG3\n  label: Three\n"));
        Check(addFirst.CanApply && (addFirst.Program ?? "").Contains("Append_Pgt(0)"), "add as the first page: Append_Pgt(0)");

        // ---- Remove a page.
        var remove = Plan(path, Synced, Synced.Replace("- page: ZZ_PG2\n  item_name: ZZ_ITEM2\n  label: Page Two\n  hidden: true\n", ""));
        Show(remove, "remove a page");
        string dp = remove.Program ?? "";
        Check(remove.CanApply && remove.Operations.Any(o => o.StartsWith("Remove page ZZ_ITEM2")) && dp.Contains("Delete_Pgt(&i)") && !dp.Contains("\"Status\", 2"),
            "remove a page: Delete_Pgt by item name, nothing renumbered (gaps are left)");
        Dump("comp-remove.pcode", dp);
        var removeFirst = Plan(path, Synced, Synced.Replace("- page: ZZ_PG1\n  label: Page One\n", ""));
        Check(removeFirst.CanApply && !(removeFirst.Program ?? "").Contains("\"Status\", 2"), "remove the first page: the rest keep their numbers (a gap), nothing written");

        // ---- Reorder existing pages → problem.
        var reorder = Plan(path, Synced, Synced.Replace("- page: ZZ_PG1\n  label: Page One\n- page: ZZ_PG2\n  item_name: ZZ_ITEM2\n  label: Page Two\n  hidden: true\n",
            "- page: ZZ_PG2\n  item_name: ZZ_ITEM2\n  label: Page Two\n  hidden: true\n- page: ZZ_PG1\n  label: Page One\n"));
        Show(reorder, "reorder");
        Check(reorder.Problems.Any(p => p.Contains("order")) && reorder.Program == null, "reordering existing pages: a problem");

        // ---- Header edits.
        var header = Plan(path, Synced, Synced.Replace("description: Demo component", "description: Demo two")
            .Replace("search_record: INSTALLATION\n", "search_record: INSTALLATION\nadd_search_record: ZZ_ADD_SRCH\n")
            .Replace("- update_display\n", "- update_display\n- correction\n").Replace("include_navigation: true\n", "disable_save: true\n")
            .Replace("  show_code: 1\n", "  show_code: 2\n  buttons_code: 97267\n"));
        Show(header, "header edits");
        string hp = header.Program ?? "";
        Check(header.CanApply && hp.Contains("\"PgmDescr\", \"Demo two\"") && hp.Contains("\"AddSearchRecName\", \"ZZ_ADD_SRCH\"") && hp.Contains("\"Actions\", 11") &&
              hp.Contains("\"InclNavigation\", False") && hp.Contains("\"DisableSave\", 1") && hp.Contains("\"ShowTbar\", 2") && hp.Contains("\"BtnFlags\", 97267"),
            "header: PgmDescr, AddSearchRecName, Actions 11, InclNavigation False, DisableSave 1, ShowTbar 2, BtnFlags");
        Check(!hp.Contains("Append_Pgt") && !hp.Contains("Delete_Pgt") && !hp.Contains("\"Status\""), "header only: no page rows touched");
        Check(hp.Contains("DESCR = :3") && hp.Contains("ACTIONS = 11") && hp.Contains("INCLNAVIGATION = 0") && hp.Contains("TBARBTNS = 97267") && hp.Contains("ADDSRCHRECNAME = :3"),
            "header read-back: DESCR, ACTIONS, INCLNAVIGATION, TBARBTNS, ADDSRCHRECNAME");
        Dump("comp-header.pcode", hp);
        var clearDescr = Plan(path, Synced, Synced.Replace("description: Demo component\n", ""));
        Check(clearDescr.CanApply && (clearDescr.Program ?? "").Contains("DESCR = ' '"), "a cleared description is read back as ' '");
        var longD = Plan(path, Synced, Synced.Replace("description: Demo component\n", "description: Demo component\nlong_description: Long text\n"));
        Check(longD.CanApply && (longD.Program ?? "").Contains("\"DescrLong\"") && (longD.Program ?? "").Contains("ERR: DescrLong"), "long description set and read back through the reloaded definition");
        var noop = Plan(path, Synced, Synced);
        Check(noop.NothingToDo, "unchanged file: NothingToDo");
        var noActionsUpd = Plan(path, Synced, Synced.Replace("actions:\n- add\n- update_display\n", ""));
        Check(noActionsUpd.Problems.Any(p => p.Contains("actions")), "removing every action: a problem");
        var noPagesUpd = Plan(path, Synced, Synced.Substring(0, Synced.IndexOf("pages:")) + Synced.Substring(Synced.IndexOf("subpages:")));
        Check(noPagesUpd.Problems.Any(p => p.Contains("pages")), "removing every page: a problem");

        string noSrch = Synced.Replace("search_record: INSTALLATION\n", "");
        var keepNoSearch = Plan(path, noSrch, noSrch.Replace("Demo component", "Demo two"));
        Check(keepNoSearch.CanApply, "a stored component without a search record can still be edited (only clearing one is refused)");
        // ---- Read-only keys.
        var structure = Plan(path, Synced, Synced.Replace("    - X\n", "    - Y\n"));
        Check(structure.Problems.Any(p => p.Contains("structure") && p.Contains("pages")), "editing structure: a problem (change the pages instead)");
        var subpages = Plan(path, Synced, Synced.Replace("- ZZ_SUB\n", "- ZZ_SUB2\n"));
        Check(subpages.Problems.Any(p => p.Contains("subpages")), "editing subpages: a problem");
        var secondary = Plan(path, Synced, Synced + "secondary_pages:\n- ZZ_SEC\n");
        Check(secondary.Problems.Any(p => p.Contains("secondary_pages")), "editing secondary_pages: a problem");
        var owner = Plan(path, Synced, Synced.Replace("owner_id: PPT", "owner_id: XXX"));
        Check(owner.Problems.Any(p => p.Contains("owner_id")), "editing owner_id: a problem");
        var fluid = Plan(path, Synced + "fluid: true\n", (Synced + "fluid: true\n").Replace("Demo component", "Demo two"));
        Check(fluid.Problems.Any(p => p.Contains("fluid")) && fluid.Program == null, "any edit to a fluid component: a problem");
        var rename = Plan(path, Synced, Synced.Replace("component: ZZ_COMP", "component: ZZ_COMP9"));
        Check(rename.Problems.Count >= 1, "renaming: a problem");

        // ---- Page changes need the page; another page in place; a page twice.
        var repoint = Plan(path, Synced, Synced.Replace("- page: ZZ_PG2\n", "- page: ZZ_PG3\n"));
        Show(repoint, "item ZZ_ITEM2 now shows ZZ_PG3");
        Check(repoint.CanApply && (repoint.Program ?? "").Contains("\"PnlName\", \"ZZ_PG3\"") && (repoint.Program ?? "").Contains("\"Status\", 2"),
            "an item pointed at another existing page: PnlName + Status 2");
        var repointDup = Plan(path, Synced, Synced.Replace("- page: ZZ_PG2\n", "- page: ZZ_PG1\n"));
        Check(repointDup.Problems.Any(p => p.Contains("ZZ_PG1")), "an item pointed at a page already on the component: a problem");
        var swapItem = Plan(path, Synced, Synced.Replace("  item_name: ZZ_ITEM2\n", "  item_name: ZZ_ITEM9\n"));
        Show(swapItem, "same page under a new item name");
        Check(swapItem.Problems.Any(p => p.Contains("ZZ_PG2")), "removing an item and adding its page under another item name in one change: a problem");

        // ---- Removing a page that page access names → warning.
        tables["PSMENUITEM"] = new() { R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_COMP", "PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "ITEMNUM", "1") };
        tables["PSAUTHITEM"] = new() { R("CLASSID", "ZZ_PL", "MENUNAME", "ZZ_MENU", "BARNAME", "USE", "BARITEMNAME", "ZZ_COMP", "PNLITEMNAME", "ZZ_ITEM2", "AUTHORIZEDACTIONS", "3") };
        var removeAuth = Plan(path, Synced, Synced.Replace("- page: ZZ_PG2\n  item_name: ZZ_ITEM2\n  label: Page Two\n  hidden: true\n", ""));
        Show(removeAuth, "remove a page with page access");
        Check(removeAuth.CanApply && removeAuth.Warnings.Any(w => w.Contains("ZZ_PL")), "removing a page that page access names: a warning naming the permission list");

        // ---- Delete.
        string menuPath = MenuChanges.PathFor("ZZ_MENU");
        var delMenu = Plan(path, Synced, null);
        Show(delMenu, "delete while a menu opens it");
        Check(delMenu.Problems.Any(p => p.Contains("ZZ_MENU")) && delMenu.Program == null, "delete while a menu not in the agent's changes opens it: a problem naming the menu");
        Check(delMenu.Problems.Any(p => p.Contains("ZZ_PL")), "delete while page access names its menu item: a problem naming the permission list");
        // The agent's menu file removes the item and its permission list drops the row → no problem; waits on both (references first).
        files[menuPath] = "menu: ZZ_MENU\nlabel: Menu\nbars:\n- bar: USE\n  items:\n  - item: ZZ_X\n    label: X\n    component: ZZ_X\n";
        changed.Add(menuPath);
        string plPath = PermissionListSyncHandler.PathFor("ZZ_PL");
        files[plPath] = "permission_list: ZZ_PL\ndescription: Demo\n";
        changed.Add(plPath);
        var delWait = Plan(path, Synced, null);
        Show(delWait, "delete, agent's menu removes the item");
        Check(delWait.Problems.Count == 0 && delWait.Waiting.Any(w => w.SatisfiedBy == menuPath) && !delWait.CanApply && delWait.Operations.Any(o => o.StartsWith("Delete component ZZ_COMP.GBL")),
            "delete when the agent's menu file removes that item: OK, Waiting on the menu path (the menu applies first)");
        // The agent's menu file deleted entirely → the same.
        files.Remove(menuPath);
        var delMenuGone = Plan(path, Synced, null);
        Check(delMenuGone.Problems.Count == 0 && delMenuGone.Waiting.Any(w => w.SatisfiedBy == menuPath), "delete when the agent deletes the menu: Waiting on the menu path");
        // The agent's menu still opens it → problem.
        files[menuPath] = "menu: ZZ_MENU\nlabel: Menu\nbars:\n- bar: USE\n  items:\n  - item: ZZ_COMP\n    label: Relabelled\n    component: ZZ_COMP\n";
        var delMenuStill = Plan(path, Synced, null);
        Check(delMenuStill.Problems.Any(p => p.Contains("ZZ_MENU")), "the agent's menu changed but still opens the component: a problem");
        // Once the menu and permission list are applied → applies.
        tables["PSMENUITEM"] = new();
        tables["PSAUTHITEM"] = new();
        changed.Clear();
        var del = Plan(path, Synced, null);
        Show(del, "delete");
        string delp = del.Program ?? "";
        Check(del.Related.Contains(PageSyncHandler.PathFor("ZZ_PG1")) && del.Related.Contains(PageSyncHandler.PathFor("ZZ_PG2")) && del.Related.Contains(PageSyncHandler.PathFor("ZZ_SUB")),
            "final IMPORTANT-1: a component delete lists its pages' (and subpages') page.yaml in Related");
        Check(del.CanApply && delp.Contains("DeleteDefn(create %metadata:Key(10, \"ZZ_COMP\", 39, \"GBL\"))") && delp.Contains("PSPNLGRPDEFN") && delp.Contains("PSPNLGROUP") && del.RemovesFolder,
            "delete: DeleteDefn on Key(10, name, 39, market), read back PSPNLGRPDEFN/PSPNLGROUP, removes the folder");
        Check(delp.Contains("PSMENUITEM"), "delete program re-checks PSMENUITEM before deleting (the manager would delete menu items)");
        Check(NoWrites(delp), "delete program: no writes");
        Dump("comp-delete.pcode", delp);
        var delGone = Plan(ComponentChanges.PathFor("ZZ_GONE", "GBL"), Synced.Replace("ZZ_COMP", "ZZ_GONE"), null);
        Check(delGone.NothingToDo, "delete of a component that's already gone: nothing to do");

        // ---- Delete blocked by a content reference; the agent deleting it → Waiting.
        tables["PSPRSMDEFN"] = new()
        {
            R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_CREF", "PORTAL_PRNTOBJNAME", "ZZ_FOLDER",
              "PORTAL_URI_SEG1", "ZZ_MENU", "PORTAL_URI_SEG2", "ZZ_COMP", "PORTAL_URI_SEG3", "GBL"),
            R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "ZZ_FOLDER", "PORTAL_PRNTOBJNAME", "PORTAL_ROOT_OBJECT"),
            R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PORTAL_ROOT_OBJECT", "PORTAL_PRNTOBJNAME", ""),
        };
        var delCref = Plan(path, Synced, null);
        Show(delCref, "delete while a cref opens it");
        Check(delCref.Problems.Any(p => p.Contains("ZZ_CREF")), "delete while a content reference opens the component: a problem");
        string crefPath = "portal_registry/EMPLOYEE/ZZ_FOLDER/ZZ_CREF.yaml";
        changed.Add(crefPath);
        var delCrefWait = Plan(path, Synced, null);
        Check(delCrefWait.Problems.Count == 0 && delCrefWait.Waiting.Any(w => w.SatisfiedBy == crefPath), "delete when the agent deletes the content reference: Waiting on it");
        changed.Clear();
        tables["PSPRSMDEFN"] = new();

        // ---- Component PeopleCode / component interface block a delete.
        // Review fix 2: DeleteDefn leaves component PeopleCode behind (live probe), so the delete program deletes the programs first.
        tables["PSPCMPROG"] = new()
        {
            R("OBJECTID1", "10", "OBJECTVALUE1", "ZZ_COMP", "OBJECTID2", "39", "OBJECTVALUE2", "GBL", "OBJECTID3", "12", "OBJECTVALUE3", "PostBuild", "OBJECTID4", "0", "OBJECTVALUE4", " ", "PROGSEQ", "0"),
            R("OBJECTID1", "10", "OBJECTVALUE1", "ZZ_COMP", "OBJECTID2", "39", "OBJECTVALUE2", "GBL", "OBJECTID3", "12", "OBJECTVALUE3", "PostBuild", "OBJECTID4", "0", "OBJECTVALUE4", " ", "PROGSEQ", "1"),
            R("OBJECTID1", "10", "OBJECTVALUE1", "ZZ_COMP", "OBJECTID2", "39", "OBJECTVALUE2", "GBL", "OBJECTID3", "1", "OBJECTVALUE3", "INSTALLATION", "OBJECTID4", "12", "OBJECTVALUE4", "RowInit", "OBJECTID5", "0", "OBJECTVALUE5", " "),
        };
        var delPc = Plan(path, Synced, null);
        Show(delPc, "delete with component PeopleCode");
        string pcp = delPc.Program ?? "";
        Check(delPc.CanApply && delPc.Operations.Any(o => o.Contains("also deletes 2 component PeopleCode programs")),
            "fix 2: delete a component with component PeopleCode: applies, op says it also deletes the 2 programs");
        Check(pcp.Contains("PeopleCodeProgram_Manager") && pcp.Contains("Key(10, \"ZZ_COMP\", 39, \"GBL\", 12, \"PostBuild\")") &&
              pcp.Contains("Key(10, \"ZZ_COMP\", 39, \"GBL\", 1, \"INSTALLATION\", 12, \"RowInit\")") &&
              pcp.IndexOf("PeopleCodeProgram_Manager") < pcp.IndexOf("ComponentDefn_Manager &m"),
            "fix 2: the programs are deleted (PeopleCodeProgram DeleteDefn, component keys) before the component");
        Check(pcp.Contains("SecCount2(\"PSPCMPROG\", \"OBJECTID1 = 10 AND OBJECTVALUE1 = :1 AND OBJECTID2 = 39 AND OBJECTVALUE2 = :2\""),
            "fix 2: the delete reads back that no PSPCMPROG row is left for the component");
        Dump("comp-delete-pc.pcode", pcp);
        // Follow-up: every refusal check runs before anything is deleted (the script runs every step, PcRun --commit commits anyway).
        int firstPcDelete = pcp.IndexOf("&msg = ArDeletePc1()");
        Check(firstPcDelete > 0 && new[] { "menu items still open", "content references still open", "page access still names", "component PeopleCode changed since" }
                  .All(g => pcp.IndexOf(g) > 0 && pcp.IndexOf(g) < firstPcDelete),
            "follow-up: menu item, content reference, page access and PSPCMPROG-count guards all come before the first PeopleCode delete");
        Check(pcp.Contains("PROGSEQ = 0\", \"ZZ_COMP\", \"GBL\") <> 2"), "follow-up: the PeopleCode guard expects exactly the 2 planned programs");
        Check(System.Text.RegularExpressions.Regex.Matches(pcp, "&arStep = ").Count == 1, "follow-up: the delete is one script step (no step runs after a refusal)");
        tables["PSPCMPROG"] = new();
        tables["PSBCDEFN"] = new() { R("BCNAME", "ZZ_CI", "BCPGNAME", "ZZ_COMP", "MARKET", "GBL") };
        var delCi = Plan(path, Synced, null);
        Check(delCi.Problems.Any(p => p.Contains("ZZ_CI")), "delete a component a component interface uses: a problem");
        tables["PSBCDEFN"] = new();

        // ---- Create program compile-check dumps for offline PcRun.
        var full = Plan(newPath, null, NewFile.Replace("description: New component\n", "description: New \"quoted\" component\nlong_description: Two\\nlines\n") +
            "- page: ZZ_PG2\n  item_name: ZZ_ITEM2\n  label: Two\n  tab_label: Tab\n  hidden: true\nadd_search_record: ZZ_ADD_SRCH\nsearch_page: ZZ_PG1\ndefault_action_code: 1\nprimary_action_code: 1\n" +
            "disable_save: true\nforce_search: true\ntoolbar:\n  show_code: 1\n  buttons_code: 5\nsearch_messages:\n  add_link:\n    message_set: 124\n    message_number: 62\n");
        Show(full, "full create");
        string fp = full.Program ?? "";
        Check(full.CanApply && fp.Contains("\"New \"\"quoted\"\" component\"") && fp.Contains("\"AddLinkMsgSet\", 124") && fp.Contains("\"SearchPnlName\", \"ZZ_PG1\"") &&
              fp.Contains("\"ForceSearch\", True") && fp.Contains("\"ItemTab\", \"Tab\"") && fp.Contains("\"Hidden\", True"),
            "full create: quoted description escaped, messages, search page, flags, tab label, hidden");
        Dump("comp-full.pcode", fp);

        // ---- Review fixes.
        // 1: the file's order is the stored order: rows whose number would sort out of order are written too.
        tables["PSMENUITEM"] = new(); tables["PSAUTHITEM"] = new(); tables["PSPRSMDEFN"] = new();
        Check(ComponentChanges.Renumbered(new List<(string, int)> { ("A", 1), ("D", 4), ("E", 5) }, new[] { "A", "D", "E" }, new HashSet<string> { "E" })
                  .SequenceEqual(new[] { "D" }), "fix 1: stored A1 D4 E5, relabel E (written at 3): D written too (at 2)");
        Check(ComponentChanges.Renumbered(new List<(string, int)> { ("A", 1), ("D", 4), ("E", 5) }, new[] { "A", "D", "E", "N" }, new HashSet<string> { "N" })
                  .OrderBy(k => k).SequenceEqual(new[] { "D", "E" }), "fix 1: stored A1 D4 E5, append N (at 4): D and E written (2, 3)");
        Check(ComponentChanges.Renumbered(new List<(string, int)> { ("A", 1), ("D", 4), ("E", 5) }, new[] { "A", "D", "E" }, new HashSet<string> { "A" }).Count == 0,
            "fix 1: relabel A (written at 1) in A1 D4 E5: nothing else touched");
        Check(ComponentChanges.Renumbered(new List<(string, int)> { ("A", 1), ("B", 2), ("C", 3) }, new[] { "A", "N", "B", "C" }, new HashSet<string> { "N" })
                  .OrderBy(k => k).SequenceEqual(new[] { "B", "C" }), "fix 1: insert N at 2 in 1,2,3: B and C written (3, 4)");
        Check(ComponentChanges.Renumbered(new List<(string, int)> { ("A", 1), ("B", 5), ("C", 9) }, new[] { "A", "N", "B", "C" }, new HashSet<string> { "N" }).Count == 0,
            "fix 1: insert N at 2 in 1,5,9: nothing else touched (2 < 5)");
        string gapSynced = Synced.Replace("- page: ZZ_PG2\n  item_name: ZZ_ITEM2\n  label: Page Two\n  hidden: true\n",
            "- page: ZZ_PG2\n  item_name: ZZ_ITEM2\n  label: Page Two\n  hidden: true\n- page: ZZ_PG4\n  label: Four\n");
        tables["PSPNLDEFN"].Add(R("PNLNAME", "ZZ_PG4")); tables["PSPNLDEFN"].Add(R("PNLNAME", "ZZ_PG5"));
        tables["PSPNLGROUP"] = new()
        {
            R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "PNLNAME", "ZZ_PG1", "ITEMNAME", "ZZ_PG1", "SUBITEMNUM", "1"),
            R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "PNLNAME", "ZZ_PG2", "ITEMNAME", "ZZ_ITEM2", "SUBITEMNUM", "4"),
            R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "PNLNAME", "ZZ_PG4", "ITEMNAME", "ZZ_PG4", "SUBITEMNUM", "5"),
        };
        var gapRelabel = Plan(path, gapSynced, gapSynced.Replace("label: Four", "label: Four B"));
        Show(gapRelabel, "gap of two, relabel the last");
        Check(gapRelabel.CanApply && gapRelabel.Operations.Any(o => o.StartsWith("Renumber page ZZ_ITEM2")) &&
              (gapRelabel.Program ?? "").Contains("When \"ZZ_ITEM2\"\n            SecSet(&row, \"Status\", 2);"),
            "fix 1: stored 1,4,5, relabel the last: ZZ_ITEM2 is written so the order stays");
        var gapAppend = Plan(path, gapSynced, gapSynced.Replace("  label: Four\n", "  label: Four\n- page: ZZ_PG5\n  label: Five\n"));
        Show(gapAppend, "gap of two, append");
        Check(gapAppend.CanApply && gapAppend.Operations.Any(o => o.StartsWith("Renumber page ZZ_ITEM2")) && gapAppend.Operations.Any(o => o.StartsWith("Renumber page ZZ_PG4")),
            "fix 1: stored 1,4,5, append a page: ZZ_ITEM2 and ZZ_PG4 are written so the new page sorts last");
        string gp = gapAppend.Program ?? "";
        Check(gp.Contains("ArItemNum(") && gp.Contains("SUBITEMNUM doesn't increase"), "fix 1: the read-back checks SUBITEMNUM increases across the file's pages");
        Dump("comp-gap-append.pcode", gp);
        var gapHeader = Plan(path, gapSynced, gapSynced.Replace("Demo component", "Demo two"));
        Check(gapHeader.CanApply && !(gapHeader.Program ?? "").Contains("ArItemNum(\"") && !gapHeader.Operations.Any(o => o.StartsWith("Renumber")),
            "fix 1: a header-only change neither renumbers nor checks page order");
        tables["PSPNLGROUP"] = new()
        {
            R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "PNLNAME", "ZZ_PG1", "ITEMNAME", "ZZ_PG1", "SUBITEMNUM", "1"),
            R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "PNLNAME", "ZZ_PG2", "ITEMNAME", "ZZ_ITEM2", "SUBITEMNUM", "2"),
        };
        // 3: the delete's result comes from read-back, not DeleteDefn's return value.
        Check(delp.Contains("&ok = &m.DeleteDefn(") && delp.Contains("DeleteDefn returned False; the read-back matches") && !delp.Contains("If Not &m.DeleteDefn("),
            "fix 3: delete keeps DeleteDefn's result in &ok and judges by read-back");
        // 4: a new page that a changed row had before: a problem.
        var takeOld = Plan(path, Synced, Synced.Replace("- page: ZZ_PG2\n", "- page: ZZ_PG3\n").Replace("subpages:", "- page: ZZ_PG2\n  item_name: ZZ_NEW2\n  label: N\nsubpages:"));
        Show(takeOld, "add the page a changed row leaves");
        Check(takeOld.Problems.Any(p => p.Contains("ZZ_PG2")) && takeOld.Program == null, "fix 4: adding the page a changed row had: a problem");
        // 5: the delete guards also match a blank market for GBL.
        Check(delp.Contains("(MARKET = :2 OR MARKET = ' ')") && delp.Contains("(PORTAL_URI_SEG3 = :2 OR PORTAL_URI_SEG3 = ' ')"), "fix 5: delete guards match blank market for GBL");
        // 6: the duplicate check compares with the count before the save.
        Check(ap.Contains("&dupBefore") && ap.Contains("> &dupBefore"), "fix 6: duplicate SUBITEMNUM is an error only if it grows");
        // 7: long description read-back RTrims both sides; clearing it.
        var clearLong = Plan(path, Synced.Replace("description: Demo component\n", "description: Demo component\nlong_description: Long text\n"), Synced);
        Show(clearLong, "clear long description");
        string clp = clearLong.Program ?? "";
        Check(clearLong.CanApply && clp.Contains("SecSet(&d, \"DescrLong\", \"\")") && clp.Contains("If RTrim(Substitute(SecGet(&d2, \"DescrLong\"), Char(13), \"\")) <> RTrim(\"\")"),
            "fix 7: clearing the long description sets it to \"\" and the read-back RTrims both sides");
        Dump("comp-clearlong.pcode", clp);
        // 8: an odd item name already stored is removed through Str().
        string oddSynced = Synced.Replace("  item_name: ZZ_ITEM2\n", "  item_name: 'ODD\"X'\n");
        tables["PSPNLGROUP"][1]["ITEMNAME"] = "ODD\"X";
        var oddRemove = Plan(path, oddSynced, Synced.Replace("- page: ZZ_PG2\n  item_name: ZZ_ITEM2\n  label: Page Two\n  hidden: true\n", ""));
        Show(oddRemove, "remove an odd item");
        string orp = oddRemove.Program ?? "";
        Check(oddRemove.CanApply && orp.Contains("\"ODD\"\"X\"") && !orp.Contains("item ODD\"X"), "fix 8: a stored odd item name only appears through Str()");
        Dump("comp-oddremove.pcode", orp);
        tables["PSPNLGROUP"][1]["ITEMNAME"] = "ZZ_ITEM2";
        // 9: unknown action names are a problem.
        var badAction = Plan(path, Synced, Synced.Replace("- update_display\n", "- update_display\n- delete\n"));
        Check(badAction.Problems.Count > 0 && badAction.Program == null, "fix 9: an unknown action is a problem");
        // 10: zeroing a message is applied and read back (live: a message set to 0 stays 0).
        string withMsg = Synced.Replace("owner_id: PPT\n", "search_messages:\n  add_link:\n    message_set: 124\n    message_number: 62\nowner_id: PPT\n");
        var zeroMsg = Plan(path, withMsg, Synced);
        Check(zeroMsg.CanApply && (zeroMsg.Program ?? "").Contains("\"AddLinkMsgSet\", 0") && (zeroMsg.Program ?? "").Contains("ADDLINKMSGSET = 0"),
            "fix 10: removing a search message sets 0/0 and reads it back");

        // Final IMPORTANT-1: pages added, removed or repointed re-read after the Apply (their used_by changes); a relabel doesn't need it.
        var addRemove = Plan(path, Synced, Synced.Replace("- page: ZZ_PG2\n  item_name: ZZ_ITEM2\n  label: Page Two\n  hidden: true\n", "- page: ZZ_PG3\n  label: Page Three\n"));
        Show(addRemove, "add one page, remove another");
        Check(addRemove.CanApply && addRemove.Related.Contains(PageSyncHandler.PathFor("ZZ_PG3")) && addRemove.Related.Contains(PageSyncHandler.PathFor("ZZ_PG2"))
              && !addRemove.Related.Contains(PageSyncHandler.PathFor("ZZ_PG1")),
            "final IMPORTANT-1: an edit lists the added and removed pages' page.yaml in Related (not the unchanged ones)");
        var relabelOnly = Plan(path, Synced, Synced.Replace("label: Page Two", "label: Page Two B"));
        Check(relabelOnly.CanApply && relabelOnly.Related.Count == 0, "final IMPORTANT-1: a relabel re-reads no page");

        return fails;
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
