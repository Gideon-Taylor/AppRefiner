using AppRefiner.CodeAssist.Managed;

// Writes the live iScript programs (run by hand through pcrun-auto against EP92U058): ZZ_IS_PL and ALLPAGES web library access to
// WEBLIB_ZZ_IS.ISCRIPT1.FieldFormula.IScript_Hello / IScript_Two, and content reference EMPLOYEE/ZZ_IS_CREF.
static class LiveIScriptGen
{
    const string Folder = "portal_registry/EMPLOYEE/PT_PEOPLETOOLS/PTACM_MANAGER/PTACM_UTILITIES/";
    const string Hello = "WEBLIB_ZZ_IS.ISCRIPT1.FieldFormula.IScript_Hello", Two = "WEBLIB_ZZ_IS.ISCRIPT1.FieldFormula.IScript_Two";

    public static void Run(string dir)
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSCLASSDEFN"] = new() { R("CLASSID", "ALLPAGES") },
            ["PSPCMPROG"] = new() { R("OBJECTID1", "1", "OBJECTVALUE1", "WEBLIB_ZZ_IS", "OBJECTID2", "2", "OBJECTVALUE2", "ISCRIPT1", "OBJECTID3", "12", "OBJECTVALUE3", "FieldFormula") },
            ["PSAUTHITEM"] = new(),
            ["PSPRSMDEFN"] = new()
            {
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PORTAL_ROOT_OBJECT", "PORTAL_PRNTOBJNAME", "", "PORTAL_PRODUCT", "PT"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PT_PEOPLETOOLS", "PORTAL_PRNTOBJNAME", "PORTAL_ROOT_OBJECT", "PORTAL_PRODUCT", "PT"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PTACM_MANAGER", "PORTAL_PRNTOBJNAME", "PT_PEOPLETOOLS", "PORTAL_PRODUCT", "PT"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PTACM_UTILITIES", "PORTAL_PRNTOBJNAME", "PTACM_MANAGER", "PORTAL_PRODUCT", "PT"),
            },
            ["PSPRSMPERM"] = new(),
            ["PSPRSMSYSATTRVL"] = new(),
            ["PSPRSMATTRVAL"] = new(),
            ["PSPRSMATTR"] = new(),
            ["PSPRSMSYSATTR"] = new(),
            ["PSMENUITEM"] = new() { R("MENUNAME", "UTILITIES", "BARNAME", "USE", "ITEMNAME", "PTS_SRCHCFG_SRCH", "PNLGRPNAME", "PTS_SRCHCFG_SRCH", "MARKET", "GBL") },
            ["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "PTS_SRCHCFG_SRCH", "MARKET", "GBL") },
        };
        var db = FakeDb.Create(tables);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["records/WEBLIB_ZZ_IS/ISCRIPT1.FieldFormula.pcode"] = "Function IScript_Hello()\n   %Response.Write(\"ZZ_IS hello \" | %UserId);\nEnd-Function;\n\nFunction IScript_Two()\n   %Response.Write(\"ZZ_IS two \" | %UserId);\nEnd-Function;\n",
        };
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ManagedPlan Plan(IManagedDefinition type, string path, string? before, string? after) =>
            type.Plan(new ManagedContext(path, before, after, db, p => files.TryGetValue(p, out var t) ? t : null, changed.Contains,
                folder => files.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList()));
        void Write(string file, ManagedPlan p)
        {
            Console.WriteLine($"live {file}: action={p.Action} canApply={p.CanApply} ops={string.Join(" | ", p.Operations)} problems={string.Join(" | ", p.Problems)} " +
                              $"waiting={string.Join(" | ", p.Waiting.Select(w => w.Message))} warnings={string.Join(" | ", p.Warnings)}");
            string res = Path.Combine(dir, file.Replace(".pcode", ".res"));
            File.WriteAllText(Path.Combine(dir, file), p.Program ?? "");
            File.WriteAllText(Path.Combine(dir, file.Replace(".pcode", "-run.pcode")), (p.Program ?? "") + State(res));
        }
        var pl = new PermissionListChanges();
        var cref = new ContentReferenceChanges();
        string Web(params string[] fns) => fns.Length == 0 ? "web_libraries: []\n" :
            "web_libraries:\n- weblib: WEBLIB_ZZ_IS\n  field: ISCRIPT1\n  event: FieldFormula\n  functions:\n" + string.Join("", fns.Select(f => $"  - {f}\n"));
        void Grant(string cls, string fn) => tables["PSAUTHITEM"].Add(R("CLASSID", cls, "MENUNAME", "WEBLIB_ZZ_IS", "BARNAME", "ISCRIPT1", "BARITEMNAME", "FieldFormula",
            "PNLITEMNAME", fn, "DISPLAYONLY", "0", "AUTHORIZEDACTIONS", "4"));

        // 1: a new permission list with web library access.
        string plHead = "permission_list: ZZ_IS_PL\ndescription: ZZ_IS iScript test\ntimeout_minutes: 0\n";
        Write("is-1-pl-create.pcode", Plan(pl, "permission_lists/ZZ_IS_PL.yaml", null, plHead + Web("IScript_Hello")));
        tables["PSCLASSDEFN"].Add(R("CLASSID", "ZZ_IS_PL"));
        Grant("ZZ_IS_PL", "IScript_Hello");

        // 2: ALLPAGES gains both functions (the synced file is cut down to the part that matters: the plan only adds by key).
        string apHead = "permission_list: ALLPAGES\ndescription: All Pages\ntimeout_minutes: 0\n";
        Write("is-2-allpages-add.pcode", Plan(pl, "permission_lists/ALLPAGES.yaml", apHead + Web(), apHead + Web("IScript_Hello", "IScript_Two")));
        Grant("ALLPAGES", "IScript_Hello");
        Grant("ALLPAGES", "IScript_Two");

        // 3: ALLPAGES loses IScript_Two (Delete_Ait in a list of thousands of rows).
        Write("is-3-allpages-remove.pcode", Plan(pl, "permission_lists/ALLPAGES.yaml", apHead + Web("IScript_Hello", "IScript_Two"), apHead + Web("IScript_Hello")));
        tables["PSAUTHITEM"].RemoveAll(r => r["CLASSID"] == "ALLPAGES" && r["PNLITEMNAME"] == "IScript_Two");

        // 4: the iScript content reference, secured by ZZ_IS_PL.
        string path = Folder + "ZZ_IS_CREF.yaml";
        string v1 = "content_reference: ZZ_IS_CREF\nportal: EMPLOYEE\nlabel: ZZ IS Hello\ndescription: ZZ_IS iScript cref\nsequence: 50\n" +
                    "security:\n  permission_lists:\n  - ZZ_IS_PL\ntarget:\n  type: iscript\n  iscript: " + Hello + "\n";
        Write("is-4-cref-create.pcode", Plan(cref, path, null, v1));
        tables["PSPRSMDEFN"].Add(Cref("USCR", "WEBLIB_ZZ_IS", "ISCRIPT1", "FieldFormula", "IScript_Hello", "s/" + Hello));
        tables["PSPRSMPERM"].Add(R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_IS_CREF", "PORTAL_PERMNAME", "ZZ_IS_PL", "PORTAL_PERMTYPE", "P"));
        string s1 = "content_reference: ZZ_IS_CREF\nportal: EMPLOYEE\nlabel: ZZ IS Hello\ndescription: ZZ_IS iScript cref\nparent: PTACM_UTILITIES\nsequence: 50\n" +
                    "product: PT\ntemplate_name: DEFAULT_TEMPLATE\nsecurity:\n  permission_lists:\n  - ZZ_IS_PL\n" +
                    "target:\n  type: iscript\n  iscript: " + Hello + "\n  node: LOCAL_NODE\n  template: HTML\n  usage: TARG\n  storage: RMTE\n";

        // 5: another function of the same program.
        string s2 = s1.Replace(Hello, Two);
        Write("is-5-cref-retarget.pcode", Plan(cref, path, s1, s2));
        tables["PSPRSMDEFN"].RemoveAt(tables["PSPRSMDEFN"].Count - 1);
        tables["PSPRSMDEFN"].Add(Cref("USCR", "WEBLIB_ZZ_IS", "ISCRIPT1", "FieldFormula", "IScript_Two", "s/" + Two));

        // 6: switch to a component.
        string s3 = s2.Replace("  type: iscript\n  iscript: " + Two + "\n", "  type: component\n  menu: UTILITIES\n  component: PTS_SRCHCFG_SRCH\n  market: GBL\n");
        Write("is-6-cref-to-component.pcode", Plan(cref, path, s2, s3));
        tables["PSPRSMDEFN"].RemoveAt(tables["PSPRSMDEFN"].Count - 1);
        tables["PSPRSMDEFN"].Add(Cref("UPGE", "UTILITIES", "PTS_SRCHCFG_SRCH", "GBL", " ", "c/UTILITIES.PTS_SRCHCFG_SRCH.GBL"));

        // 7: and back to the first iScript.
        Write("is-7-cref-to-iscript.pcode", Plan(cref, path, s3, s1));
        tables["PSPRSMDEFN"].RemoveAt(tables["PSPRSMDEFN"].Count - 1);
        tables["PSPRSMDEFN"].Add(Cref("USCR", "WEBLIB_ZZ_IS", "ISCRIPT1", "FieldFormula", "IScript_Hello", "s/" + Hello));

        // 8-10: clean up.
        Write("is-8-cref-delete.pcode", Plan(cref, path, s1, null));
        Write("is-9-allpages-remove.pcode", Plan(pl, "permission_lists/ALLPAGES.yaml", apHead + Web("IScript_Hello"), apHead + Web()));
        Write("is-10-pl-delete.pcode", Plan(pl, "permission_lists/ZZ_IS_PL.yaml", plHead + Web("IScript_Hello"), null));
    }

    static string State(string res) =>
        "\nLocal File &arOut = GetFile(\"" + res + "\", \"W\", %FilePath_Absolute);\n" +
        "&arOut.WriteLine(&result);\n" +
        "Local SQL &arQ;\nLocal string &a1, &a2, &a3, &a4, &a5, &a6, &a7, &a8;\n" +
        Q("SELECT CLASSID, MENUNAME, BARNAME, BARITEMNAME, PNLITEMNAME, TO_CHAR(DISPLAYONLY), TO_CHAR(AUTHORIZEDACTIONS), ' ' FROM PSAUTHITEM WHERE MENUNAME = 'WEBLIB_ZZ_IS' OR CLASSID = 'ZZ_IS_PL'", "AUTHITEM", 7) +
        Q("SELECT CLASSID, CLASSDEFNDESC, TO_CHAR(VERSION), ' ', ' ', ' ', ' ', ' ' FROM PSCLASSDEFN WHERE CLASSID = 'ZZ_IS_PL'", "CLASS", 3) +
        Q("SELECT TO_CHAR(COUNT(*)), ' ', ' ', ' ', ' ', ' ', ' ', ' ' FROM PSAUTHITEM WHERE CLASSID = 'ALLPAGES'", "ALLPAGES_ROWS", 1) +
        Q("SELECT PORTAL_OBJNAME, PORTAL_PRNTOBJNAME, PORTAL_CREF_URLT, PORTAL_URI_SEG1 || '.' || PORTAL_URI_SEG2 || '.' || PORTAL_URI_SEG3 || '.' || PORTAL_URI_SEG4 || '|', PORTAL_URLTEXT, TO_CHAR(PORTAL_URL_CHKSUM), PORTAL_LABEL, TO_CHAR(PORTAL_SEQ_NUM) FROM PSPRSMDEFN WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_IS%'", "DEFN", 8) +
        Q("SELECT PORTAL_OBJNAME, PORTAL_CNTPRV_NAM, PORTAL_CREF_TMPT, PORTAL_CREF_USGT, PORTAL_CREF_STGT, PORTAL_TEMPL_NAME, PORTAL_PRODUCT, OPRID FROM PSPRSMDEFN WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_IS%'", "DEFN2", 8) +
        Q("SELECT PORTAL_OBJNAME, PORTAL_PERMNAME, PORTAL_PERMTYPE, ' ', ' ', ' ', ' ', ' ' FROM PSPRSMPERM WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_IS%'", "PERM", 3) +
        Q("SELECT PORTAL_OBJNAME, PORTAL_ATTR_NAM, PORTAL_ATTR_VAL, ' ', ' ', ' ', ' ', ' ' FROM PSPRSMSYSATTRVL WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_IS%'", "SYSATTRVL", 3) +
        "&arOut.Close();\n";

    static string Q(string sql, string tag, int n)
    {
        var vars = string.Join(", ", Enumerable.Range(1, 8).Select(i => "&a" + i));
        var shown = string.Join(" | \" | \" | ", Enumerable.Range(1, n).Select(i => "&a" + i));
        return $"&arQ = CreateSQL(\"{sql}\");\nWhile &arQ.Fetch({vars})\n   &arOut.WriteLine(\"{tag} \" | {shown});\nEnd-While;\n&arQ.Close();\n";
    }

    static Dictionary<string, string> Cref(string urlType, string s1, string s2, string s3, string s4, string url) =>
        R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_IS_CREF", "PORTAL_PRNTOBJNAME", "PTACM_UTILITIES", "PORTAL_LABEL", "ZZ IS Hello",
          "DESCR254", "ZZ_IS iScript cref", "PORTAL_SEQ_NUM", "50", "PORTAL_ISPUBLIC", "0", "PORTAL_CREF_URLT", urlType, "PORTAL_URI_SEG1", s1, "PORTAL_URI_SEG2", s2,
          "PORTAL_URI_SEG3", s3, "PORTAL_URI_SEG4", s4, "PORTAL_URLTEXT", url, "PORTAL_PRODUCT", "PT");

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
