using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync.Handlers;

// iScript content reference review minors (a-d) on ContentReferenceChanges, plus PORTAL_ISPUBLIC 2 on content references.
static class CrefReviewTests
{
    const string Dir = "portal_registry/EMPLOYEE/PT_PEOPLETOOLS/ZZ_FOLDER/";

    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + "cref review: " + what); if (!ok) fails++; }
        Console.WriteLine("==== CrefReviewTests");
        Dictionary<string, string> Cref(string name, string urlt, string s1, string s2, string s3, string s4, string url, string pub = "0") =>
            R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", name, "PORTAL_PRNTOBJNAME", "ZZ_FOLDER", "PORTAL_LABEL", name,
              "PORTAL_SEQ_NUM", "1", "PORTAL_ISPUBLIC", pub, "PORTAL_CREF_URLT", urlt, "PORTAL_URI_SEG1", s1, "PORTAL_URI_SEG2", s2, "PORTAL_URI_SEG3", s3,
              "PORTAL_URI_SEG4", s4, "PORTAL_URLTEXT", url);
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPRSMDEFN"] = new()
            {
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PORTAL_ROOT_OBJECT", "PORTAL_PRNTOBJNAME", "", "PORTAL_PRODUCT", "PT"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PT_PEOPLETOOLS", "PORTAL_PRNTOBJNAME", "PORTAL_ROOT_OBJECT", "PORTAL_ISPUBLIC", "1"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "ZZ_FOLDER", "PORTAL_PRNTOBJNAME", "PT_PEOPLETOOLS", "PORTAL_ISPUBLIC", "1"),
                Cref("ZZ_Q", "UPGE", "ZZ_MENU", "ZZ_COMP", "GBL", " ", "c/ZZ_MENU.ZZ_COMP.GBL?X=1"),
                Cref("ZZ_PLAIN", "UPGE", "ZZ_MENU", "ZZ_COMP2", "GBL", " ", "c/ZZ_MENU.ZZ_COMP2.GBL"),
                Cref("ZZ_BADIS", "USCR", "WEBLIB_ZZ", "ISCRIPT1", "FieldFormula", " ", "s/WEBLIB_ZZ.ISCRIPT1.FieldFormula"),
                Cref("ZZ_IS", "USCR", "WEBLIB_ZZ", "ISCRIPT1", "FieldFormula", "IScript_A", "s/WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_A"),
                Cref("ZZ_AUTHC", "UPGE", "ZZ_MENU", "ZZ_COMP4", "GBL", " ", "c/ZZ_MENU.ZZ_COMP4.GBL", "2"),
            },
            ["PSPRSMPERM"] = new(),
            ["PSPRSMSYSATTRVL"] = new(),
            ["PSPRSMATTRVAL"] = new(),
            ["PSPRSMSYSATTR"] = new(),
            ["PSMENUITEM"] = new()
            {
                R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_COMP3", "PNLGRPNAME", "ZZ_COMP3", "MARKET", "GBL"),
                R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_COMP2", "PNLGRPNAME", "ZZ_COMP2", "MARKET", "GBL"),
            },
            ["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "ZZ_COMP3", "MARKET", "GBL"), R("PNLGRPNAME", "ZZ_COMP2", "MARKET", "GBL") },
            ["PSCLASSDEFN"] = new() { R("CLASSID", "ALLPAGES"), R("CLASSID", "ZZ_PL_IS") },
            ["PSROLEDEFN"] = new() { R("ROLENAME", "ZZ Old Role") },
            ["PSROLECLASS"] = new(),
            ["PSPCMPROG"] = new()
            {
                R("OBJECTID1", "1", "OBJECTVALUE1", "WEBLIB_ZZ", "OBJECTID2", "2", "OBJECTVALUE2", "ISCRIPT1", "OBJECTID3", "12", "OBJECTVALUE3", "FieldFormula"),
            },
            ["PSAUTHITEM"] = new()
            {
                R("CLASSID", "ZZ_PL_IS", "MENUNAME", "WEBLIB_ZZ", "BARNAME", "ISCRIPT1", "BARITEMNAME", "FieldFormula", "PNLITEMNAME", "IScript_A",
                  "DISPLAYONLY", "0", "AUTHORIZEDACTIONS", "4"),
            },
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
        }
        string Head(string name) => $"content_reference: {name}\nportal: EMPLOYEE\nlabel: {name}\nparent: ZZ_FOLDER\nsequence: 1\nsecurity:\n  permission_lists:\n  - ALLPAGES\n";
        string Comp(string comp) => $"target:\n  type: component\n  menu: ZZ_MENU\n  component: {comp}\n  market: GBL\n  parameters: X=1\n";
        void Perm(string cref, string name, string t = "P") =>
            tables["PSPRSMPERM"].Add(R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", cref, "PORTAL_PERMNAME", name, "PORTAL_PERMTYPE", t));
        foreach (var c in new[] { "ZZ_Q", "ZZ_PLAIN", "ZZ_BADIS", "ZZ_IS", "ZZ_AUTHC" }) Perm(c, "ALLPAGES");

        // a. A component cref whose stored URL has a query: retarget refused with the new wording.
        string q = Head("ZZ_Q") + Comp("ZZ_COMP");
        var qPlan = Plan(Dir + "ZZ_Q.yaml", q, q.Replace("component: ZZ_COMP\n", "component: ZZ_COMP3\n"));
        Show(qPlan, "retarget a cref with ? in its URL");
        Check(qPlan.Problems.Any(p => p.Contains("c/ZZ_MENU.ZZ_COMP.GBL?X=1") && p.Contains("can't keep the part after") && p.Contains("PIA")) && qPlan.Program == null,
            "a: the ? refusal names the stored URL, says the part after ? can't be kept, and points at PIA");
        Check(!qPlan.Problems.Any(p => p.Contains("aren't in the file")), "a: no claim that the parameters aren't in the file");
        var qLabel = Plan(Dir + "ZZ_Q.yaml", q, q.Replace("label: ZZ_Q", "label: ZZ Q Two"));
        Check(qLabel.CanApply, "a: other keys of such a cref still apply");
        string plain = Head("ZZ_PLAIN") + Comp("ZZ_COMP2").Replace("  parameters: X=1\n", "");
        var retarget = Plan(Dir + "ZZ_PLAIN.yaml", plain, plain.Replace("component: ZZ_COMP2", "component: ZZ_COMP3"));
        string rp = retarget.Program ?? "";
        int save = rp.IndexOf(".UpdateDefn()", StringComparison.Ordinal);
        Check(retarget.CanApply && rp.IndexOf("ArUrlHasQuery(\"EMPLOYEE\", \"ZZ_PLAIN\")", rp.IndexOf("Function ArSaveCref", StringComparison.Ordinal), StringComparison.Ordinal) is int hq
              && hq >= 0 && hq < save && rp.Contains("(nothing was saved)"), "a: a retarget program re-checks the stored URL for ? before the save");

        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "cr-retarget.pcode"), rp);
        // b. A synced iScript target that isn't four parts: other edits still apply.
        string bad = Head("ZZ_BADIS") + "target:\n  type: iscript\n  iscript: WEBLIB_ZZ.ISCRIPT1.FieldFormula\n";
        var badEdit = Plan(Dir + "ZZ_BADIS.yaml", bad, bad.Replace("label: ZZ_BADIS", "label: Bad Two"));
        Show(badEdit, "label edit on a 3-part iScript cref");
        Check(badEdit.CanApply && !(badEdit.Program ?? "").Contains("URISeg"), "b: an unchanged odd iScript target doesn't refuse a label edit");
        var badChange = Plan(Dir + "ZZ_BADIS.yaml", bad, bad.Replace("FieldFormula\n", "FieldFormula.X\n"));
        Check(badChange.Problems.Any(p => p.Contains("iscript")), "b: changing it to something else is still parsed");

        // c. A baseline without a target.
        string noTarget = Head("ZZ_PLAIN");
        var noT = Plan(Dir + "ZZ_PLAIN.yaml", noTarget, noTarget.Replace("label: ZZ_PLAIN", "label: Plain Two"));
        Show(noT, "no target in either file");
        Check(noT.CanApply && !noT.Problems.Any(), "c: no target in baseline or file: a label edit applies");

        // d. Role pending in the same changes grants the iScript through its permission lists.
        string isYaml = Head("ZZ_IS").Replace("  - ALLPAGES\n", "  - ALLPAGES\n  roles:\n  - ZZ New Role\n")
                        + "target:\n  type: iscript\n  iscript: WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_A\n";
        string isBase = Head("ZZ_IS") + "target:\n  type: iscript\n  iscript: WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_A\n";
        string rolePath = RoleSyncHandler.PathFor("ZZ New Role");
        var noRole = Plan(Dir + "ZZ_IS.yaml", isBase, isYaml);
        Check(noRole.Warnings.Any(w => w.Contains("not authorized")), "d: without the role file, no list grants it: warning");
        files[rolePath] = "role: ZZ New Role\ndescription: New\npermission_lists:\n  - ZZ_PL_IS\n";
        changed.Add(rolePath);
        var withRole = Plan(Dir + "ZZ_IS.yaml", isBase, isYaml);
        Show(withRole, "role pending in the same changes");
        Check(!withRole.Warnings.Any(w => w.Contains("not authorized")) && withRole.Waiting.Any(w => w.SatisfiedBy == rolePath),
            "d: the agent's role file's permission lists count (and the cref waits for the role)");
        files.Clear();
        changed.Clear();

        // d. Switch an iScript cref to a component: SEG4 written blank and read back.
        var sw = Plan(Dir + "ZZ_IS.yaml", isBase, Head("ZZ_IS") + Comp("ZZ_COMP3").Replace("  parameters: X=1\n", ""));
        string sp = sw.Program ?? "";
        int ssave = sp.IndexOf(".UpdateDefn()", StringComparison.Ordinal);
        Check(sw.CanApply && sp.Contains("SecSet(&d, \"URISeg4\", \" \");") && sp.IndexOf("PORTAL_URI_SEG4 = ' '", ssave, StringComparison.Ordinal) > ssave,
            "d: switching to a component reads SEG4 back as blank");

        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "cr-switch.pcode"), sp);
        // PORTAL_ISPUBLIC 2 on a content reference: public: isn't changed.
        string authc = Head("ZZ_AUTHC") + Comp("ZZ_COMP4").Replace("  parameters: X=1\n", "");
        var authPub = Plan(Dir + "ZZ_AUTHC.yaml", authc, authc + "public: true\n");
        Check(authPub.Problems.Any(p => p.StartsWith("public:")) && authPub.Program == null, "ISPUBLIC 2: public: true refused on a content reference too");
        return fails;
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
