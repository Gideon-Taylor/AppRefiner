using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;

static class MenuTests
{
    const string Synced =
        "menu: ZZ_MENU\nlabel: Demo Menu\ndescription: Demo menu\ntype: standard\ngroup: Demo\ngroup_order: 9999\nmenu_order: 9999\ninstalled: true\n" +
        "bars:\n- bar: USE\n  label: '&Use'\n  items:\n" +
        "  - item: ZZ_COMP\n    label: Demo Component\n    type: component\n    component: ZZ_COMP\n    market: GBL\n" +
        "  - item: ZZ_OTHER\n    label: Other\n    type: component\n    component: ZZ_OTHER\n    market: GBL\n";

    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSMENUDEFN"] = new() { R("MENUNAME", "ZZ_MENU") },
            ["PSMENUITEM"] = new()
            {
                R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_COMP", "PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "ITEMNUM", "1"),
                R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_OTHER", "PNLGRPNAME", "ZZ_OTHER", "MARKET", "GBL", "ITEMNUM", "2"),
            },
            ["PSPNLGRPDEFN"] = new()
            {
                R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL"),
                R("PNLGRPNAME", "ZZ_OTHER", "MARKET", "GBL"),
                R("PNLGRPNAME", "ZZ_X", "MARKET", "GBL"),
            },
            ["PSAUTHITEM"] = new()
            {
                R("CLASSID", "ZZ_PL", "MENUNAME", "ZZ_MENU", "BARNAME", "USE", "BARITEMNAME", "ZZ_OTHER", "PNLITEMNAME", "ZZ_OTHER_PG", "AUTHORIZEDACTIONS", "3"),
            },
            ["PSPRSMDEFN"] = new(),
            ["PSPCMPROG"] = new(),
        };
        var db = FakeDb.Create(tables);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var type = new MenuChanges();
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

        string menuPath = MenuChanges.PathFor("ZZ_MENU");
        Check(menuPath == "menus/ZZ_MENU/menu.yaml", "PathFor: menus/ZZ_MENU/menu.yaml");
        Check(type.Owns(menuPath) && !type.Owns("menus/ZZ_MENU/USE.ZZ_COMP.ItemSelected.pcode") && !type.Owns("menus/ZZ_MENU.yaml"),
            "Owns only menu.yaml (not the menu PeopleCode beside it)");
        Check(type.ItemFor(menuPath) is { } item && item.ObjectType == ProjectObjectType.Menu && item.Keys.Count == 1 && item.Keys[0].Value == "ZZ_MENU",
            "ItemFor: a Menu project item keyed by the menu name");
        Check(type.OpenTarget("ZZ_MENU") == "MENU.ZZ_MENU", "OpenTarget: MENU.<name>");
        Check(ManagedDefinitions.For(menuPath) is MenuChanges, "registered in ManagedDefinitions.All");

        // ---- New menu, one item whose component the agent's component file creates → Waiting on it.
        string newPath = MenuChanges.PathFor("ZZ_MENU2");
        string compPath = ComponentSyncHandler.PathFor("ZZ_NEWC", "GBL");
        files[compPath] = "component: ZZ_NEWC\nmarket: GBL\n";
        changed.Add(compPath);
        string newWithNewComp = "menu: ZZ_MENU2\nlabel: Menu Two\nbars:\n- bar: USE\n  label: '&Use'\n  items:\n  - item: ZZ_NEWC\n    label: New\n    component: ZZ_NEWC\n";
        var wait = Plan(newPath, null, newWithNewComp);
        Show(wait, "new menu, component from agent's files");
        Check(wait.Problems.Count == 0 && wait.Waiting.Count == 1 && wait.Waiting[0].SatisfiedBy == compPath && !wait.CanApply,
            "new menu whose item's component is in the agent's files: Waiting on the component file");
        changed.Clear();

        // ---- New menu, existing component → ops and a create program.
        string newWithExisting = "menu: ZZ_MENU2\nlabel: Menu Two\ndescription: Second\ngroup: Demo\nbars:\n- bar: USE\n  label: '&Use'\n  items:\n" +
                                 "  - item: ZZ_X\n    label: X Component\n    type: component\n    component: ZZ_X\n    market: GBL\n";
        var create = Plan(newPath, null, newWithExisting);
        Show(create, "new menu, existing component");
        Check(create.CanApply && create.Operations.Any(o => o.StartsWith("Create menu ZZ_MENU2")) && create.Operations.Any(o => o.StartsWith("Add item USE.ZZ_X")),
            "new menu with an existing component: ops \"Create menu\", \"Add item USE.ZZ_X\"");
        string cp = create.Program ?? "";
        Check(cp.Contains("CreateDefn()") && cp.Contains("Append_Mit") && cp.Contains("\"ItemType\", 5") && cp.Contains("\"PnlGrpName\", \"ZZ_X\"") &&
              cp.Contains("\"LanguageCd\", \"ENG\"") && cp.Contains("\"GroupOrder\", 9999") && cp.Contains("\"MenuOrder\", 9999") &&
              cp.Contains("\"Installed\", True") && cp.Contains("SaveNewDefn") && !cp.Contains("SecSet(&row, \"ItemNum\""),
            "create program: CreateDefn, defaults (ENG, installed, 9999), Append_Mit with ItemType 5, no ItemNum (the manager numbers by position), SaveNewDefn");
        Check(cp.Contains("PSMENUDEFN") && cp.Contains("PSMENUITEM"), "create program reads back PSMENUDEFN and PSMENUITEM");
        Check(!cp.Contains("INSERT") && !cp.Contains("UPDATE PS") && !cp.Contains("DELETE FROM"), "create program: no SQL writes");
        Dump("menu-create.pcode", cp);

        // ---- Existing menu: no market on a new item → GBL; unknown component → problem.
        var noComp = Plan(menuPath, Synced, Synced + "  - item: ZZ_NONE\n    label: None\n    component: ZZ_NONE\n");
        Show(noComp, "unknown component");
        Check(noComp.Problems.Count == 1 && noComp.Problems[0].Contains("ZZ_NONE") && noComp.Program == null, "item with a component nobody creates: a problem");
        var addOne = Plan(menuPath, Synced, Synced + "  - item: ZZ_X2\n    label: X\n    component: ZZ_X\n");
        Show(addOne, "add an item to an existing menu");
        Check(addOne.CanApply && addOne.Operations.Any(o => o.StartsWith("Add item USE.ZZ_X2")) && (addOne.Program ?? "").Contains("\"Market\", \"GBL\"") &&
              (addOne.Program ?? "").Contains("GetDefnToUpdate") && (addOne.Program ?? "").Contains("UpdateDefn"),
            "add an item to an existing menu: market defaults to GBL; GetDefnToUpdate + UpdateDefn");
        Check(!(addOne.Program ?? "").Contains("GetDefn(") , "never GetDefn (only GetDefnToUpdate)");
        Dump("menu-add.pcode", addOne.Program);

        // ---- Relabel an item → op, Status 2 in the program.
        var relabel = Plan(menuPath, Synced, Synced.Replace("label: Demo Component", "label: Demo Comp Two"));
        Show(relabel, "relabel an item");
        Check(relabel.CanApply && relabel.Operations.Any(o => o.Contains("USE.ZZ_COMP") && o.Contains("Demo Comp Two")), "relabel: an op naming the item and the new label");
        string rp = relabel.Program ?? "";
        Check(rp.Contains("\"Status\", 2") && rp.Contains("\"ItemLabel\", \"Demo Comp Two\""), "relabel: program sets the label and Status 2");
        Check(!rp.Contains("Append_Mit") && !rp.Contains("Delete_Mit"), "relabel: no rows added or removed");
        Dump("menu-update.pcode", rp);

        // ---- Menu-level edits.
        var label = Plan(menuPath, Synced, Synced.Replace("label: Demo Menu", "label: Demo Menu 2").Replace("menu_order: 9999", "menu_order: 10"));
        Show(label, "menu label + order");
        Check(label.CanApply && (label.Program ?? "").Contains("\"MenuLabel\", \"Demo Menu 2\"") && (label.Program ?? "").Contains("\"MenuOrder\", 10"),
            "menu label and order: set on the definition");

        // ---- Read-only keys and no-op edits.
        var typeChange = Plan(menuPath, Synced, Synced.Replace("    type: component\n    component: ZZ_OTHER", "    type: code_3\n    component: ZZ_OTHER"));
        Check(typeChange.Problems.Count >= 1 && typeChange.Program == null, "changing an item's type: a problem");
        var rename = Plan(menuPath, Synced, Synced.Replace("menu: ZZ_MENU\n", "menu: ZZ_MENU9\n"));
        Check(rename.Problems.Count >= 1, "renaming the menu: a problem");
        string reordered = Synced.Substring(0, Synced.IndexOf("  - item: ZZ_COMP")) +
                           "  - item: ZZ_OTHER\n    label: Other\n    type: component\n    component: ZZ_OTHER\n    market: GBL\n" +
                           "  - item: ZZ_COMP\n    label: Demo Component\n    type: component\n    component: ZZ_COMP\n    market: GBL\n";
        var reorder = Plan(menuPath, Synced, reordered);
        Show(reorder, "reorder");
        Check(reorder.Problems.Any(p => p.Contains("reorder")) && reorder.Program == null, "fix3: reordering existing items in a bar: a problem (the file's order must be the result)");
        var dupe = Plan(menuPath, Synced, Synced + "  - item: zz_comp\n    component: ZZ_COMP\n");
        Check(dupe.Problems.Count >= 1, "an item listed twice: a problem");

        // ---- Remove an item PSAUTHITEM names (permission list not in the agent's changes) → problem.
        string withoutOther = Synced.Substring(0, Synced.IndexOf("  - item: ZZ_OTHER"));
        var removeBlocked = Plan(menuPath, Synced, withoutOther);
        Show(removeBlocked, "remove item with page access");
        Check(removeBlocked.Problems.Count == 1 && removeBlocked.Problems[0].Contains("ZZ_PL") && removeBlocked.Program == null,
            "remove an item PSAUTHITEM names (outside the agent's changes): a problem naming the permission list");

        // ---- The same with the agent's permission list dropping that row → no problem (waits for the list's change).
        string plPath = PermissionListSyncHandler.PathFor("ZZ_PL");
        files[plPath] = "permission_list: ZZ_PL\ndescription: Demo\npages:\n- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_COMP\n  page: ZZ_PAGE\n  authorized_actions: 3\n";
        changed.Add(plPath);
        var removeOk = Plan(menuPath, Synced, withoutOther);
        Show(removeOk, "remove item, agent's permission list drops it");
        Check(removeOk.Problems.Count == 0 && removeOk.Operations.Any(o => o.StartsWith("Remove item USE.ZZ_OTHER")) &&
              removeOk.Waiting.Count == 1 && removeOk.Waiting[0].SatisfiedBy == plPath,
            "remove an item the agent's permission list also drops: no problem, waits for the permission list change");
        // Once the permission list change is applied (no PSAUTHITEM row) it applies.
        var savedAuth = tables["PSAUTHITEM"];
        tables["PSAUTHITEM"] = new();
        changed.Clear();
        var removeNow = Plan(menuPath, Synced, withoutOther);
        Show(removeNow, "remove item, no page access");
        Check(removeNow.CanApply && (removeNow.Program ?? "").Contains("Delete_Mit"), "remove an item nobody names: Delete_Mit");
        Dump("menu-remove.pcode", removeNow.Program);
        // The agent's permission list still listing the row → still a problem.
        tables["PSAUTHITEM"] = savedAuth;
        files[plPath] = "permission_list: ZZ_PL\ndescription: Demo 2\npages:\n- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_OTHER\n  page: ZZ_OTHER_PG\n  authorized_actions: 3\n";
        changed.Add(plPath);
        var stillListed = Plan(menuPath, Synced, withoutOther);
        Check(stillListed.Problems.Count == 1, "the agent's permission list changed but still lists the row: a problem");
        changed.Clear();
        tables["PSAUTHITEM"] = new();

        // ---- A content reference opens the item's component → problem; the agent deleting the cref → Waiting.
        tables["PSPRSMDEFN"] = new()
        {
            R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_CREF", "PORTAL_PRNTOBJNAME", "ZZ_FOLDER",
              "PORTAL_URI_SEG1", "ZZ_MENU", "PORTAL_URI_SEG2", "ZZ_OTHER", "PORTAL_URI_SEG3", "GBL"),
            R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "ZZ_FOLDER", "PORTAL_PRNTOBJNAME", "PORTAL_ROOT_OBJECT"),
            R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PORTAL_ROOT_OBJECT", "PORTAL_PRNTOBJNAME", ""),
        };
        var crefBlocked = Plan(menuPath, Synced, withoutOther);
        Show(crefBlocked, "remove item a content reference opens");
        Check(crefBlocked.Problems.Count == 1 && crefBlocked.Problems[0].Contains("ZZ_CREF"), "remove an item a content reference opens: a problem");
        string crefPath = "portal_registry/EMPLOYEE/ZZ_FOLDER/ZZ_CREF.yaml";
        changed.Add(crefPath); // deleted: no file
        var crefDeleted = Plan(menuPath, Synced, withoutOther);
        Show(crefDeleted, "remove item, agent deletes the cref");
        Check(crefDeleted.Problems.Count == 0 && crefDeleted.Waiting.Count == 1 && crefDeleted.Waiting[0].SatisfiedBy == crefPath,
            "remove an item whose content reference the agent deletes: waits for the cref");
        changed.Clear();
        // Another item still opens the same component → the cref keeps working: no problem.
        var keepOpen = Plan(menuPath, Synced, withoutOther + "  - item: ZZ_OTHER2\n    label: Other\n    component: ZZ_OTHER\n    market: GBL\n");
        Show(keepOpen, "remove item, another item opens the component");
        Check(keepOpen.Problems.Count == 0 && keepOpen.CanApply, "another item still opens the cref's component: no problem");

        // ---- Delete the menu.
        var delBlocked = Plan(menuPath, Synced, null);
        Show(delBlocked, "delete while a cref names it");
        Check(delBlocked.Problems.Count == 1 && delBlocked.Program == null, "delete while a content reference names the menu: a problem");
        tables["PSPRSMDEFN"] = new();
        tables["PSAUTHITEM"] = savedAuth;
        var delAuth = Plan(menuPath, Synced, null);
        Check(delAuth.Problems.Count == 1 && delAuth.Problems[0].Contains("ZZ_PL"), "delete while PSAUTHITEM names the menu: a problem");
        tables["PSAUTHITEM"] = new();
        tables["PSPCMPROG"] = new() { R("OBJECTID1", "3", "OBJECTVALUE1", "ZZ_MENU", "OBJECTVALUE2", "USE", "OBJECTVALUE3", "ZZ_OTHER", "OBJECTVALUE4", "ItemSelected") };
        var delPc = Plan(menuPath, Synced, null);
        Check(delPc.Problems.Count == 1 && delPc.Problems[0].Contains("PeopleCode"), "delete a menu with menu PeopleCode: a problem");
        var removePc = Plan(menuPath, Synced, withoutOther);
        Check(removePc.Problems.Count == 1 && removePc.Problems[0].Contains("PeopleCode"), "remove an item with menu PeopleCode: a problem");
        tables["PSPCMPROG"] = new();
        var del = Plan(menuPath, Synced, null);
        Show(del, "delete");
        string dp = del.Program ?? "";
        Check(del.CanApply && del.Operations.Any(o => o.StartsWith("Delete menu ZZ_MENU")) && dp.Contains("DeleteDefn") && dp.Contains("Key:Class_Menu") && dp.Contains("PSMENUDEFN"),
            "delete: DeleteDefn on Key:Class_Menu, read back PSMENUDEFN");
        Dump("menu-delete.pcode", dp);
        var delGone = Plan(MenuChanges.PathFor("ZZ_GONE"), Synced.Replace("ZZ_MENU", "ZZ_GONE"), null);
        Check(delGone.NothingToDo, "delete of a menu that's already gone: nothing to do");

        // ---- Create checks.
        var exists = Plan(menuPath, null, Synced);
        Check(exists.Problems.Count >= 1, "create a menu that exists: a problem");
        var popup = Plan(newPath, null, newWithExisting.Replace("label: Menu Two\n", "label: Menu Two\ntype: popup\n"));
        Check(popup.Problems.Count >= 1, "create a popup menu: a problem (standard only)");
        var longLabel = Plan(menuPath, Synced, Synced.Replace("label: Other", "label: " + new string('A', 31)));
        Check(longLabel.Problems.Count >= 1, "an item label over 30 characters: a problem");

        // ---- Review fixes.
        tables["PSAUTHITEM"] = new();
        tables["PSPRSMDEFN"] = new();
        // I1: read-back covers flags and cleared values.
        var flags = Plan(menuPath, Synced, Synced.Replace("installed: true\n", "installed: false\ngroup_separator: true\n").Replace("group: Demo\n", ""));
        Show(flags, "flags + cleared group");
        string fp = flags.Program ?? "";
        Check(flags.CanApply && fp.Contains("INSTALLED = 0") && fp.Contains("GROUPSEP = 1") && fp.Contains("MENUSEP = 0") == false && fp.Contains("MENUGROUP = ' '"),
            "I1: read-back checks INSTALLED/GROUPSEP and a cleared group against ' '");
        var sepOff = Plan(menuPath, Synced.Replace("installed: true\n", "installed: true\nmenu_separator: true\n"), Synced);
        Check(sepOff.CanApply && (sepOff.Program ?? "").Contains("MENUSEP = 0"), "I1: read-back checks MENUSEP");
        var longD = Plan(menuPath, Synced, Synced.Replace("description: Demo menu\n", "description: Demo menu\nlong_description: Long text\n"));
        Check(longD.CanApply && (longD.Program ?? "").Contains("DescrLong") && (longD.Program ?? "").Contains("ERR: DescrLong"), "I1: read-back checks DescrLong through the reloaded definition");
        string withSearch = Synced.Replace("    component: ZZ_OTHER\n", "    component: ZZ_OTHER\n    search_record: ZZ_SRCH\n");
        var clearSearch = Plan(menuPath, withSearch, Synced);
        Show(clearSearch, "clear search record");
        Check(clearSearch.CanApply && (clearSearch.Program ?? "").Contains("SEARCHRECNAME = ' '"), "I1: a cleared search record is read back as ' '");
        var clearDescr = Plan(menuPath, Synced, Synced.Replace("description: Demo menu\n", ""));
        Check(clearDescr.CanApply && (clearDescr.Program ?? "").Contains("DESCR = ' '"), "I1: a cleared description is read back as ' '");
        // I2: no explicit ItemNum; written rows get their position, so rows out of position are renumbered and duplicates refused.
        string ap = addOne.Program ?? "";
        Check(!ap.Contains("SecSet(&row, \"ItemNum\"") && !ap.Contains("ArNextItemNum"), "I2: adding an item sets no ItemNum");
        Check(!ap.Contains("Renumber") && !addOne.Operations.Any(o => o.StartsWith("Renumber")), "I2: an add to a menu numbered 1..n renumbers nothing");
        Check(ap.Contains("GROUP BY ITEMNUM HAVING COUNT(*) > 1"), "I2: a save reads back no duplicate ITEMNUM");
        // Ruling: renumber only rows whose stored number a written row's position would repeat.
        // Fix 3: the file's order is the resulting order. Written rows take their position, unwritten keep their number;
        // the fewest untouched rows are written so ITEMNUM strictly increases in the menu's order.
        var none = new HashSet<string>();
        var a145 = new List<(string, int)> { ("USE.A", 1), ("USE.D", 4), ("USE.E", 5) };
        Check(ManagedOrder.Renumbered(a145, new[] { "USE.A", "USE.D", "USE.E" }, new HashSet<string> { "USE.E" }).SequenceEqual(new[] { "USE.D" }),
            "fix3: stored A1 D4 E5, relabel E (written at 3): D renumbered (to 2), so no inversion");
        var g135 = new List<(string, int)> { ("USE.A", 1), ("USE.C", 3), ("INQUIRE.E", 5) };
        Check(ManagedOrder.Renumbered(g135, new[] { "USE.A", "USE.C", "INQUIRE.E", "INQUIRE.F" }, new HashSet<string> { "INQUIRE.F" }).SequenceEqual(new[] { "USE.C", "INQUIRE.E" }),
            "fix3: stored 1,3,5 + append at the end (position 4 < 5): E and C renumbered");
        Check(ManagedOrder.Renumbered(g135, new[] { "USE.A", "USE.C", "INQUIRE.E" }, none).Count == 0, "fix3: nothing written: nothing renumbered (gaps kept)");
        Check(ManagedOrder.Renumbered(g135, new[] { "USE.A", "USE.C", "INQUIRE.E" }, new HashSet<string> { "USE.C" }).Count == 0,
            "fix3: relabel C in 1,3,5 (written at 2, still between 1 and 5): nothing else touched");

        // Plan level: a gappy two-bar menu, stored ZZ_COMP 1, ZZ_OTHER 3, INQUIRE.ZZ_E 5.
        string Gap = Synced + "- bar: INQUIRE\n  label: '&Inquire'\n  items:\n  - item: ZZ_E\n    label: E\n    type: component\n    component: ZZ_X\n    market: GBL\n";
        var savedItems = tables["PSMENUITEM"];
        tables["PSMENUITEM"] = new()
        {
            R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_COMP", "PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "ITEMNUM", "1"),
            R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_OTHER", "PNLGRPNAME", "ZZ_OTHER", "MARKET", "GBL", "ITEMNUM", "3"),
            R("MENUNAME", "ZZ_MENU", "BARNAME", "INQUIRE", "ITEMNAME", "ZZ_E", "PNLGRPNAME", "ZZ_X", "MARKET", "GBL", "ITEMNUM", "5"),
        };
        string newF = "  - item: ZZ_F\n    label: F\n    component: ZZ_X\n";
        var appUse = Plan(menuPath, Gap, Gap.Replace("- bar: INQUIRE", newF + "- bar: INQUIRE"));
        Show(appUse, "gap: append at the end of USE");
        string pu = appUse.Program ?? "";
        Check(appUse.CanApply && appUse.Operations.Count(o => o.StartsWith("Renumber")) == 1 && appUse.Operations.Any(o => o.StartsWith("Renumber item USE.ZZ_OTHER")) &&
              pu.Contains("&d.Append_Mit(2)"), "fix3: append at the end of USE on 1,3,5: inserted at position 3 (after ZZ_OTHER), only ZZ_OTHER renumbered");
        Check(!appUse.Warnings.Any(), "fix3: no 'new items go at the end' warning any more");
        var appInq = Plan(menuPath, Gap, Gap + newF);
        Show(appInq, "gap: append at the end of INQUIRE");
        Check(appInq.CanApply && appInq.Operations.Any(o => o.StartsWith("Renumber item USE.ZZ_OTHER")) && appInq.Operations.Any(o => o.StartsWith("Renumber item INQUIRE.ZZ_E")) &&
              (appInq.Program ?? "").Contains("&d.Append_Mit(3)"), "fix3: append at the end of the last bar on 1,3,5: E and ZZ_OTHER renumbered");
        var first = Plan(menuPath, Gap, Gap.Replace("  items:\n  - item: ZZ_COMP", "  items:\n" + newF + "  - item: ZZ_COMP"));
        Show(first, "gap: new first item of USE");
        Check(first.CanApply && (first.Program ?? "").Contains("&d.Append_Mit(0)"), "fix3: a new first item of its bar is inserted before the bar's first item");
        tables["PSMENUITEM"][1]["ITEMNUM"] = "4"; // 1,4,5
        var relLast = Plan(menuPath, Gap, Gap.Replace("    label: E\n", "    label: E2\n"));
        Show(relLast, "gap 1,4,5: relabel the last item");
        Check(relLast.CanApply && relLast.Operations.Count(o => o.StartsWith("Renumber")) == 1 && relLast.Operations.Any(o => o.StartsWith("Renumber item USE.ZZ_OTHER")),
            "fix3: relabel the last item on 1,4,5 (written at 3): ZZ_OTHER renumbered so the order holds");
        Check((relLast.Program ?? "").Contains("ITEMNUM doesn't increase"), "fix3: read-back checks ITEMNUM increases in the menu's order");
        Dump("menu-gap-relabel.pcode", relLast.Program);
        Dump("menu-gap-append.pcode", appInq.Program);
        tables["PSMENUITEM"] = savedItems;
        var items = tables["PSMENUITEM"];
        items[0]["ITEMNUM"] = "2"; items[1]["ITEMNUM"] = "3"; // ZZ_COMP 2 (position 1), ZZ_OTHER 3 (position 2)
        var collide = Plan(menuPath, Synced, Synced + "  - item: ZZ_X3\n    label: X\n    component: ZZ_X\n");
        Show(collide, "add with a collision");
        string cop = collide.Program ?? "";
        Check(collide.CanApply && collide.Operations.Any(o => o.StartsWith("Renumber item USE.ZZ_OTHER")) && collide.Operations.Any(o => o.StartsWith("Renumber item USE.ZZ_COMP")) &&
              cop.Contains("When \"USE.ZZ_OTHER\"\n            SecSet(&row, \"Status\", 2);"), "ruling: append at position 3 over stored 2,3: both rows renumbered, by name in the program");
        Dump("menu-collide.pcode", cop);
        items[0]["ITEMNUM"] = "1"; items[1]["ITEMNUM"] = "2";
        Check(!(relabel.Program ?? "").Contains("Renumber") && !relabel.Operations.Any(o => o.StartsWith("Renumber")), "I2: a relabel in a menu numbered 1..n renumbers nothing");
        // I3: names outside [A-Z0-9_] are problems.
        var quoteBar = Plan(menuPath, Synced, Synced + "- bar: 'U\"SE'\n  label: X\n  items:\n  - item: ZZ_Q\n    label: Q\n    component: ZZ_X\n");
        Check(quoteBar.Problems.Any(p => p.Contains("A-Z")) && quoteBar.Program == null, "I3: a bar name with a quote is a problem");
        var spaceItem = Plan(menuPath, Synced, Synced + "  - item: ZZ Q\n    label: Q\n    component: ZZ_X\n");
        Check(spaceItem.Problems.Any(p => p.Contains("A-Z")) && spaceItem.Program == null, "I3: an item name with a space is a problem");
        var badComp = Plan(menuPath, Synced, Synced + "  - item: ZZ_Q\n    label: Q\n    component: 'ZZ\"X'\n");
        Check(badComp.Problems.Any(p => p.Contains("A-Z")) && badComp.Program == null, "I3: a component name with a quote is a problem");
        // M2: bar label holds 10; the bar-name fallback is checked too and used on the change path.
        var longBarLabel = Plan(menuPath, Synced, Synced.Replace("label: '&Use'", "label: '&Use it now!'"));
        Check(longBarLabel.Problems.Count >= 1, "M2: a bar label over 10 characters: a problem");
        var longBarName = Plan(menuPath, Synced, Synced + "- bar: LONGBARNAME1\n  items:\n  - item: ZZ_Q\n    label: Q\n    component: ZZ_X\n");
        Check(longBarName.Problems.Any(p => p.Contains("LONGBARNAME1")), "M2: a new bar with no label and a name over 10: a problem");
        var clearBarLabel = Plan(menuPath, Synced, Synced.Replace("  label: '&Use'\n", ""));
        Show(clearBarLabel, "clear bar label");
        Check(clearBarLabel.CanApply && (clearBarLabel.Program ?? "").Contains("\"BarLabel\", \"USE\""), "M2: a cleared bar label falls back to the bar name on the change path too");
        // M3: row key match trims.
        Check(rp.Contains("Upper(RTrim(SecGet(&row, \"BarName\")))"), "M3: the row key match RTrims");
        Dump("menu-flags.pcode", flags.Program);

        // ---- Final MINOR-2: a stored item's odd key (a quote) only reaches the program's ERR texts through Str().
        tables["PSAUTHITEM"] = new();
        tables["PSMENUITEM"].Add(R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ODD\"X", "PNLGRPNAME", "ZZ_OTHER", "MARKET", "GBL", "ITEMNUM", "3"));
        string oddItem = "  - item: 'ODD\"X'\n    label: Odd\n    type: component\n    component: ZZ_OTHER\n    market: GBL\n";
        var oddRemove = Plan(menuPath, Synced + oddItem, Synced);
        Show(oddRemove, "remove an odd stored item");
        string orp = oddRemove.Program ?? "";
        Check(oddRemove.CanApply && orp.Contains("\"USE.ODD\"\"X\"") && !orp.Contains("USE.ODD\"X"), "final MINOR-2: removing a stored item with a quote in its key: the key only appears through Str()");
        var oddKeep = Plan(menuPath, Synced + oddItem, Synced + oddItem + "  - item: ZZ_X\n    label: X\n    component: ZZ_X\n");
        Show(oddKeep, "add an item beside an odd stored one");
        string okp = oddKeep.Program ?? "";
        Check(!oddKeep.CanApply && oddKeep.Program == null && oddKeep.Problems.Any(p => p.Contains("A-Z")),
            "final MINOR-2: a kept odd item is refused by the file check, so the ITEMNUM check (now through Str() too) never names it raw");
        Dump("menu-odd.pcode", orp);

        return fails;
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
