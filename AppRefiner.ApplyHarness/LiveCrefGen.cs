using AppRefiner.CodeAssist.Managed;

// Writes the live test programs for content reference EMPLOYEE/ZZ_C5_CREF (run by hand through pcrun-auto against EP92U058).
static class LiveCrefGen
{
    const string Ptacm = "portal_registry/EMPLOYEE/PT_PEOPLETOOLS/PTACM_MANAGER/PTACM_UTILITIES/";
    const string PtUtil = "portal_registry/EMPLOYEE/PT_PEOPLETOOLS/PT_UTILITIES/";

    public static void Run(string dir)
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPRSMDEFN"] = Folders(),
            ["PSPRSMPERM"] = new(),
            ["PSPRSMSYSATTRVL"] = new(),
            ["PSPRSMATTRVAL"] = new(),
            ["PSPRSMATTR"] = new(),
            ["PSPRSMSYSATTR"] = new() { R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "X", "PORTAL_ATTR_NAM", "PORTAL_HIDE_FROM_NAV") },
            ["PSMENUITEM"] = new()
            {
                R("MENUNAME", "UTILITIES", "BARNAME", "USE", "ITEMNAME", "PTS_SRCHCFG_SRCH", "PNLGRPNAME", "PTS_SRCHCFG_SRCH", "MARKET", "GBL"),
                R("MENUNAME", "ZZ_D2_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_D2_CMP", "PNLGRPNAME", "ZZ_D2_CMP", "MARKET", "GBL"),
            },
            ["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "PTS_SRCHCFG_SRCH", "MARKET", "GBL"), R("PNLGRPNAME", "ZZ_D2_CMP", "MARKET", "GBL") },
            ["PSCLASSDEFN"] = new() { R("CLASSID", "ALLPAGES") },
            ["PSROLEDEFN"] = new() { R("ROLENAME", "PeopleSoft Landing Page") },
        };
        var db = FakeDb.Create(tables);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var type = new ContentReferenceChanges();
        ManagedPlan Plan(string path, string? before, string? after) =>
            type.Plan(new ManagedContext(path, before, after, db, p => files.TryGetValue(p, out var t) ? t : null, changed.Contains,
                folder => files.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList()));
        void Write(string file, ManagedPlan p)
        {
            Console.WriteLine($"live {file}: action={p.Action} canApply={p.CanApply} ops={string.Join(" | ", p.Operations)} problems={string.Join(" | ", p.Problems)}");
            string res = System.IO.Path.Combine(dir, file.Replace(".pcode", ".res"));
            File.WriteAllText(System.IO.Path.Combine(dir, file), p.Program ?? "");
            File.WriteAllText(System.IO.Path.Combine(dir, file.Replace(".pcode", "-run.pcode")), (p.Program ?? "") + State(res));
        }

        // L0: duplicate URL (ZZ_D2_CMP_GBL already uses it). The fake database doesn't know, so the program's own check must refuse it before the save.
        string dupPath = Ptacm + "ZZ_C5_DUP.yaml";
        Write("c5-0-dup.pcode", Plan(dupPath, null, "content_reference: ZZ_C5_DUP\nportal: EMPLOYEE\nlabel: C5 Dup\nsecurity:\n  permission_lists:\n  - ALLPAGES\n" +
                                                    "target:\n  type: component\n  menu: ZZ_D2_MENU\n  component: ZZ_D2_CMP\n  market: GBL\n"));

        // L1: create.
        string path = Ptacm + "ZZ_C5_CREF.yaml";
        string v1 = "content_reference: ZZ_C5_CREF\nportal: EMPLOYEE\nlabel: C5 Cref\ndescription: C5 live test\nsequence: 50\n" +
                    "security:\n  permission_lists:\n  - ALLPAGES\n  roles:\n  - PeopleSoft Landing Page\n" +
                    "target:\n  type: component\n  menu: UTILITIES\n  component: PTS_SRCHCFG_SRCH\n  market: GBL\n";
        Write("c5-1-create.pcode", Plan(path, null, v1));

        // As synced after the create.
        tables["PSPRSMDEFN"].Add(Cref("PTACM_UTILITIES", "C5 Cref", "C5 live test", "50", "0"));
        tables["PSPRSMPERM"].Add(Perm("ALLPAGES", "P"));
        tables["PSPRSMPERM"].Add(Perm("PeopleSoft Landing Page", "R"));
        string s1 = "content_reference: ZZ_C5_CREF\nportal: EMPLOYEE\nlabel: C5 Cref\ndescription: C5 live test\nparent: PTACM_UTILITIES\nsequence: 50\n" +
                    "effective_date: '2026-12-11'\nproduct: PT\ntemplate_name: DEFAULT_TEMPLATE\n" +
                    "security:\n  permission_lists:\n  - ALLPAGES\n  roles:\n  - PeopleSoft Landing Page\n" +
                    "target:\n  type: component\n  menu: UTILITIES\n  component: PTS_SRCHCFG_SRCH\n  market: GBL\n  node: LOCAL_NODE\n  template: HTML\n  usage: TARG\n  storage: RMTE\n";

        // L2: relabel, sequence, public, hidden, a user attribute, drop the role.
        string v2 = s1.Replace("label: C5 Cref\n", "label: C5 Cref Two\n").Replace("sequence: 50", "sequence: 60").Replace("  roles:\n  - PeopleSoft Landing Page\n", "")
                    + "public: true\nhidden: true\nattributes:\n  KEYWORD: c5 demo\n";
        Write("c5-2-update.pcode", Plan(path, s1, v2));

        // As synced after L2.
        tables["PSPRSMDEFN"].RemoveAt(tables["PSPRSMDEFN"].Count - 1);
        tables["PSPRSMDEFN"].Add(Cref("PTACM_UTILITIES", "C5 Cref Two", "C5 live test", "60", "1"));
        tables["PSPRSMPERM"].RemoveAt(1);
        tables["PSPRSMSYSATTRVL"].Add(Attr("PORTAL_HIDE_FROM_NAV", "TRUE"));
        tables["PSPRSMATTRVAL"].Add(Attr("KEYWORD", "c5 demo"));
        string s2 = s1.Replace("label: C5 Cref\n", "label: C5 Cref Two\n").Replace("sequence: 50", "sequence: 60").Replace("  roles:\n  - PeopleSoft Landing Page\n", "")
                      .Replace("parent: PTACM_UTILITIES\n", "parent: PTACM_UTILITIES\npublic: true\n")
                    + "attributes:\n  PORTAL_HIDE_FROM_NAV: 'TRUE'\n  KEYWORD: c5 demo\n";

        // L3: unhide, drop the attribute, retarget to the same URL? no: change description only plus unhide.
        string v3 = s2.Replace("attributes:\n  PORTAL_HIDE_FROM_NAV: 'TRUE'\n  KEYWORD: c5 demo\n", "").Replace("description: C5 live test", "description: C5 unhidden");
        Write("c5-3-unhide.pcode", Plan(path, s2, v3));
        tables["PSPRSMSYSATTRVL"].Clear();
        tables["PSPRSMATTRVAL"].Clear();
        tables["PSPRSMDEFN"].RemoveAt(tables["PSPRSMDEFN"].Count - 1);
        tables["PSPRSMDEFN"].Add(Cref("PTACM_UTILITIES", "C5 Cref Two", "C5 unhidden", "60", "1"));
        string s3 = v3;

        // L4: move to PT_UTILITIES (old file deleted, new one added).
        string moved = PtUtil + "ZZ_C5_CREF.yaml";
        string mv = s3.Replace("parent: PTACM_UTILITIES", "parent: PT_UTILITIES");
        files[moved] = mv;
        changed.Add(moved); changed.Add(path);
        Write("c5-4-move.pcode", Plan(moved, null, mv));
        var del = Plan(path, s3, null);
        Console.WriteLine($"live move twin: nothing={del.NothingToDo} warnings={string.Join(" | ", del.Warnings)}");
        changed.Clear(); files.Clear();
        tables["PSPRSMDEFN"].RemoveAt(tables["PSPRSMDEFN"].Count - 1);
        tables["PSPRSMDEFN"].Add(Cref("PT_UTILITIES", "C5 Cref Two", "C5 unhidden", "60", "1"));

        // L5: delete.
        Write("c5-5-delete.pcode", Plan(moved, mv, null));
    }

    static string State(string res) =>
        "\nLocal File &arOut = GetFile(\"" + res + "\", \"W\", %FilePath_Absolute);\n" +
        "&arOut.WriteLine(&result);\n" +
        "Local SQL &arQ;\nLocal string &a1, &a2, &a3, &a4, &a5, &a6, &a7, &a8;\n" +
        Q("SELECT PORTAL_OBJNAME, PORTAL_PRNTOBJNAME, PORTAL_LABEL, DESCR254, TO_CHAR(PORTAL_SEQ_NUM), TO_CHAR(PORTAL_ISPUBLIC), PORTAL_URI_SEG1 || '.' || PORTAL_URI_SEG2 || '.' || PORTAL_URI_SEG3, PORTAL_PRODUCT FROM PSPRSMDEFN WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_C5%'", "DEFN", 8) +
        Q("SELECT PORTAL_OBJNAME, PORTAL_URLTEXT, PORTAL_CNTPRV_NAM, PORTAL_CREF_URLT, PORTAL_TEMPL_NAME, OPRID, TO_CHAR(PORTAL_EFFDT), PORTAL_CREF_USGT FROM PSPRSMDEFN WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_C5%'", "DEFN2", 8) +
        Q("SELECT PORTAL_OBJNAME, PORTAL_PERMNAME, PORTAL_PERMTYPE, TO_CHAR(PORTAL_ISCASCADE), ' ', ' ', ' ', ' ' FROM PSPRSMPERM WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_C5%'", "PERM", 4) +
        Q("SELECT PORTAL_OBJNAME, PORTAL_ATTR_NAM, TO_CHAR(PORTAL_SEQ_NUM), PORTAL_ATTR_VAL, ' ', ' ', ' ', ' ' FROM PSPRSMSYSATTRVL WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_C5%'", "SYSATTRVL", 4) +
        Q("SELECT PORTAL_OBJNAME, PORTAL_ATTR_NAM, TO_CHAR(PORTAL_SEQ_NUM), PORTAL_ATTR_VAL, ' ', ' ', ' ', ' ' FROM PSPRSMATTRVAL WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_C5%'", "ATTRVAL", 4) +
        Q("SELECT PORTAL_OBJNAME, PORTAL_ATTR_NAM, PORTAL_ATTR_NMDSPL, ' ', ' ', ' ', ' ', ' ' FROM PSPRSMATTR WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_C5%'", "ATTR", 3) +
        Q("SELECT PORTAL_OBJNAME, PORTAL_ATTR_NAM, ' ', ' ', ' ', ' ', ' ', ' ' FROM PSPRSMSYSATTR WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_C5%'", "SYSATTR", 2) +
        Q("SELECT PORTAL_OBJNAME, PT_PORTAL_HIDE, PT_HIDEMENU_SEARCH, ' ', ' ', ' ', ' ', ' ' FROM PSPRSMHIDDEN WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_C5%'", "HIDDEN", 3) +
        "&arOut.Close();\n";

    static string Q(string sql, string tag, int n)
    {
        var vars = string.Join(", ", Enumerable.Range(1, 8).Select(i => "&a" + i));
        var shown = string.Join(" | \" | \" | ", Enumerable.Range(1, n).Select(i => "&a" + i));
        return $"&arQ = CreateSQL(\"{sql}\");\nWhile &arQ.Fetch({vars})\n   &arOut.WriteLine(\"{tag} \" | {shown});\nEnd-While;\n&arQ.Close();\n";
    }

    static List<Dictionary<string, string>> Folders() => new()
    {
        R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PORTAL_ROOT_OBJECT", "PORTAL_PRNTOBJNAME", "", "PORTAL_PRODUCT", "PT"),
        R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PT_PEOPLETOOLS", "PORTAL_PRNTOBJNAME", "PORTAL_ROOT_OBJECT", "PORTAL_PRODUCT", "PT"),
        R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PTACM_MANAGER", "PORTAL_PRNTOBJNAME", "PT_PEOPLETOOLS", "PORTAL_PRODUCT", "PT"),
        R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PTACM_UTILITIES", "PORTAL_PRNTOBJNAME", "PTACM_MANAGER", "PORTAL_PRODUCT", "PT"),
        R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PT_UTILITIES", "PORTAL_PRNTOBJNAME", "PT_PEOPLETOOLS", "PORTAL_PRODUCT", "PT"),
    };

    static Dictionary<string, string> Cref(string parent, string label, string descr, string seq, string isPublic) =>
        R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_C5_CREF", "PORTAL_PRNTOBJNAME", parent, "PORTAL_LABEL", label, "DESCR254", descr,
          "PORTAL_SEQ_NUM", seq, "PORTAL_ISPUBLIC", isPublic, "PORTAL_CREF_URLT", "UPGE", "PORTAL_URI_SEG1", "UTILITIES", "PORTAL_URI_SEG2", "PTS_SRCHCFG_SRCH",
          "PORTAL_URI_SEG3", "GBL", "PORTAL_URLTEXT", "c/UTILITIES.PTS_SRCHCFG_SRCH.GBL", "PORTAL_PRODUCT", "PT");

    static Dictionary<string, string> Perm(string name, string type) =>
        R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_C5_CREF", "PORTAL_PERMNAME", name, "PORTAL_PERMTYPE", type);

    static Dictionary<string, string> Attr(string name, string value) =>
        R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_C5_CREF", "PORTAL_ATTR_NAM", name, "PORTAL_ATTR_VAL", value);

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
