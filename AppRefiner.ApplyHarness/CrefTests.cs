using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;

static class CrefTests
{
    const string Synced =
        "content_reference: ZZ_CREF\nportal: EMPLOYEE\nlabel: Demo Cref\ndescription: Demo content reference\nparent: ZZ_FOLDER\nsequence: 10\n" +
        "product: ZZP\ntemplate_name: DEFAULT_TEMPLATE\nowner_id: ZZ\n" +
        "security:\n  permission_lists:\n  - ALLPAGES\n" +
        "target:\n  type: component\n  menu: ZZ_MENU\n  component: ZZ_COMP\n  market: GBL\n  node: LOCAL_NODE\n  template: HTML\n  usage: TARG\n  storage: RMTE\n";

    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPRSMDEFN"] = new()
            {
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PORTAL_ROOT_OBJECT", "PORTAL_PRNTOBJNAME", "", "PORTAL_PRODUCT", "PT"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PT_PEOPLETOOLS", "PORTAL_PRNTOBJNAME", "PORTAL_ROOT_OBJECT", "PORTAL_PRODUCT", "PT"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "ZZ_FOLDER", "PORTAL_PRNTOBJNAME", "PT_PEOPLETOOLS", "PORTAL_PRODUCT", "ZZP"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "ZZ_FOLDER2", "PORTAL_PRNTOBJNAME", "PT_PEOPLETOOLS", "PORTAL_PRODUCT", ""),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_CREF", "PORTAL_PRNTOBJNAME", "ZZ_FOLDER", "PORTAL_LABEL", "Demo Cref",
                  "DESCR254", "Demo content reference", "PORTAL_SEQ_NUM", "10", "PORTAL_ISPUBLIC", "0", "PORTAL_CREF_URLT", "UPGE",
                  "PORTAL_URI_SEG1", "ZZ_MENU", "PORTAL_URI_SEG2", "ZZ_COMP", "PORTAL_URI_SEG3", "GBL", "PORTAL_URLTEXT", "c/ZZ_MENU.ZZ_COMP.GBL", "PORTAL_PRODUCT", "ZZP"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_TAKEN_GBL", "PORTAL_PRNTOBJNAME", "ZZ_FOLDER2", "PORTAL_LABEL", "Taken",
                  "PORTAL_SEQ_NUM", "5", "PORTAL_CREF_URLT", "UPGE",
                  "PORTAL_URI_SEG1", "ZZ_MENU", "PORTAL_URI_SEG2", "ZZ_TAKEN", "PORTAL_URI_SEG3", "GBL", "PORTAL_URLTEXT", "c/ZZ_MENU.ZZ_TAKEN.GBL"),
                // Same segments, another URL (a pslnkid link): not a duplicate.
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_LINKED", "PORTAL_PRNTOBJNAME", "ZZ_FOLDER2", "PORTAL_LABEL", "Linked",
                  "PORTAL_SEQ_NUM", "7", "PORTAL_CREF_URLT", "UPGE",
                  "PORTAL_URI_SEG1", "ZZ_MENU", "PORTAL_URI_SEG2", "ZZ_NEW", "PORTAL_URI_SEG3", "GBL", "PORTAL_URLTEXT", "c/ZZ_MENU.ZZ_NEW.GBL?pslnkid=X"),
                // Same segments, no URL text: free (the program's check agrees).
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_NOURL", "PORTAL_PRNTOBJNAME", "ZZ_FOLDER2", "PORTAL_LABEL", "No URL",
                  "PORTAL_SEQ_NUM", "8", "PORTAL_CREF_URLT", "UPGE",
                  "PORTAL_URI_SEG1", "ZZ_MENU", "PORTAL_URI_SEG2", "ZZ_EMPTYURL", "PORTAL_URI_SEG3", "GBL", "PORTAL_URLTEXT", ""),
            },
            ["PSPRSMPERM"] = new() { R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_CREF", "PORTAL_PERMNAME", "ALLPAGES", "PORTAL_PERMTYPE", "P") },
            ["PSPRSMSYSATTRVL"] = new(),
            ["PSPRSMATTRVAL"] = new(),
            ["PSPRSMSYSATTR"] = new() { R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "X", "PORTAL_ATTR_NAM", "PORTAL_HIDE_FROM_NAV") },
            ["PSMENUITEM"] = new()
            {
                R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_COMP", "PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL"),
                R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_NEW", "PNLGRPNAME", "ZZ_NEW", "MARKET", "GBL"),
                R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_TAKEN", "PNLGRPNAME", "ZZ_TAKEN", "MARKET", "GBL"),
                R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_EMPTYURL", "PNLGRPNAME", "ZZ_EMPTYURL", "MARKET", "GBL"),
            },
            ["PSPNLGRPDEFN"] = new()
            {
                R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL"), R("PNLGRPNAME", "ZZ_NEW", "MARKET", "GBL"), R("PNLGRPNAME", "ZZ_TAKEN", "MARKET", "GBL"),
                R("PNLGRPNAME", "ZZ_NOITEM", "MARKET", "GBL"), R("PNLGRPNAME", "ZZ_EMPTYURL", "MARKET", "GBL"),
            },
            ["PSMENUDEFN"] = new() { R("MENUNAME", "ZZ_MENU") },
            ["PSCLASSDEFN"] = new() { R("CLASSID", "ALLPAGES"), R("CLASSID", "ZZ_PL") },
            ["PSROLEDEFN"] = new() { R("ROLENAME", "ZZ Role") },
        };
        var db = FakeDb.Create(tables);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var type = new ContentReferenceChanges();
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
        bool NoWrites(string? p) => p != null && !p.Contains("INSERT") && !p.Contains("UPDATE PS") && !p.Contains("DELETE FROM");

        // ---- Paths, ownership, registration.
        string path = ContentReferenceChanges.PathFor("EMPLOYEE", new[] { "PT_PEOPLETOOLS", "ZZ_FOLDER" }, "ZZ_CREF");
        Check(path == "portal_registry/EMPLOYEE/PT_PEOPLETOOLS/ZZ_FOLDER/ZZ_CREF.yaml", "PathFor: portal_registry/EMPLOYEE/PT_PEOPLETOOLS/ZZ_FOLDER/ZZ_CREF.yaml");
        Check(type.Owns(path) && !type.Owns("portal_registry/EMPLOYEE/PT_PEOPLETOOLS/ZZ_FOLDER/_folder.yaml") && !type.Owns("portal_registry/EMPLOYEE.yaml")
              && !type.Owns("menus/ZZ_MENU/menu.yaml"), "Owns content reference files only (not _folder.yaml)");
        Check(type.ItemFor(path) is { } item && item.ObjectType == ProjectObjectType.PortalRegistry && item.Keys.Count == 3 && item.Keys[0].Value == "EMPLOYEE"
              && item.Keys[1].Value == "C" && item.Keys[2].Value == "ZZ_CREF", "ItemFor: a portal registry item keyed portal, C, object name");
        Check(ManagedDefinitions.For(path) is ContentReferenceChanges, "registered in ManagedDefinitions.All");
        Check(ManagedDefinitions.For("portal_registry/EMPLOYEE/PT_PEOPLETOOLS/ZZ_FOLDER/_folder.yaml") is PortalFolderChanges, "folders are the portal folder kind's (portal-folder task)");

        // ---- Create under an existing folder.
        string newPath = ContentReferenceChanges.PathFor("EMPLOYEE", new[] { "PT_PEOPLETOOLS", "ZZ_FOLDER" }, "ZZ_NEW_GBL");
        string created = "content_reference: ZZ_NEW_GBL\nportal: EMPLOYEE\nlabel: New Thing\ndescription: A new thing\n" +
                         "security:\n  permission_lists:\n  - ALLPAGES\n  roles:\n  - ZZ Role\n" +
                         "target:\n  type: component\n  menu: ZZ_MENU\n  component: ZZ_NEW\n";
        var create = Plan(newPath, null, created);
        Show(create, "create under an existing folder");
        Check(create.CanApply && create.Operations.Any(o => o.StartsWith("Create content reference EMPLOYEE/ZZ_NEW_GBL")), "create: op \"Create content reference EMPLOYEE/ZZ_NEW_GBL\"");
        string cp = create.Program ?? "";
        foreach (var (field, value) in new[] { ("PortalName", "\"EMPLOYEE\""), ("RefType", "\"C\""), ("ObjName", "\"ZZ_NEW_GBL\""), ("LanguageCd", "\"ENG\""),
                     ("PrntObjName", "\"ZZ_FOLDER\""), ("LabelName", "\"New Thing\""), ("Descr", "\"A new thing\""), ("CntPrvName", "\"LOCAL_NODE\""),
                     ("CrefUsageType", "\"TARG\""), ("CrefTemplateType", "\"HTML\""), ("CrefStorageType", "\"RMTE\""), ("CrefURLType", "\"UPGE\""),
                     ("TemplateName", "\"DEFAULT_TEMPLATE\""), ("EffectiveDate", "%Date"), ("CreationDate", "%Date"), ("OperID", "%OperatorId"),
                     ("Product", "\"ZZP\""), ("IsPublic", "0"), ("URISeg1", "\"ZZ_MENU\""), ("URISeg2", "\"ZZ_NEW\""), ("URISeg3", "\"GBL\""),
                     ("URLLogical", "\"c/ZZ_MENU.ZZ_NEW.GBL\""), ("IsVisible", "True") })
            Check(cp.Contains($"SecSet(&d, \"{field}\", {value});"), $"create program sets {field} = {value}");
        Check(cp.Contains("Append_Permission") && cp.Contains("\"PermName\", \"ALLPAGES\"") && cp.Contains("\"PermType\", \"P\"")
              && cp.Contains("\"PermName\", \"ZZ Role\"") && cp.Contains("\"PermType\", \"R\""), "create program: permission list (P) and role (R) rows");
        Check(cp.Contains("SaveNewDefn") && NoWrites(cp), "create program: SaveNewDefn, no SQL writes");
        int save = cp.IndexOf(".SaveNewDefn()", StringComparison.Ordinal);
        Check(save > 0 && cp.IndexOf("ArUrlUser(", cp.IndexOf("Function ArSaveCref", StringComparison.Ordinal), StringComparison.Ordinal) is int u && u > 0 && u < save
              && cp.IndexOf("PSMENUITEM", cp.IndexOf("Function ArSaveCref", StringComparison.Ordinal), StringComparison.Ordinal) < save,
            "create program: URL and menu item checks run before the save (it commits)");
        Check(cp.IndexOf("PORTAL_PRNTOBJNAME", save, StringComparison.Ordinal) > save, "create program: reads PSPRSMDEFN back after the save");
        Check(System.Text.RegularExpressions.Regex.Matches(cp, @"\.(SaveNewDefn|UpdateDefn)\(\)").Count == 1, "create program saves once");
        Dump("cref-create.pcode", cp);
        int fnStart = cp.IndexOf("Function ArSaveCref", StringComparison.Ordinal);
        Check(cp.IndexOf("SecCount2(\"PSPNLGRPDEFN\", \"PNLGRPNAME = :1 AND MARKET = :2\", \"ZZ_NEW\", \"GBL\")", fnStart, StringComparison.Ordinal) is int ci && ci > 0 && ci < save,
            "fix 6: create program checks the component (PSPNLGRPDEFN name+market) before the save");
        Check(cp.Contains("\"MENUNAME = :1 AND PNLGRPNAME = :2 AND (MARKET = 'GBL' OR MARKET = ' ')\""),
            "final MINOR-3: the menu item check takes a blank market for GBL (as planning does)");
        Check(cp.Contains("&saved = True;") && cp.IndexOf("&saved = True;", StringComparison.Ordinal) > save && cp.Contains("If &saved Then") && cp.Contains("saved (the save commits), but \" | &e.ToString()"),
            "fix 2: an exception after the save says the save committed");

        // Sequence default: after the folder's highest.
        Check(cp.Contains("\"SeqNum\", "), "create program sets SeqNum");

        // ---- Missing folder.
        var noFolder = Plan(ContentReferenceChanges.PathFor("EMPLOYEE", new[] { "PT_PEOPLETOOLS", "ZZ_NOPE" }, "ZZ_NEW_GBL"), null, created);
        Show(noFolder, "missing folder");
        Check(noFolder.Problems.Any(p => p.Contains("ZZ_NOPE")) && noFolder.Program == null, "create under a folder that doesn't exist: a problem naming it");
        // Folder exists but the file isn't under its chain.
        var wrongChain = Plan(ContentReferenceChanges.PathFor("EMPLOYEE", new[] { "ZZ_FOLDER" }, "ZZ_NEW_GBL"), null, created);
        Show(wrongChain, "folder in the wrong place");
        Check(wrongChain.Problems.Any(p => p.Contains("PT_PEOPLETOOLS/ZZ_FOLDER")) && wrongChain.Program == null, "file not under the folder's real path: a problem giving the path");
        var parentDisagrees = Plan(newPath, null, created + "parent: ZZ_FOLDER2\n");
        Check(parentDisagrees.Problems.Any(p => p.Contains("parent")), "parent: disagreeing with the file's folder: a problem");

        // ---- URL taken.
        var taken = Plan(newPath, null, created.Replace("component: ZZ_NEW", "component: ZZ_TAKEN"));
        Show(taken, "URL taken");
        Check(taken.Problems.Any(p => p.Contains("ZZ_TAKEN_GBL") && p.Contains("c/ZZ_MENU.ZZ_TAKEN.GBL")) && taken.Program == null, "URL already used: a problem naming the other content reference");
        Check(!create.Problems.Any(), "a cref with the same segments but another URL (pslnkid) isn't a duplicate");
        var emptyUrl = Plan(newPath, null, created.Replace("component: ZZ_NEW", "component: ZZ_EMPTYURL"));
        Show(emptyUrl, "same segments, empty URL text");
        Check(emptyUrl.CanApply, "fix 5: a row with the same segments and no URL text doesn't take the URL (as in the program)");
        // The taker is deleted by the agent's changes → waits on that file.
        string takenPath = ContentReferenceChanges.PathFor("EMPLOYEE", new[] { "PT_PEOPLETOOLS", "ZZ_FOLDER2" }, "ZZ_TAKEN_GBL");
        changed.Add(takenPath);
        var takenWait = Plan(newPath, null, created.Replace("component: ZZ_NEW", "component: ZZ_TAKEN"));
        Show(takenWait, "URL taken by a cref the agent deletes");
        Check(takenWait.Problems.Count == 0 && takenWait.Waiting.Any(w => w.SatisfiedBy == takenPath), "URL used by a cref the agent deletes: Waiting on that file");
        changed.Clear();

        // ---- No security.
        var noSec = Plan(newPath, null, created.Replace("security:\n  permission_lists:\n  - ALLPAGES\n  roles:\n  - ZZ Role\n", ""));
        Show(noSec, "no security");
        Check(noSec.Problems.Any(p => p.StartsWith("security")) && noSec.Program == null, "no security: a problem");
        var unknownPl = Plan(newPath, null, created.Replace("- ALLPAGES", "- ZZ_NOPL"));
        Check(unknownPl.Problems.Any(p => p.Contains("ZZ_NOPL")), "unknown permission list: a problem");
        string plPath = PermissionListSyncHandler.PathFor("ZZ_NEWPL");
        files[plPath] = "permission_list: ZZ_NEWPL\n"; changed.Add(plPath);
        var newPl = Plan(newPath, null, created.Replace("- ALLPAGES", "- ZZ_NEWPL"));
        Check(newPl.Problems.Count == 0 && newPl.Waiting.Any(w => w.SatisfiedBy == plPath), "permission list the agent creates: Waiting on it");
        changed.Clear(); files.Clear();

        // ---- Targets.
        var iscript = Plan(newPath, null, created.Replace("target:\n  type: component\n  menu: ZZ_MENU\n  component: ZZ_NEW\n", "target:\n  type: iscript\n  iscript: WEBLIB_X.F.FieldFormula.IScript_X\n"));
        Check(iscript.Problems.Any(p => p.Contains("WEBLIB_X.F.FieldFormula")) && iscript.Program == null, "create with an iScript target whose program doesn't exist: a problem (iScript targets are created now: IScriptTests)");
        var noItem = Plan(newPath, null, created.Replace("component: ZZ_NEW", "component: ZZ_NOITEM"));
        Show(noItem, "no menu item");
        Check(noItem.Problems.Any(p => p.Contains("ZZ_MENU") && p.Contains("ZZ_NOITEM")), "component no item of the menu opens: a problem");
        string menuPath = MenuChanges.PathFor("ZZ_MENU");
        files[menuPath] = "menu: ZZ_MENU\nlabel: M\nbars:\n- bar: USE\n  items:\n  - item: ZZ_NOITEM\n    label: X\n    component: ZZ_NOITEM\n";
        changed.Add(menuPath);
        var itemWait = Plan(newPath, null, created.Replace("component: ZZ_NEW", "component: ZZ_NOITEM"));
        Show(itemWait, "menu item from the agent's menu file");
        Check(itemWait.Problems.Count == 0 && itemWait.Waiting.Any(w => w.SatisfiedBy == menuPath) && !itemWait.CanApply, "menu item the agent's menu file adds: Waiting on menus/ZZ_MENU/menu.yaml");
        string compPath = ComponentSyncHandler.PathFor("ZZ_BRAND", "GBL");
        files[compPath] = "component: ZZ_BRAND\n"; changed.Add(compPath);
        files[menuPath] += "  - item: ZZ_BRAND\n    label: B\n    component: ZZ_BRAND\n";
        var compWait = Plan(newPath, null, created.Replace("component: ZZ_NEW", "component: ZZ_BRAND"));
        Show(compWait, "component from the agent's files");
        Check(compWait.Problems.Count == 0 && compWait.Waiting.Any(w => w.SatisfiedBy == compPath) && compWait.Waiting.Any(w => w.SatisfiedBy == menuPath),
            "new component and menu item from the agent's files: Waiting on both");
        changed.Clear(); files.Clear();
        var badName = Plan(ContentReferenceChanges.PathFor("EMPLOYEE", new[] { "PT_PEOPLETOOLS", "ZZ_FOLDER" }, "ZZ NEW"), null, created.Replace("ZZ_NEW_GBL", "ZZ NEW"));
        Check(badName.Problems.Any(p => p.Contains("A-Z")), "object name with a space: a problem");
        var exists = Plan(path, null, Synced);
        Check(exists.Problems.Any(p => p.Contains("already exists")), "create of an existing content reference (same place): a problem");

        // ---- Move: deleted under ZZ_FOLDER, added under ZZ_FOLDER2.
        string movedPath = ContentReferenceChanges.PathFor("EMPLOYEE", new[] { "PT_PEOPLETOOLS", "ZZ_FOLDER2" }, "ZZ_CREF");
        string movedText = Synced.Replace("parent: ZZ_FOLDER\n", "parent: ZZ_FOLDER2\n");
        files[movedPath] = movedText;
        changed.Add(movedPath); changed.Add(path);
        var moveAdd = Plan(movedPath, null, movedText);
        Show(moveAdd, "move: added file");
        Check(moveAdd.Action == ManagedAction.Update && moveAdd.CanApply && moveAdd.Operations.Count == 1 && moveAdd.Operations[0].Contains("ZZ_FOLDER2"),
            "move: the added file's plan is an Update with one op (move to ZZ_FOLDER2)");
        string mp = moveAdd.Program ?? "";
        Check(mp.Contains("GetDefnToUpdate") && !mp.Contains("GetDefn(") && mp.Contains("SecSet(&d, \"PrntObjName\", \"ZZ_FOLDER2\")") && !mp.Contains("CreateDefn")
              && !mp.Contains("\"LabelName\"") && !mp.Contains("Append_Permission") && NoWrites(mp), "move program: GetDefnToUpdate, sets only PrntObjName");
        Check(mp.Contains("PORTAL_PRNTOBJNAME = :3") || mp.Contains("PORTAL_PRNTOBJNAME"), "move program reads the parent back");
        Dump("cref-move.pcode", mp);
        var moveDel = Plan(path, Synced, null);
        Show(moveDel, "move: deleted file");
        Check(moveDel.NothingToDo && moveDel.Warnings.Any(w => w.Contains("moved to " + movedPath)), "move: the deleted file's plan is NothingToDo, \"moved to <path>\"");
        var moveEdit = Plan(movedPath, null, movedText.Replace("label: Demo Cref", "label: Demo Moved"));
        Show(moveEdit, "move + relabel");
        Check(moveEdit.CanApply && moveEdit.Operations.Count == 2 && (moveEdit.Program ?? "").Contains("\"LabelName\", \"Demo Moved\""), "move with a relabel: both applied (compared with the database)");
        changed.Remove(path);
        var notMove = Plan(movedPath, null, movedText);
        Show(notMove, "added file for an existing cref elsewhere (old file kept)");
        Check(notMove.Problems.Any(p => p.Contains(path)), "added file for a cref that exists elsewhere (old file not deleted): a problem naming its file");
        changed.Clear(); files.Clear();

        // ---- Update.
        string upd = Synced.Replace("label: Demo Cref", "label: Demo Two").Replace("sequence: 10", "sequence: 20")
            .Replace("  - ALLPAGES\n", "  - ZZ_PL\n  roles:\n  - ZZ Role\n") + "hidden: true\nattributes:\n  KEYWORD: demo\n";
        var update = Plan(path, Synced, upd);
        Show(update, "update");
        string up = update.Program ?? "";
        Check(update.CanApply && update.Action == ManagedAction.Update, "update: applyable");
        Check(up.Contains("GetDefnToUpdate") && !up.Contains("GetDefn(") && up.Contains("UpdateDefn") && !up.Contains("CreateDefn"), "update program: GetDefnToUpdate + UpdateDefn");
        Check(up.Contains("\"LabelName\", \"Demo Two\"") && up.Contains("\"SeqNum\", 20") && !up.Contains("\"Descr\""), "update program: changed keys only");
        Check(up.Contains("Delete_Permission") && up.Contains("\"PermName\", \"ZZ_PL\"") && up.Contains("\"PermName\", \"ZZ Role\""), "update program: permission rows removed and added");
        Check(up.Contains("Append_SysAttr") && up.Contains("\"PORTAL_HIDE_FROM_NAV\"") && up.Contains("\"IsVisible\", False"), "hidden: PORTAL_HIDE_FROM_NAV system attribute and IsVisible False");
        Check(up.Contains("Append_Attr(") && up.Contains("\"KEYWORD\"") && up.Contains("\"demo\""), "attribute KEYWORD: a user attribute row");
        Check(NoWrites(up) && System.Text.RegularExpressions.Regex.Matches(up, @"\.(SaveNewDefn|UpdateDefn)\(\)").Count == 1, "update program: one save, no SQL writes");
        Check(up.Contains("PSPRSMPERM") && up.Contains("PSPRSMSYSATTRVL") && up.Contains("PSPRSMATTRVAL"), "update program reads back permissions and attributes");
        Dump("cref-update.pcode", up);
        var unhide = Plan(path, Synced + "attributes:\n  PORTAL_HIDE_FROM_NAV: TRUE\n", Synced);
        tables["PSPRSMSYSATTRVL"].Add(R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_CREF", "PORTAL_ATTR_NAM", "PORTAL_HIDE_FROM_NAV", "PORTAL_ATTR_VAL", "TRUE"));
        unhide = Plan(path, Synced + "attributes:\n  PORTAL_HIDE_FROM_NAV: TRUE\n", Synced);
        Show(unhide, "unhide");
        Check(unhide.CanApply && (unhide.Program ?? "").Contains("Delete_SysAttr") && (unhide.Program ?? "").Contains("\"IsVisible\", True"), "unhide: system attribute removed, IsVisible True");
        Dump("cref-unhide.pcode", unhide.Program);
        tables["PSPRSMSYSATTRVL"].Clear();
        var same = Plan(path, Synced, Synced);
        Check(same.NothingToDo, "unchanged file: NothingToDo");
        var noSecUpd = Plan(path, Synced, Synced.Replace("security:\n  permission_lists:\n  - ALLPAGES\n", ""));
        Check(noSecUpd.Problems.Any(p => p.StartsWith("security")), "update removing all security: a problem");
        var parentEdit = Plan(path, Synced, Synced.Replace("parent: ZZ_FOLDER\n", "parent: ZZ_FOLDER2\n"));
        Check(parentEdit.Problems.Any(p => p.Contains("parent")), "editing parent: without moving the file: a problem");
        var readOnly = Plan(path, Synced, Synced.Replace("owner_id: ZZ", "owner_id: XX"));
        Check(readOnly.Problems.Any(p => p.Contains("owner_id")), "read-only owner_id edited: a problem");
        var retarget = Plan(path, Synced, Synced.Replace("component: ZZ_COMP", "component: ZZ_NEW"));
        Show(retarget, "retarget");
        Check(retarget.CanApply && (retarget.Program ?? "").Contains("\"URLLogical\", \"c/ZZ_MENU.ZZ_NEW.GBL\"") && (retarget.Program ?? "").Contains("ArUrlUser("),
            "target change: URI segments + URLLogical, URL checked in the program too");
        var retargetTaken = Plan(path, Synced, Synced.Replace("component: ZZ_COMP", "component: ZZ_TAKEN"));
        Check(retargetTaken.Problems.Any(p => p.Contains("ZZ_TAKEN_GBL")), "target change onto a used URL: a problem");

        Check(up.IndexOf("&saved = True;", StringComparison.Ordinal) > up.IndexOf(".UpdateDefn()", StringComparison.Ordinal) && up.Contains("If &saved Then"),
            "fix 2: update program: &saved set after UpdateDefn and used in the catch");
        var blankLabel = Plan(path, Synced, Synced.Replace("label: Demo Cref\n", "label: ''\n"));
        Check(blankLabel.Problems.Any(p => p.StartsWith("label")), "fix 7: blanking the label on an update: a problem");
        tables["PSPRSMATTRVAL"].Add(R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_CREF", "PORTAL_ATTR_NAM", "ODD\"X", "PORTAL_ATTR_VAL", "v"));
        string oddSynced = Synced + "attributes:\n  'ODD\"X': v\n";
        var oddKeep = Plan(path, oddSynced, oddSynced.Replace("label: Demo Cref", "label: Demo Odd"));
        Show(oddKeep, "relabel with an odd synced attribute name");
        Check(oddKeep.CanApply, "fix 4: an odd existing attribute name doesn't block other edits");
        var oddRemove = Plan(path, oddSynced, Synced);
        Show(oddRemove, "remove the odd attribute");
        string op = oddRemove.Program ?? "";
        Check(oddRemove.CanApply && op.Contains("\"ODD\"\"X\"") && !op.Contains("has ODD\"X"), "fix 3: a removed attribute's name is escaped in the program");
        Dump("cref-oddremove.pcode", op);
        var oddAdd = Plan(path, Synced, Synced + "attributes:\n  'BAD X': v\n");
        Check(oddAdd.Problems.Any(p => p.Contains("A-Z")), "fix 4: a new attribute name outside A-Z, 0-9, _ is still a problem");
        tables["PSPRSMATTRVAL"].Clear();

        // ---- Delete.
        string staleCopy = ContentReferenceChanges.PathFor("EMPLOYEE", new[] { "PT_PEOPLETOOLS", "ZZ_FOLDER2" }, "ZZ_CREF");
        files[staleCopy] = Synced;
        var staleDel = Plan(path, Synced, null);
        Show(staleDel, "delete with an unchanged same-named file elsewhere");
        Check(staleDel.CanApply && staleDel.Operations.Any(o => o.StartsWith("Delete content reference")), "fix 1: an unchanged same-named file elsewhere isn't a move: the delete applies");
        files.Clear();
        var del = Plan(path, Synced, null);
        Show(del, "delete");
        string dp = del.Program ?? "";
        Check(del.CanApply && dp.Contains("DeleteDefn(create %metadata:Key(98, \"EMPLOYEE\", 100, \"C\", 101, \"ZZ_CREF\"))") && NoWrites(dp), "delete: DeleteDefn Key(98, portal, 100, C, 101, name)");
        Dump("cref-delete.pcode", dp);
        Check(dp.IndexOf("&saved = True;", StringComparison.Ordinal) > dp.IndexOf(".DeleteDefn(", StringComparison.Ordinal) && dp.Contains("If &saved Then"),
            "fix 2: delete program: an exception after DeleteDefn says it may have committed");
        Check(dp.Contains("ERR: saved (the save commits), but content reference EMPLOYEE/ZZ_CREF is still in PSPRSMDEFN")
              && dp.Contains("ERR: saved (the save commits), but PSPRSMPERM still has rows for EMPLOYEE/ZZ_CREF"),
            "task 9 fix 2: delete: read-back failures after DeleteDefn carry the saved marker");
        var gone = Plan(ContentReferenceChanges.PathFor("EMPLOYEE", new[] { "PT_PEOPLETOOLS", "ZZ_FOLDER" }, "ZZ_GONE"), Synced.Replace("ZZ_CREF", "ZZ_GONE"), null);
        Check(gone.NothingToDo, "delete of a content reference already gone: nothing to do");
        var elsewhere = Plan(ContentReferenceChanges.PathFor("EMPLOYEE", new[] { "PT_PEOPLETOOLS", "ZZ_FOLDER2" }, "ZZ_CREF"), Synced, null);
        Check(elsewhere.NothingToDo && elsewhere.Program == null, "delete of a file whose cref now lives in another folder: nothing deleted");
        return fails;
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
