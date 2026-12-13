using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;
using AppRefiner.Metadata;

static class AppClassTests
{
    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPACKAGEDEFN"] = new()
            {
                R("PACKAGEROOT", "ZZ_HAS", "PACKAGEID", "ZZ_HAS", "QUALIFYPATH", ".", "PACKAGELEVEL", "0"),
                R("PACKAGEROOT", "ZZ_HAS", "PACKAGEID", "Sub", "QUALIFYPATH", ":", "PACKAGELEVEL", "1"),
            },
            ["PSAPPCLASSDEFN"] = new()
            {
                R("PACKAGEROOT", "ZZ_HAS", "QUALIFYPATH", ":", "APPCLASSID", "Foo"),
                R("PACKAGEROOT", "ZZ_HAS", "QUALIFYPATH", ":", "APPCLASSID", "Bar"),
                R("PACKAGEROOT", "ZZ_HAS", "QUALIFYPATH", "Sub", "APPCLASSID", "Only"),
            },
            ["PSPCMPROG"] = new()
            {
                R("OBJECTID1", "104", "OBJECTVALUE1", "ZZ_HAS", "OBJECTID2", "107", "OBJECTVALUE2", "Foo", "OBJECTID3", "12", "OBJECTVALUE3", "OnExecute", "OBJECTID4", "0", "OBJECTVALUE4", " "),
            },
        };
        var db = FakeDb.Create(tables);
        var disk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ManagedPlan Plan(string[] packages, string cls, string? before, string? after)
        {
            var pairs = packages.Select((p, i) => (PSCLASSID.APPLICATION_PACKAGE + i, p)).ToList();
            pairs.Add((PSCLASSID.APPLICATION_CLASS, cls));
            pairs.Add((PSCLASSID.METHOD, "OnExecute"));
            var type = new AppClassChanges(new ProgramKeys(pairs));
            string path = "app_packages/" + string.Join("/", packages) + "/" + cls + ".pcode";
            return type.Plan(new ManagedContext(path, before, after, db, _ => null, _ => false,
                folder => disk.Where(f => f.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList()));
        }
        void Show(ManagedPlan p, string title)
        {
            Console.WriteLine($"---- {title}: {p.Action} canApply={p.CanApply} nothing={p.NothingToDo} settles={p.SettlesFile}");
            foreach (var x in p.Problems) Console.WriteLine("  problem: " + x);
            foreach (var x in p.Operations) Console.WriteLine("  op: " + x);
        }
        void Save(ManagedPlan p, string file) { if (p.Program != null) File.WriteAllText(Path.Combine(AppContext.BaseDirectory, file), p.Program); }

        var c1 = Plan(new[] { "ZZ_PKG", "Sub" }, "Foo", null, "class Foo\nend-class;\n");
        Show(c1, "create new package, subpackage and class");
        Check(c1.CanApply && !c1.SettlesFile && c1.Operations.SequenceEqual(new[] {
            "Create application package ZZ_PKG", "Create subpackage ZZ_PKG:Sub", "Create class ZZ_PKG:Sub:Foo" }), "create all levels");
        Check(c1.Program!.Contains("ApEnsurePackage(\"ZZ_PKG\", \"ZZ_PKG\", \".\", 0, \"Sub\", \":\", \"\", \":\")") &&
              c1.Program.Contains("ApEnsurePackage(\"Sub\", \"ZZ_PKG\", \":\", 1, \"\", \"\", \"Foo\", \"Sub\")"), "create steps");
        Save(c1, "apc-create.pcode");

        var c2 = Plan(new[] { "ZZ_HAS" }, "New", null, "x");
        Show(c2, "create class in existing package");
        Check(c2.CanApply && c2.Operations.SequenceEqual(new[] { "Create class ZZ_HAS:New" }), "existing package: class only");

        var c3 = Plan(new[] { "ZZ_HAS", "Sub", "Deep" }, "Kid", null, "x");
        Show(c3, "create level-2 package under existing Sub");
        Check(c3.Operations.SequenceEqual(new[] { "Create subpackage ZZ_HAS:Sub:Deep", "Create class ZZ_HAS:Sub:Deep:Kid" }) &&
              c3.Program!.Contains("ApEnsurePackage(\"Sub\", \"ZZ_HAS\", \":\", 1, \"Deep\", \"Sub\", \"\", \"Sub\")") &&
              c3.Program.Contains("ApEnsurePackage(\"Deep\", \"ZZ_HAS\", \"Sub\", 2, \"\", \"\", \"Kid\", \"Sub:Deep\")") &&
              !c3.Program.Contains("ApEnsurePackage(\"ZZ_HAS\""), "level-2 qualify paths");

        var c4 = Plan(new[] { "ZZ_HAS" }, "Foo", null, "x");
        Check(c4.NothingToDo, "create of an existing class: nothing to do");

        var d1 = Plan(new[] { "ZZ_HAS" }, "Foo", "x", null);
        Show(d1, "delete class with a sibling class");
        Check(d1.CanApply && d1.SettlesFile && d1.Operations.Count == 1 && d1.Operations[0] == "Delete class ZZ_HAS:Foo and its PeopleCode (1 program)" &&
              d1.Program!.Contains("ArDeleteClassProgram1()") && d1.Program.Contains("ApRemoveClass(\"ZZ_HAS\", \"ZZ_HAS\", \".\", \"Foo\", \":\")"),
              "delete keeps the package");
        Save(d1, "apc-delete.pcode");

        disk.Add("app_packages/ZZ_HAS/Bar.pcode");
        var d2 = Plan(new[] { "ZZ_HAS", "Sub" }, "Only", "x", null);
        Show(d2, "delete the only class in Sub (root still has classes)");
        Check(d2.Operations.SequenceEqual(new[] { "Delete class ZZ_HAS:Sub:Only", "Delete subpackage ZZ_HAS:Sub (left empty)" }) &&
              d2.Program!.Contains("ApRemoveChild(\"ZZ_HAS\", \"ZZ_HAS\", \".\", \"Sub\")") && d2.Program.Contains("ApDeletePackage(\"Sub\", \"ZZ_HAS\", \":\")"),
              "empty subpackage deleted, root kept");

        disk.Add("app_packages/ZZ_HAS/Sub/Other.pcode");
        var d3 = Plan(new[] { "ZZ_HAS", "Sub" }, "Only", "x", null);
        Check(d3.Operations.Count == 1, "subpackage kept while its folder still has a class file");

        var d4 = Plan(new[] { "ZZ_GONE" }, "Foo", "x", null);
        Check(d4.NothingToDo, "delete of a class that's already gone: nothing to do");

        // Live test program: create ZZ_ARLIVE:Sub:Foo from nothing, then delete it again (the database as it would be after the create).
        var liveTables = new Dictionary<string, List<Dictionary<string, string>>>();
        var liveDb = FakeDb.Create(liveTables);
        ManagedPlan LivePlan(string? before, string? after)
        {
            var pairs = new List<(PSCLASSID, string)> { (PSCLASSID.APPLICATION_PACKAGE, "ZZ_ARLIVE"), (PSCLASSID.APPLICATION_PACKAGE1, "Sub"),
                (PSCLASSID.APPLICATION_CLASS, "Foo"), (PSCLASSID.METHOD, "OnExecute") };
            return new AppClassChanges(new ProgramKeys(pairs)).Plan(new ManagedContext("app_packages/ZZ_ARLIVE/Sub/Foo.pcode", before, after, liveDb,
                _ => null, _ => false, _ => Array.Empty<string>()));
        }
        var lc = LivePlan(null, "x");
        liveTables["PSPACKAGEDEFN"] = new() { R("PACKAGEROOT", "ZZ_ARLIVE", "PACKAGEID", "ZZ_ARLIVE", "QUALIFYPATH", ".", "PACKAGELEVEL", "0"),
                                              R("PACKAGEROOT", "ZZ_ARLIVE", "PACKAGEID", "Sub", "QUALIFYPATH", ":", "PACKAGELEVEL", "1") };
        liveTables["PSAPPCLASSDEFN"] = new() { R("PACKAGEROOT", "ZZ_ARLIVE", "QUALIFYPATH", "Sub", "APPCLASSID", "Foo") };
        var ld = LivePlan("x", null);
        Show(ld, "live: delete after create");
        Check(ld.Operations.Count == 3, "live delete removes class, Sub and root");
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "live-appclass.pcode"),
            Combine.Programs(HarnessPaths.Out("live-appclass.out"),
                new[] { "AppPackageDefn", "PeopleCodeProgram" }, new[] { MetadataTemplates.AppPackageHelpers },
                ("create ZZ_ARLIVE:Sub:Foo", lc.Program!), ("delete ZZ_ARLIVE:Sub:Foo", ld.Program!)));

        Check(c1.PatchMode && ld.PatchMode, "app package programs run in patch mode");
        var u = Plan(new[] { "ZZ_HAS" }, "Foo", "x", "y");
        Check(u.Problems.Count == 1, "edit refused");
        return fails;
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
