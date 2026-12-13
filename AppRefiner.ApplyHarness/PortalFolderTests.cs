using AppRefiner.CodeAssist.Connector;
using AppRefiner.CodeAssist.Managed;

// Final DEMO-1: find_definitions kind portal_folder (PSPRSMDEFN folders of a portal, with the directory content references go in).
static class PortalFolderTests
{
    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        Console.WriteLine("==== PortalFolderTests");
        Dictionary<string, string> F(string portal, string name, string parent, string label, string type = "F") =>
            new(StringComparer.OrdinalIgnoreCase) { ["PORTAL_NAME"] = portal, ["PORTAL_REFTYPE"] = type, ["PORTAL_OBJNAME"] = name, ["PORTAL_PRNTOBJNAME"] = parent, ["PORTAL_LABEL"] = label };
        var db = FakeDb.Create(new()
        {
            ["PSPRSMDEFN"] = new()
            {
                F("EMPLOYEE", "PORTAL_ROOT_OBJECT", " ", "Root"),
                F("EMPLOYEE", "PT_PEOPLETOOLS", "PORTAL_ROOT_OBJECT", "PeopleTools"),
                F("EMPLOYEE", "ZZ_FOLDER", "PT_PEOPLETOOLS", "ZZ Demo Folder"),
                F("EMPLOYEE", "ZZ_SUB", "ZZ_FOLDER", "Sub Things"),
                F("EMPLOYEE", "ZZXFOLDER", "PT_PEOPLETOOLS", "Underscore is literal"),
                F("EMPLOYEE", "ZZ_LOOP_A", "ZZ_LOOP_B", "Loop A"),
                F("EMPLOYEE", "ZZ_LOOP_B", "ZZ_LOOP_A", "Loop B"),
                F("EMPLOYEE", "ZZ_CREF", "ZZ_FOLDER", "A content reference", "C"),
                F("CUSTOMER", "ZZ_OTHER_PORTAL", "PORTAL_ROOT_OBJECT", "Other portal"),
            },
        });

        var zz = PortalFolderSearch.Find(db, "employee", "ZZ_", "", 100, out bool truncated);
        foreach (var m in zz) Console.WriteLine($"  {m.Portal} {m.Folder} '{m.Label}' parent {m.Parent} -> {m.CrefDirectory}");
        Check(!truncated && zz.Select(m => m.Folder).SequenceEqual(new[] { "ZZ_FOLDER", "ZZ_LOOP_A", "ZZ_LOOP_B", "ZZ_SUB" }),
            "name prefix ZZ_: the portal's folders only (not crefs, not ZZXFOLDER: _ is literal, not other portals), sorted");
        var folder = zz.First(m => m.Folder == "ZZ_FOLDER");
        Check(folder.Portal == "EMPLOYEE" && folder.Label == "ZZ Demo Folder" && folder.Parent == "PT_PEOPLETOOLS"
              && folder.CrefDirectory == "portal_registry/EMPLOYEE/PT_PEOPLETOOLS/ZZ_FOLDER",
            "a folder: portal, label, parent, and the directory its content references go in (root folder not a level)");
        Check(ContentReferenceChanges.PathFor("EMPLOYEE", new[] { "PT_PEOPLETOOLS", "ZZ_FOLDER" }, "ZZ_NEW") == folder.CrefDirectory + "/ZZ_NEW.yaml",
            "the directory agrees with the content reference file layout (ContentReferenceChanges.PathFor)");
        Check(zz.First(m => m.Folder == "ZZ_SUB").CrefDirectory == "portal_registry/EMPLOYEE/PT_PEOPLETOOLS/ZZ_FOLDER/ZZ_SUB", "a nested folder's directory");
        Check(zz.Any(m => m.Folder == "ZZ_LOOP_A"), "a parent loop doesn't hang the search");

        var root = PortalFolderSearch.Find(db, "EMPLOYEE", "PORTAL_ROOT", "", 100, out _);
        Check(root.Count == 1 && root[0].CrefDirectory == "portal_registry/EMPLOYEE" && root[0].Parent == "", "the root folder: content references sit right under the portal");
        var byLabel = PortalFolderSearch.Find(db, "EMPLOYEE", "", "demo", 100, out _);
        Check(byLabel.Count == 1 && byLabel[0].Folder == "ZZ_FOLDER", "description: label contains the text, ignoring case");
        var both = PortalFolderSearch.Find(db, "EMPLOYEE", "ZZ_", "things", 100, out _);
        Check(both.Count == 1 && both[0].Folder == "ZZ_SUB", "name and description together: both must match");
        var wild = PortalFolderSearch.Find(db, "EMPLOYEE", "*TOOLS", "", 100, out _);
        Check(wild.Count == 1 && wild[0].Folder == "PT_PEOPLETOOLS" && wild[0].CrefDirectory == "portal_registry/EMPLOYEE/PT_PEOPLETOOLS",
            "* / % are wildcards; a folder right under the root");
        var limited = PortalFolderSearch.Find(db, "EMPLOYEE", "ZZ_", "", 2, out bool more);
        Check(limited.Count == 2 && more, "limit: at most that many, and says there were more");
        Check(PortalFolderSearch.Find(db, "NOPORTAL", "ZZ_", "", 100, out _).Count == 0, "an unknown portal: nothing");
        return fails;
    }
}
