using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync;

// Portal folders from _folder.yaml: create, update, delete (PortalFolderChanges), and content references waiting on the agent's new folder.
static class PortalFolderChangesTests
{
    const string Base = "portal_registry/EMPLOYEE/PT_PEOPLETOOLS/";

    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        Console.WriteLine("==== PortalFolderChangesTests");
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPRSMDEFN"] = new()
            {
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PORTAL_ROOT_OBJECT", "PORTAL_PRNTOBJNAME", "", "PORTAL_PRODUCT", "PT"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PT_PEOPLETOOLS", "PORTAL_PRNTOBJNAME", "PORTAL_ROOT_OBJECT", "PORTAL_PRODUCT", "PT", "PORTAL_SEQ_NUM", "9955",
                  "PORTAL_ISPUBLIC", "1"),
                // Author access only (PORTAL_ISPUBLIC 2, as 1,646 delivered folders): public: isn't changed on it.
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "ZZ_AUTH", "PORTAL_PRNTOBJNAME", "PT_PEOPLETOOLS", "PORTAL_LABEL", "Auth",
                  "PORTAL_SEQ_NUM", "60", "PORTAL_ISPUBLIC", "2"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "ZZ_FOLDER", "PORTAL_PRNTOBJNAME", "PT_PEOPLETOOLS", "PORTAL_PRODUCT", "ZZP",
                  "PORTAL_LABEL", "ZZ Folder", "DESCR254", "ZZ folder", "PORTAL_SEQ_NUM", "40", "PORTAL_ISPUBLIC", "0"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_CREF", "PORTAL_PRNTOBJNAME", "ZZ_FOLDER", "PORTAL_LABEL", "Cref"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "ZZ_SUB", "PORTAL_PRNTOBJNAME", "ZZ_FOLDER", "PORTAL_LABEL", "Sub"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "ZZ_EMPTY", "PORTAL_PRNTOBJNAME", "PT_PEOPLETOOLS", "PORTAL_LABEL", "Empty",
                  "PORTAL_SEQ_NUM", "50", "PORTAL_ISPUBLIC", "1"),
            },
            ["PSPRSMPERM"] = new()
            {
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "ZZ_FOLDER", "PORTAL_PERMNAME", "ALLPAGES", "PORTAL_PERMTYPE", "P"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "ZZ_AUTH", "PORTAL_PERMNAME", "ALLPAGES", "PORTAL_PERMTYPE", "P"),
            },
            ["PSPRSMSYSATTRVL"] = new(),
            ["PSPRSMATTRVAL"] = new() { R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "ZZ_FOLDER", "PORTAL_ATTR_NAM", "ZZ_NOTE", "PORTAL_ATTR_VAL", "one") },
            ["PSPRSMSYSATTR"] = new() { R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "X", "PORTAL_ATTR_NAM", "PORTAL_HIDE_FROM_NAV") },
            ["PSCLASSDEFN"] = new() { R("CLASSID", "ALLPAGES"), R("CLASSID", "ZZ_PL") },
            ["PSROLEDEFN"] = new() { R("ROLENAME", "ZZ Role") },
            ["PSMENUITEM"] = new() { R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_NEW", "PNLGRPNAME", "ZZ_NEW", "MARKET", "GBL") },
            ["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "ZZ_NEW", "MARKET", "GBL") },
        };
        var db = FakeDb.Create(tables);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var type = new PortalFolderChanges();
        ManagedContext Ctx(string path, string? before, string? after) =>
            new(path, before, after, db, p => files.TryGetValue(p, out var t) ? t : null, p => changed.Contains(p),
                folder => files.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList());
        ManagedPlan Plan(string path, string? before, string? after) => type.Plan(Ctx(path, before, after));
        void Show(ManagedPlan p, string title)
        {
            Console.WriteLine($"---- {title}: {p.Action} canApply={p.CanApply} nothing={p.NothingToDo}");
            foreach (var x in p.Problems) Console.WriteLine("  problem: " + x);
            foreach (var x in p.Waiting) Console.WriteLine($"  waiting: {x.Message} [{x.SatisfiedBy}]");
            foreach (var x in p.Warnings) Console.WriteLine("  warning: " + x);
            foreach (var x in p.Operations) Console.WriteLine("  op: " + x);
        }
        void Dump(string file, string? program) => File.WriteAllText(Path.Combine(AppContext.BaseDirectory, file), program ?? "");
        bool NoWrites(string? p) => p != null && !p.Contains("INSERT") && !p.Contains("UPDATE PS") && !p.Contains("DELETE FROM");
        void Reset() { files.Clear(); changed.Clear(); }

        // ---- Paths, ownership, registration.
        string path = PortalFolderChanges.PathFor("EMPLOYEE", new[] { "PT_PEOPLETOOLS" }, "ZZ_FOLDER");
        Check(path == Base + "ZZ_FOLDER/_folder.yaml", "PathFor: portal_registry/EMPLOYEE/PT_PEOPLETOOLS/ZZ_FOLDER/_folder.yaml");
        Check(type.Owns(path) && !type.Owns(Base + "ZZ_FOLDER/ZZ_CREF.yaml") && !type.Owns("portal_registry/EMPLOYEE/_folder.yaml") && !type.Owns("menus/X/menu.yaml"),
            "Owns _folder.yaml in a folder's directory only");
        Check(PortalFolderChanges.Parse(path) is { } pp && pp.Portal == "EMPLOYEE" && pp.Name == "ZZ_FOLDER" && pp.Parents.SequenceEqual(new[] { "PT_PEOPLETOOLS" }),
            "Parse: portal, parents below the root, name");
        Check(type.ItemFor(path) is { } item && item.Keys.Count == 3 && item.Keys[1].Value == "F" && item.Keys[2].Value == "ZZ_FOLDER", "ItemFor: portal, F, name");
        Check(ManagedDefinitions.For(path) is PortalFolderChanges && type.SelfCommits, "registered in ManagedDefinitions.All; self-commits");
        Check(ManagedDefinitions.For(Base + "ZZ_FOLDER/ZZ_CREF.yaml") is ContentReferenceChanges, "a content reference file is still the content reference kind's");
        Check(PortalFolderChanges.FileIn(Base + "ZZ_NEWF/ZZ_X.yaml") == Base + "ZZ_NEWF/_folder.yaml", "FileIn: the _folder.yaml next to a file");

        // ---- Create under an existing folder.
        string newPath = Base + "ZZ_FOLDER/ZZ_PF_NEW/_folder.yaml";
        string created = "folder: ZZ_PF_NEW\nportal: EMPLOYEE\nlabel: New Folder\ndescription: A new folder\nsecurity:\n  permission_lists:\n  - ALLPAGES\n  roles:\n  - ZZ Role\n";
        var create = Plan(newPath, null, created);
        Show(create, "create");
        Check(create.CanApply && create.Operations.Any(o => o.StartsWith("Create portal folder EMPLOYEE/ZZ_PF_NEW in folder ZZ_FOLDER (product ZZP)")),
            "create: op names the folder, its parent and the parent's product");
        string cp = create.Program ?? "";
        foreach (var (field, value) in new[] { ("PortalName", "\"EMPLOYEE\""), ("RefType", "\"F\""), ("ObjName", "\"ZZ_PF_NEW\""), ("LanguageCd", "\"ENG\""),
                     ("PrntObjName", "\"ZZ_FOLDER\""), ("LabelName", "\"New Folder\""), ("Descr", "\"A new folder\""), ("EffectiveDate", "%Date"),
                     ("CreationDate", "%Date"), ("OperID", "%OperatorId"), ("Product", "\"ZZP\""), ("IsPublic", "0"), ("IsVisible", "True"), ("SeqNum", "1") })
            Check(cp.Contains($"SecSet(&d, \"{field}\", {value});"), $"create program sets {field} = {value}");
        Check(!cp.Contains("CrefURLType") && !cp.Contains("URLLogical"), "create program: no content reference target fields");
        Check(cp.Contains("\"PermName\", \"ALLPAGES\"") && cp.Contains("\"PermName\", \"ZZ Role\"") && cp.Contains("\"PermType\", \"R\""), "create program: security rows");
        int save = cp.IndexOf(".SaveNewDefn()", StringComparison.Ordinal);
        int fn = cp.IndexOf("Function ArSaveFolder", StringComparison.Ordinal);
        Check(save > 0 && cp.IndexOf("ArFolderCount(\"EMPLOYEE\", \"ZZ_FOLDER\"", fn, StringComparison.Ordinal) is int pc && pc > 0 && pc < save
              && cp.IndexOf("PSCLASSDEFN", fn, StringComparison.Ordinal) is int ci && ci >= 0 && ci < save, "create program: parent and security checks before the save");
        Check(cp.IndexOf("PORTAL_REFTYPE = 'C' AND PORTAL_OBJNAME = :2", fn, StringComparison.Ordinal) is int cn && cn >= 0 && cn < save,
            "review 6: create program re-checks the content reference name clash before the save");
        Check(cp.Contains("already exists (nothing was saved)"), "review 6: pre-save ERR texts say nothing was saved");
        Check(System.Text.RegularExpressions.Regex.Matches(cp, @"\.(SaveNewDefn|UpdateDefn)\(\)").Count == 1 && NoWrites(cp), "create program: one save, no SQL writes");
        Check(cp.IndexOf("PORTAL_PRNTOBJNAME", save, StringComparison.Ordinal) > save && cp.IndexOf("ArFolderPermCount", save, StringComparison.Ordinal) > save,
            "create program: reads PSPRSMDEFN and PSPRSMPERM back after the save");
        Check(cp.Contains("&saved = True;") && cp.Contains("If &saved Then"), "an exception after the save says the save committed");
        Dump("pf-create.pcode", cp);

        // Top level: under the root folder.
        var top = Plan("portal_registry/EMPLOYEE/ZZ_PF_TOP/_folder.yaml", null, created.Replace("ZZ_PF_NEW", "ZZ_PF_TOP"));
        Show(top, "create at the top level");
        Check(top.CanApply && (top.Program ?? "").Contains("SecSet(&d, \"PrntObjName\", \"PORTAL_ROOT_OBJECT\");") && (top.Program ?? "").Contains("\"Product\", \"PT\""),
            "a folder right under the portal goes in PORTAL_ROOT_OBJECT");

        // Public instead of security.
        var pub = Plan(newPath, null, "folder: ZZ_PF_NEW\nportal: EMPLOYEE\nlabel: New Folder\npublic: true\n");
        Check(pub.CanApply && (pub.Program ?? "").Contains("SecSet(&d, \"IsPublic\", 1);") && (pub.Program ?? "").Contains("\"Descr\", \"New Folder\""),
            "public: true without security is fine; description defaults to the label");
        var noSec = Plan(newPath, null, "folder: ZZ_PF_NEW\nportal: EMPLOYEE\nlabel: New Folder\n");
        Show(noSec, "no security");
        Check(noSec.Problems.Any(p => p.StartsWith("security:")) && noSec.Program == null, "no security and not public: refused (only administrators would see it)");
        var noLabel = Plan(newPath, null, "folder: ZZ_PF_NEW\nportal: EMPLOYEE\npublic: true\n");
        Check(noLabel.Problems.Any(p => p.StartsWith("label:")), "a new folder needs a label");
        var mismatch = Plan(newPath, null, created.Replace("folder: ZZ_PF_NEW", "folder: ZZ_OTHER"));
        Check(mismatch.Problems.Any(p => p.StartsWith("folder:")), "folder: disagreeing with the directory: a problem");
        var badParent = Plan(newPath, null, created + "parent: PT_PEOPLETOOLS\n");
        Check(badParent.Problems.Any(p => p.StartsWith("parent:")), "parent: disagreeing with the directory: a problem");
        var wrongChain = Plan("portal_registry/EMPLOYEE/ZZ_FOLDER/ZZ_PF_NEW/_folder.yaml", null, created);
        Show(wrongChain, "parent in the wrong place");
        Check(wrongChain.Problems.Any(p => p.Contains("directory is " + Base + "ZZ_FOLDER:") && p.Contains(Base + "ZZ_FOLDER/ZZ_PF_NEW/_folder.yaml")), "parent folder's real place: a problem giving the path");
        var exists = Plan(Base + "ZZ_FOLDER/_folder.yaml", null, "folder: ZZ_FOLDER\nportal: EMPLOYEE\nlabel: X\npublic: true\n");
        Check(exists.Problems.Any(p => p.Contains("already exists")), "create of an existing folder: refused");
        var crefName = Plan(Base + "ZZ_FOLDER/ZZ_CREF/_folder.yaml", null, "folder: ZZ_CREF\nportal: EMPLOYEE\nlabel: X\npublic: true\n");
        Check(crefName.Problems.Any(p => p.Contains("content reference named ZZ_CREF")), "a name a content reference has: refused");
        var cascade = Plan(newPath, null, created.Replace("  roles:", "  cascade: true\n  roles:"));
        Check(cascade.CanApply && cascade.Warnings.Any(w => w.Contains("cascade")), "security: cascade on a new folder: a warning, not applied");
        var hidden = Plan(newPath, null, created + "hidden: true\n");
        Check(hidden.CanApply && (hidden.Program ?? "").Contains("\"IsVisible\", False") && (hidden.Program ?? "").Contains("Append_SysAttr") && (hidden.Program ?? "").Contains("PORTAL_HIDE_FROM_NAV"),
            "hidden: true: IsVisible False and the PORTAL_HIDE_FROM_NAV system attribute");
        var badPerm = Plan(newPath, null, created.Replace("ALLPAGES", "ZZ_NOPE_PL"));
        Check(badPerm.Problems.Any(p => p.Contains("ZZ_NOPE_PL")), "a permission list that doesn't exist: a problem");

        // ---- Parent the agent creates: waits on its file.
        Reset();
        string parentPath = Base + "ZZ_FOLDER/ZZ_PF_PARENT/_folder.yaml";
        string childPath = Base + "ZZ_FOLDER/ZZ_PF_PARENT/ZZ_PF_CHILD/_folder.yaml";
        files[parentPath] = "folder: ZZ_PF_PARENT\nportal: EMPLOYEE\nlabel: Parent\npublic: true\n";
        changed.Add(parentPath);
        var child = Plan(childPath, null, "folder: ZZ_PF_CHILD\nportal: EMPLOYEE\nlabel: Child\npublic: true\n");
        Show(child, "child of the agent's new folder");
        Check(child.Problems.Count == 0 && child.Waiting.Any(w => w.SatisfiedBy == parentPath) && child.Program == null && child.Operations.Count > 0,
            "a folder under the agent's new folder waits on that _folder.yaml");
        Reset();
        var orphan = Plan(childPath, null, "folder: ZZ_PF_CHILD\nportal: EMPLOYEE\nlabel: Child\npublic: true\n");
        Check(orphan.Problems.Any(p => p.Contains("ZZ_PF_PARENT") && p.Contains(parentPath)), "a parent that doesn't exist and isn't the agent's: a problem naming its file");

        // ---- Content reference in the agent's new folder.
        var crefs = new ContentReferenceChanges();
        string crefPath = Base + "ZZ_FOLDER/ZZ_PF_PARENT/ZZ_PF_CREF.yaml";
        string crefYaml = "content_reference: ZZ_PF_CREF\nportal: EMPLOYEE\nlabel: C\nsecurity:\n  permission_lists:\n  - ALLPAGES\ntarget:\n  type: component\n  menu: ZZ_MENU\n  component: ZZ_NEW\n";
        files[parentPath] = "folder: ZZ_PF_PARENT\nportal: EMPLOYEE\nlabel: Parent\npublic: true\n";
        changed.Add(parentPath);
        var crefWait = crefs.Plan(Ctx(crefPath, null, crefYaml));
        Show(crefWait, "cref in the agent's new folder");
        Check(crefWait.Problems.Count == 0 && crefWait.Waiting.Any(w => w.SatisfiedBy == parentPath) && crefWait.Program == null,
            "a content reference in the agent's new folder waits on its _folder.yaml");
        Reset();
        var crefNo = crefs.Plan(Ctx(crefPath, null, crefYaml));
        Check(crefNo.Problems.Any(p => p.Contains("ZZ_PF_PARENT") && p.Contains(parentPath)), "without that file: a problem naming the folder file to create");

        // ---- Update.
        string folderPath = Base + "ZZ_FOLDER/_folder.yaml";
        string synced = "folder: ZZ_FOLDER\nportal: EMPLOYEE\nlabel: ZZ Folder\ndescription: ZZ folder\nparent: PT_PEOPLETOOLS\nsequence: 40\nproduct: ZZP\n" +
                        "security:\n  permission_lists:\n  - ALLPAGES\nattributes:\n  ZZ_NOTE: one\n";
        var same = Plan(folderPath, synced, synced);
        Check(same.NothingToDo, "unchanged file: nothing to do");
        string edited = synced.Replace("label: ZZ Folder", "label: ZZ Folder Two").Replace("sequence: 40", "sequence: 45")
            .Replace("  - ALLPAGES\n", "  - ZZ_PL\n").Replace("ZZ_NOTE: one", "ZZ_NOTE: two");
        var update = Plan(folderPath, synced, edited);
        Show(update, "update");
        string up = update.Program ?? "";
        Check(update.CanApply && up.Contains("GetDefnToUpdate(create %metadata:Key(98, \"EMPLOYEE\", 100, \"F\", 101, \"ZZ_FOLDER\"))")
              && up.Contains("SecSet(&d, \"LabelName\", \"ZZ Folder Two\");") && up.Contains("SecSet(&d, \"SeqNum\", 45);") && !up.Contains("\"PrntObjName\""),
            "update: label and sequence on GetDefnToUpdate (F key), parent untouched");
        Check(up.Contains("Delete_Permission") && up.Contains("\"PermName\", \"ZZ_PL\"") && up.Contains("Delete_Attr(&i)") && up.Contains("\"AttrValue\", \"two\""),
            "update: security row swapped, attribute value replaced");
        Check(up.Contains("ArFolderPermCount(\"EMPLOYEE\", \"ZZ_FOLDER\", \"ALLPAGES\", \"P\") > 0") && up.Contains("UpdateDefn()"), "update: read-back of the removed permission");
        Dump("pf-update.pcode", up);
        var moveParent = Plan(folderPath, synced, synced.Replace("parent: PT_PEOPLETOOLS", "parent: PORTAL_ROOT_OBJECT"));
        Check(moveParent.Problems.Any(p => p.StartsWith("parent:")) && moveParent.Program == null, "parent: changed: refused (folders aren't moved)");
        var product = Plan(folderPath, synced, synced.Replace("product: ZZP", "product: PT"));
        Check(product.Problems.Any(p => p.StartsWith("product:")), "product: read-only on an update");
        var dropAll = Plan(folderPath, synced, synced.Replace("security:\n  permission_lists:\n  - ALLPAGES\n", ""));
        Check(dropAll.Problems.Any(p => p.StartsWith("security:")), "removing every security row of a non-public folder: refused");
        var root = Plan("portal_registry/EMPLOYEE/PORTAL_ROOT_OBJECT/_folder.yaml", "folder: PORTAL_ROOT_OBJECT\nportal: EMPLOYEE\nlabel: Root\n", "folder: PORTAL_ROOT_OBJECT\nportal: EMPLOYEE\nlabel: Root 2\n");
        Check(root.Problems.Any(p => p.Contains("root folder")), "the root folder isn't changed");

        // ---- Delete.
        Reset();
        var delEmpty = Plan(Base + "ZZ_EMPTY/_folder.yaml", "folder: ZZ_EMPTY\nportal: EMPLOYEE\nlabel: Empty\npublic: true\n", null);
        Show(delEmpty, "delete an empty folder");
        string dp = delEmpty.Program ?? "";
        Check(delEmpty.CanApply && delEmpty.Operations.Contains("Delete portal folder EMPLOYEE/ZZ_EMPTY")
              && dp.Contains("DeleteDefn(create %metadata:Key(98, \"EMPLOYEE\", 100, \"F\", 101, \"ZZ_EMPTY\"))"), "delete: DeleteDefn on the F key");
        int del = dp.IndexOf("DeleteDefn(", StringComparison.Ordinal);
        Check(dp.IndexOf("ArFolderChildren(\"EMPLOYEE\", \"ZZ_EMPTY\")", dp.IndexOf("Function ArDeleteFolder", StringComparison.Ordinal), StringComparison.Ordinal) is int cc && cc > 0 && cc < del
              && NoWrites(dp), "delete program: checks the folder is empty before DeleteDefn; no SQL writes");
        Dump("pf-delete.pcode", dp);
        var delFull = Plan(folderPath, synced, null);
        Show(delFull, "delete a folder with children");
        Check(delFull.Problems.Any(p => p.Contains("content reference ZZ_CREF") && p.Contains("folder ZZ_SUB")) && delFull.Program == null,
            "delete while children stay: refused, naming them");
        string crefFile = ContentReferenceChanges.PathFor("EMPLOYEE", new[] { "PT_PEOPLETOOLS", "ZZ_FOLDER" }, "ZZ_CREF");
        string subFile = PortalFolderChanges.PathFor("EMPLOYEE", new[] { "PT_PEOPLETOOLS", "ZZ_FOLDER" }, "ZZ_SUB");
        changed.Add(crefFile);
        changed.Add(subFile);
        var delWait = Plan(folderPath, synced, null);
        Show(delWait, "delete with the children deleted too");
        Check(delWait.Problems.Count == 0 && delWait.Waiting.Any(w => w.SatisfiedBy == crefFile) && delWait.Waiting.Any(w => w.SatisfiedBy == subFile) && delWait.Program == null,
            "delete waits on the agent's deletes of its children");
        // A content reference moved out: wait on the file that moves it.
        string movedTo = ContentReferenceChanges.PathFor("EMPLOYEE", new[] { "PT_PEOPLETOOLS", "ZZ_EMPTY" }, "ZZ_CREF");
        files[movedTo] = "content_reference: ZZ_CREF\n";
        changed.Add(movedTo);
        var delMove = Plan(folderPath, synced, null);
        Check(delMove.Waiting.Any(w => w.SatisfiedBy == movedTo) && !delMove.Waiting.Any(w => w.SatisfiedBy == crefFile), "a content reference moved out: waits on its new file");
        // A folder directory moved: refused.
        Reset();
        string movedFolder = "portal_registry/EMPLOYEE/ZZ_EMPTY/_folder.yaml";
        files[movedFolder] = "folder: ZZ_EMPTY\nportal: EMPLOYEE\nlabel: Empty\npublic: true\n";
        changed.Add(movedFolder);
        changed.Add(Base + "ZZ_EMPTY/_folder.yaml");
        var moveDel = Plan(Base + "ZZ_EMPTY/_folder.yaml", "folder: ZZ_EMPTY\nportal: EMPLOYEE\nlabel: Empty\npublic: true\n", null);
        var moveAdd = Plan(movedFolder, null, files[movedFolder]);
        Show(moveAdd, "folder moved");
        Check(moveDel.Problems.Any(p => p.Contains("aren't moved")) && moveAdd.Problems.Any(p => p.Contains("aren't moved")), "a moved folder directory: both sides refused");
        Reset();
        var gone = Plan(Base + "ZZ_GONE/_folder.yaml", "folder: ZZ_GONE\nportal: EMPLOYEE\nlabel: Gone\n", null);
        Check(gone.NothingToDo, "delete of a folder that's already gone: nothing to do");

        // A folder's delete settles no other file of its directory (its children's files settle with their own applies).
        Check(!ManagedApplier.SettlesWithDelete(delEmpty, Base + "ZZ_EMPTY/_folder.yaml", Base + "ZZ_EMPTY/ZZ_X.yaml")
              && !ManagedApplier.SettlesWithDelete(delEmpty, Base + "ZZ_EMPTY/_folder.yaml", Base + "ZZ_EMPTY/ZZ_SUBF/_folder.yaml"),
            "a folder delete settles none of its directory's other files");

        // ================= Review round 1.
        string guide = (string)typeof(AppRefiner.ProjectSync.SyncYaml).Assembly.GetType("AppRefiner.ProjectSync.SyncGuide")!
            .GetProperty("Text", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        Check(guide.Contains("every folder above it") && guide.Contains("submit warns about each"), "review 2: the guide says a cref's lists must be on every folder above it");
        Check(guide.Contains("\nHTML definitions (`html/`)") && guide.Contains("4 million characters") && guide.Contains("upper-cased")
              && guide.Contains("committed as soon as it's saved") && guide.Contains("closes the HTML in App Designer") && !guide.Contains("about 200 KB"),
            "review 7: the HTML paragraph has its own place and the review wording");
        Reset();
        // 8: more update cases.
        var descOnly = Plan(folderPath, synced, synced.Replace("description: ZZ folder", "description: Only this"));
        Check(descOnly.CanApply && (descOnly.Program ?? "").Contains("SecSet(&d, \"Descr\", \"Only this\");") && !(descOnly.Program ?? "").Contains("\"LabelName\"")
              && descOnly.Operations.SequenceEqual(new[] { "Description: Only this" }), "review 8: a description-only edit sets Descr only");
        var toPublic = Plan(folderPath, synced, synced + "public: true\n");
        Check(toPublic.CanApply && (toPublic.Program ?? "").Contains("SecSet(&d, \"IsPublic\", 1);") && (toPublic.Program ?? "").Contains("PORTAL_ISPUBLIC = 1"),
            "review 8: public: true on an update sets IsPublic 1 and reads it back");
        var toHidden = Plan(folderPath, synced, synced + "hidden: true\n");
        Check(toHidden.CanApply && (toHidden.Program ?? "").Contains("\"IsVisible\", False") && (toHidden.Program ?? "").Contains("Append_SysAttr"),
            "review 8: hidden: true on an update: IsVisible False and the system attribute");
        var dropAttr = Plan(folderPath, synced, synced.Replace("attributes:\n  ZZ_NOTE: one\n", ""));
        Check(dropAttr.CanApply && (dropAttr.Program ?? "").Contains("Delete_Attr(&i)") && dropAttr.Operations.Contains("Remove attribute ZZ_NOTE")
              && (dropAttr.Program ?? "").Contains("ArFolderAttrCount(\"PSPRSMATTRVAL\", \"EMPLOYEE\", \"ZZ_FOLDER\", \"ZZ_NOTE\") > 0"),
            "review 8: removing an attribute deletes its row and reads it back gone");
        var cascadeRo = Plan(folderPath, synced.Replace("  - ALLPAGES\n", "  - ALLPAGES\n  cascade: true\n"), synced);
        Check(cascadeRo.Problems.Any(p => p.StartsWith("security: cascade")), "review 8: dropping cascade: while rows stay is read-only");

        // 3: cascade is per row: adding or removing rows of a cascading folder warns; no rows left: no read-only check.
        string cascading = synced.Replace("  - ALLPAGES\n", "  - ALLPAGES\n  cascade: true\n");
        var cascadeAdd = Plan(folderPath, cascading, cascading.Replace("  - ALLPAGES\n", "  - ALLPAGES\n  - ZZ_PL\n"));
        Show(cascadeAdd, "cascading folder, row added");
        Check(cascadeAdd.CanApply && cascadeAdd.Warnings.Any(w => w.Contains("cascade") && w.Contains("ZZ_PL")), "review 3: a row added to a cascading folder: a warning");
        var cascadeGone = Plan(folderPath, cascading + "public: true\n", synced.Replace("security:\n  permission_lists:\n  - ALLPAGES\n", "") + "public: true\n");
        Show(cascadeGone, "cascading folder, all rows removed");
        Check(cascadeGone.CanApply && !cascadeGone.Problems.Any(p => p.StartsWith("security: cascade")) && cascadeGone.Warnings.Any(w => w.Contains("cascade")),
            "review 3: every row removed from a cascading public folder: no read-only problem, a cascade warning");

        // 4: PORTAL_ISPUBLIC 2.
        string authPath = Base + "ZZ_AUTH/_folder.yaml";
        string auth = "folder: ZZ_AUTH\nportal: EMPLOYEE\nlabel: Auth\nparent: PT_PEOPLETOOLS\nsequence: 60\nsecurity:\n  permission_lists:\n  - ALLPAGES\n";
        var authPublic = Plan(authPath, auth, auth + "public: true\n");
        Show(authPublic, "ISPUBLIC 2, public: true");
        Check(authPublic.Problems.Any(p => p.StartsWith("public:") && p.Contains("2")) && authPublic.Program == null, "review 4: public: changed on a PORTAL_ISPUBLIC 2 folder: refused");
        var authLabel = Plan(authPath, auth, auth.Replace("label: Auth", "label: Auth Two"));
        Check(authLabel.CanApply && !(authLabel.Program ?? "").Contains("IsPublic"), "review 4: other edits of a PORTAL_ISPUBLIC 2 folder leave IsPublic alone");

        // 5: a folder delete while the agent adds a file in its directory.
        files[Base + "ZZ_EMPTY/ZZ_NEWC.yaml"] = "content_reference: ZZ_NEWC\n";
        changed.Add(Base + "ZZ_EMPTY/ZZ_NEWC.yaml");
        var delAdding = Plan(Base + "ZZ_EMPTY/_folder.yaml", "folder: ZZ_EMPTY\nportal: EMPLOYEE\nlabel: Empty\npublic: true\n", null);
        Show(delAdding, "delete while adding a file in it");
        Check(delAdding.Problems.Any(p => p.Contains(Base + "ZZ_EMPTY/ZZ_NEWC.yaml")) && delAdding.Program == null, "review 5: deleting a folder you add a file to: refused, naming the file");
        Reset();
        var delEmptyPublic = Plan(Base + "ZZ_EMPTY/_folder.yaml", "folder: ZZ_EMPTY\nportal: EMPLOYEE\nlabel: Empty\npublic: true\n", null);
        Check((delEmptyPublic.Program ?? "").Contains("isn't in PSPRSMDEFN (nothing was deleted)"), "review 6: delete's pre-delete ERR says nothing was deleted");

        // 1: security along the chain (folder create vs its parents; a cref vs its folders).
        var plOnly = Plan(newPath, null, created.Replace("  - ALLPAGES\n  roles:\n  - ZZ Role\n", "  - ZZ_PL\n"));
        Show(plOnly, "new folder with a list its parent lacks");
        Check(plOnly.CanApply && plOnly.Warnings.Any(w => w.Contains("ZZ_PL") && w.Contains(Base + "ZZ_FOLDER/_folder.yaml"))
              && !plOnly.Warnings.Any(w => w.Contains("PT_PEOPLETOOLS/_folder.yaml")), "review 1: new folder: a list its parent lacks warns, naming the parent's file; a public ancestor doesn't");
        var allOnly = Plan(newPath, null, created.Replace("  roles:\n  - ZZ Role\n", ""));
        Check(allOnly.CanApply && !allOnly.Warnings.Any(w => w.Contains("_folder.yaml")), "review 1: a list the parent has: no warning");
        Check(create.Warnings.Any(w => w.Contains("role ZZ Role") && w.Contains(Base + "ZZ_FOLDER/_folder.yaml")), "review 1: each missing list or role warns");
        var crefType = new ContentReferenceChanges();
        string crefIn(string dir, string list) => "content_reference: ZZ_PF_C\nportal: EMPLOYEE\nlabel: C\nsecurity:\n  permission_lists:\n  - " + list + "\n" +
            "target:\n  type: component\n  menu: ZZ_MENU\n  component: ZZ_NEW\n";
        var crefOk = crefType.Plan(Ctx(Base + "ZZ_FOLDER/ZZ_PF_C.yaml", null, crefIn("ZZ_FOLDER", "ALLPAGES")));
        Check(crefOk.CanApply && !crefOk.Warnings.Any(w => w.Contains("_folder.yaml")), "review 1: cref whose list its folders have: no warning");
        var crefMiss = crefType.Plan(Ctx(Base + "ZZ_FOLDER/ZZ_PF_C.yaml", null, crefIn("ZZ_FOLDER", "ZZ_PL")));
        Show(crefMiss, "cref with a list its folder lacks");
        Check(crefMiss.CanApply && crefMiss.Warnings.Any(w => w.Contains("permission list ZZ_PL") && w.Contains(Base + "ZZ_FOLDER/_folder.yaml")),
            "review 1: cref list its folder lacks: a warning naming the folder's _folder.yaml");
        var crefSub = crefType.Plan(Ctx(Base + "ZZ_FOLDER/ZZ_SUB/ZZ_PF_C.yaml", null, crefIn("ZZ_SUB", "ALLPAGES")));
        Show(crefSub, "cref in ZZ_SUB");
        Check(crefSub.Warnings.Any(w => w.Contains(Base + "ZZ_FOLDER/ZZ_SUB/_folder.yaml")) && !crefSub.Warnings.Any(w => w.Contains(Base + "ZZ_FOLDER/_folder.yaml")),
            "review 1: walks up: the folder lacking it warns, the one above that has it doesn't");
        // The agent's pending folder files count (new folder, and an edited one).
        files[parentPath] = "folder: ZZ_PF_PARENT\nportal: EMPLOYEE\nlabel: Parent\nsecurity:\n  permission_lists:\n  - ZZ_PL\n";
        changed.Add(parentPath);
        var crefPending = crefType.Plan(Ctx(crefPath, null, crefYaml));
        Show(crefPending, "cref in a pending folder without its list");
        Check(crefPending.Warnings.Any(w => w.Contains("ALLPAGES") && w.Contains(parentPath)), "review 1: the agent's pending folder file is read for its security");
        string folderFile = Base + "ZZ_FOLDER/_folder.yaml";
        files[folderFile] = synced.Replace("  - ALLPAGES\n", "  - ZZ_PL\n");
        changed.Add(folderFile);
        var crefEdited = crefType.Plan(Ctx(Base + "ZZ_FOLDER/ZZ_PF_C.yaml", null, crefIn("ZZ_FOLDER", "ALLPAGES")));
        Check(crefEdited.Warnings.Any(w => w.Contains("ALLPAGES") && w.Contains(folderFile)), "review 1: an edited folder file counts over the database");
        Reset();

        // 8: nested delete order through ApplyOrder (cref, then subfolder, then folder).
        string topDir = Base + "ZZ_FOLDER/";
        tables["PSPRSMDEFN"].Add(R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_SUBC", "PORTAL_PRNTOBJNAME", "ZZ_SUB", "PORTAL_LABEL", "Sub cref"));
        string subCref = topDir + "ZZ_SUB/ZZ_SUBC.yaml";
        foreach (var p in new[] { crefFile, subFile, subCref, folderPath }) changed.Add(p);
        var pCref = crefType.Plan(Ctx(crefFile, "content_reference: ZZ_CREF\nportal: EMPLOYEE\nlabel: Cref\n", null));
        var pSubCref = crefType.Plan(Ctx(subCref, "content_reference: ZZ_SUBC\nportal: EMPLOYEE\nlabel: Sub cref\n", null));
        var pSub = Plan(subFile, "folder: ZZ_SUB\nportal: EMPLOYEE\nlabel: Sub\n", null);
        var pTop = Plan(folderPath, synced, null);
        AppRefiner.CodeAssist.ReviewItem Item(string p, ManagedPlan plan) => new(new AppRefiner.CodeAssist.ChangedFile(p, AppRefiner.CodeAssist.FileChange.Deleted),
            AppRefiner.CodeAssist.ReviewCategory.Definition)
            { Managed = plan, Readiness = plan.CanApply ? AppRefiner.CodeAssist.Readiness.Ready : AppRefiner.CodeAssist.Readiness.Waiting, Status = AppRefiner.CodeAssist.ReviewStatus.Pending, Submission = AppRefiner.CodeAssist.Submission.Submitted };
        var items = new List<AppRefiner.CodeAssist.ReviewItem> { Item(crefFile, pCref), Item(subCref, pSubCref), Item(subFile, pSub), Item(folderPath, pTop) };
        var scope = AppRefiner.CodeAssist.ApplyOrder.WithCycles(items, items.Select(i => i.Path));
        var follow = AppRefiner.CodeAssist.ApplyOrder.WillFollow(items, scope).Select(i => i.Path).ToList();
        var round1 = AppRefiner.CodeAssist.ApplyOrder.NextRound(items, scope, new HashSet<string>()).Select(i => i.Path).ToList();
        Console.WriteLine($"  nested delete: round1={string.Join(",", round1)} follow={string.Join(",", follow)}");
        Check(round1.Count == 2 && round1.Contains(crefFile) && round1.Contains(subCref) && follow.Contains(subFile) && follow.Contains(folderPath)
              && pSub.Waiting.Any(w => w.SatisfiedBy == subCref) && pTop.Waiting.Any(w => w.SatisfiedBy == subFile) && pTop.Waiting.Any(w => w.SatisfiedBy == crefFile),
            "review 8: nested delete: the crefs go first, the subfolder and the folder follow in order");
        var noSub = new HashSet<string>(scope.Where(p => !p.Equals(subFile, StringComparison.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase);
        Check(!AppRefiner.CodeAssist.ApplyOrder.WillFollow(items, noSub).Any(i => i.Path == folderPath),
            "review 8: without the subfolder's delete in the scope, the folder doesn't follow");
        Reset();

        return fails;
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
