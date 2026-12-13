using AppRefiner.CodeAssist.Managed;

// Writes the live test programs for portal folders (run by hand through pcrun-auto against EP92U058, PF_LIVE_DIR).
static class LiveFolderGen
{
    const string Ptacm = "portal_registry/EMPLOYEE/PT_PEOPLETOOLS/PTACM_MANAGER/PTACM_UTILITIES/";

    public static void Run(string dir)
    {
        var defn = new List<Dictionary<string, string>>
        {
            R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PORTAL_ROOT_OBJECT", "PORTAL_PRNTOBJNAME", "", "PORTAL_PRODUCT", "PT"),
            R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PT_PEOPLETOOLS", "PORTAL_PRNTOBJNAME", "PORTAL_ROOT_OBJECT", "PORTAL_PRODUCT", "PT"),
            R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PTACM_MANAGER", "PORTAL_PRNTOBJNAME", "PT_PEOPLETOOLS", "PORTAL_PRODUCT", "PT"),
            R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PTACM_UTILITIES", "PORTAL_PRNTOBJNAME", "PTACM_MANAGER", "PORTAL_PRODUCT", "PT", "PORTAL_SEQ_NUM", "10"),
            // The probe's folder, as the fake database sees it: empty (the real one still holds ZZ_PF_CREF, so the program's own check refuses).
            R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "ZZ_PF_FOLDER", "PORTAL_PRNTOBJNAME", "PTACM_UTILITIES", "PORTAL_LABEL", "ZZ PF Folder Two",
              "PORTAL_SEQ_NUM", "95", "PORTAL_ISPUBLIC", "0"),
        };
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPRSMDEFN"] = defn,
            ["PSPRSMPERM"] = new(),
            ["PSPRSMSYSATTRVL"] = new(),
            ["PSPRSMATTRVAL"] = new(),
            ["PSPRSMATTR"] = new(),
            ["PSPRSMSYSATTR"] = new() { R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "X", "PORTAL_ATTR_NAM", "PORTAL_HIDE_FROM_NAV") },
            ["PSMENUITEM"] = new() { R("MENUNAME", "UTILITIES", "BARNAME", "USE", "ITEMNAME", "PTS_SRCHCFG_SRCH", "PNLGRPNAME", "PTS_SRCHCFG_SRCH", "MARKET", "GBL") },
            ["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "PTS_SRCHCFG_SRCH", "MARKET", "GBL") },
            ["PSCLASSDEFN"] = new() { R("CLASSID", "ALLPAGES") },
            ["PSROLEDEFN"] = new() { R("ROLENAME", "PeopleSoft Landing Page") },
        };
        var db = FakeDb.Create(tables);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ManagedPlan Plan(IManagedDefinition type, string path, string? before, string? after) =>
            type.Plan(new ManagedContext(path, before, after, db, p => files.TryGetValue(p, out var t) ? t : null, changed.Contains,
                folder => files.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList()));
        void Write(string file, ManagedPlan p)
        {
            Console.WriteLine($"live {file}: action={p.Action} canApply={p.CanApply} ops={string.Join(" | ", p.Operations)} problems={string.Join(" | ", p.Problems)} waiting={string.Join(" | ", p.Waiting.Select(w => w.Message))}");
            string res = Path.Combine(dir, file.Replace(".pcode", ".res"));
            File.WriteAllText(Path.Combine(dir, file), p.Program ?? "");
            File.WriteAllText(Path.Combine(dir, file.Replace(".pcode", "-run.pcode")), (p.Program ?? "") + State(res));
        }
        var folders = new PortalFolderChanges();
        var crefs = new ContentReferenceChanges();

        // G1: delete the probe folder while the probe's cref is still in it: the program's check refuses before DeleteDefn.
        string probeFolder = Ptacm + "ZZ_PF_FOLDER/_folder.yaml";
        Write("pf-g1-delete-nonempty.pcode", Plan(folders, probeFolder, "folder: ZZ_PF_FOLDER\nportal: EMPLOYEE\nlabel: ZZ PF Folder Two\n", null));

        // G2: delete the probe cref (content reference kind), G3: then the folder.
        defn.Add(R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_PF_CREF", "PORTAL_PRNTOBJNAME", "ZZ_PF_FOLDER", "PORTAL_LABEL", "ZZ PF Cref"));
        Write("pf-g2-delete-probe-cref.pcode", Plan(crefs, Ptacm + "ZZ_PF_FOLDER/ZZ_PF_CREF.yaml", "content_reference: ZZ_PF_CREF\nportal: EMPLOYEE\nlabel: ZZ PF Cref\n", null));
        defn.RemoveAll(r => r["PORTAL_OBJNAME"] == "ZZ_PF_CREF");
        Write("pf-g3-delete-probe-folder.pcode", Plan(folders, probeFolder, "folder: ZZ_PF_FOLDER\nportal: EMPLOYEE\nlabel: ZZ PF Folder Two\n", null));
        defn.RemoveAll(r => r["PORTAL_OBJNAME"] == "ZZ_PF_FOLDER");

        // G4: create ZZ_PF_GEN under PTACM_UTILITIES; G5: a content reference in it (planned first while the folder is only the agent's file: waits).
        string genPath = Ptacm + "ZZ_PF_GEN/_folder.yaml";
        string gen = "folder: ZZ_PF_GEN\nportal: EMPLOYEE\nlabel: ZZ PF Gen\ndescription: ZZ PF generated folder\nsequence: 80\nsecurity:\n  permission_lists:\n  - ALLPAGES\n";
        string crefPath = Ptacm + "ZZ_PF_GEN/ZZ_PF_GCREF.yaml";
        string cref = "content_reference: ZZ_PF_GCREF\nportal: EMPLOYEE\nlabel: ZZ PF Gen Cref\nsecurity:\n  permission_lists:\n  - ALLPAGES\n" +
                      "target:\n  type: component\n  menu: UTILITIES\n  component: PTS_SRCHCFG_SRCH\n  market: GBL\n";
        files[genPath] = gen;
        changed.Add(genPath);
        var waiting = Plan(crefs, crefPath, null, cref);
        Console.WriteLine($"live pre-G5 (folder not applied yet): waiting={string.Join(" | ", waiting.Waiting.Select(w => w.SatisfiedBy))} program={(waiting.Program == null ? "none" : "yes")}");
        Write("pf-g4-create-folder.pcode", Plan(folders, genPath, null, gen));
        defn.Add(R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "ZZ_PF_GEN", "PORTAL_PRNTOBJNAME", "PTACM_UTILITIES", "PORTAL_LABEL", "ZZ PF Gen",
            "DESCR254", "ZZ PF generated folder", "PORTAL_SEQ_NUM", "80", "PORTAL_ISPUBLIC", "0", "PORTAL_PRODUCT", "PT"));
        tables["PSPRSMPERM"].Add(R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "ZZ_PF_GEN", "PORTAL_PERMNAME", "ALLPAGES", "PORTAL_PERMTYPE", "P"));
        Write("pf-g5-create-cref.pcode", Plan(crefs, crefPath, null, cref));
        defn.Add(R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_PF_GCREF", "PORTAL_PRNTOBJNAME", "ZZ_PF_GEN", "PORTAL_LABEL", "ZZ PF Gen Cref"));

        // G6: update the folder (label, description, sequence, a role, an attribute, hidden then not).
        string synced = "folder: ZZ_PF_GEN\nportal: EMPLOYEE\nlabel: ZZ PF Gen\ndescription: ZZ PF generated folder\nparent: PTACM_UTILITIES\nsequence: 80\nproduct: PT\n" +
                        "security:\n  permission_lists:\n  - ALLPAGES\n";
        string edited = synced.Replace("label: ZZ PF Gen", "label: ZZ PF Gen Two").Replace("description: ZZ PF generated folder", "description: ZZ PF edited")
            .Replace("sequence: 80", "sequence: 85") + "  roles:\n  - PeopleSoft Landing Page\nattributes:\n  ZZ_PF_NOTE: hello\n";
        Write("pf-g6-update-folder.pcode", Plan(folders, genPath, synced, edited));

        // G7: delete the folder while the cref is still there (planning refuses: shown), then delete cref, then the folder.
        files.Clear();
        changed.Clear();
        var refused = Plan(folders, genPath, edited, null);
        Console.WriteLine($"live pre-G8 (cref not deleted): problems={string.Join(" | ", refused.Problems)}");
        changed.Add(crefPath);
        var waits = Plan(folders, genPath, edited, null);
        Console.WriteLine($"live pre-G8 (cref deleted in the same changes): waiting={string.Join(" | ", waits.Waiting.Select(w => w.SatisfiedBy))}");
        Write("pf-g7-delete-cref.pcode", Plan(crefs, crefPath, cref, null));
        defn.RemoveAll(r => r["PORTAL_OBJNAME"] == "ZZ_PF_GCREF");
        Write("pf-g8-delete-folder.pcode", Plan(folders, genPath, edited, null));
    }

    static string State(string res) =>
        "\nLocal File &arOut = GetFile(\"" + res + "\", \"W\", %FilePath_Absolute);\n" +
        "&arOut.WriteLine(&result);\n" +
        "Local SQL &arQ;\nLocal string &a1, &a2, &a3, &a4, &a5, &a6, &a7, &a8;\n" +
        Q("SELECT PORTAL_OBJNAME, PORTAL_REFTYPE, PORTAL_PRNTOBJNAME, PORTAL_LABEL, DESCR254, TO_CHAR(PORTAL_SEQ_NUM), TO_CHAR(PORTAL_ISPUBLIC), PORTAL_PRODUCT FROM PSPRSMDEFN WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_PF%'", "DEFN", 8) +
        Q("SELECT PORTAL_OBJNAME, PORTAL_REFTYPE, PORTAL_PERMNAME, PORTAL_PERMTYPE, ' ', ' ', ' ', ' ' FROM PSPRSMPERM WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_PF%'", "PERM", 4) +
        Q("SELECT PORTAL_OBJNAME, PORTAL_REFTYPE, PORTAL_ATTR_NAM, PORTAL_ATTR_VAL, ' ', ' ', ' ', ' ' FROM PSPRSMSYSATTRVL WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_PF%'", "SYSATTRVL", 4) +
        Q("SELECT PORTAL_OBJNAME, PORTAL_REFTYPE, PORTAL_ATTR_NAM, PORTAL_ATTR_VAL, ' ', ' ', ' ', ' ' FROM PSPRSMATTRVAL WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_PF%'", "ATTRVAL", 4) +
        Q("SELECT PORTAL_OBJNAME, PORTAL_REFTYPE, PORTAL_ATTR_NAM, ' ', ' ', ' ', ' ', ' ' FROM PSPRSMATTR WHERE PORTAL_NAME = 'EMPLOYEE' AND PORTAL_OBJNAME LIKE 'ZZ_PF%'", "ATTR", 3) +
        Q("SELECT OBJECTTYPENAME, TO_CHAR(VERSION), ' ', ' ', ' ', ' ', ' ', ' ' FROM PSVERSION WHERE OBJECTTYPENAME = 'PRSM'", "PSVERSION", 2) +
        "&arOut.Close();\n";

    static string Q(string sql, string tag, int n)
    {
        var vars = string.Join(", ", Enumerable.Range(1, 8).Select(i => "&a" + i));
        var shown = string.Join(" | \" | \" | ", Enumerable.Range(1, n).Select(i => "&a" + i));
        return $"&arQ = CreateSQL(\"{sql}\");\nWhile &arQ.Fetch({vars})\n   &arOut.WriteLine(\"{tag} \" | {shown});\nEnd-While;\n&arQ.Close();\n";
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
