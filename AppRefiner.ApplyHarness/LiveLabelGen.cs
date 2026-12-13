using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync.Handlers;

// Task 10b fix: label geometry probe page ZZ_LB_PG (create + read back, then delete), run by hand through pcrun-auto against EP92U058.
static class LiveLabelGen
{
    public const string Page = """
        page: ZZ_LB_PG
        description: Label probe
        controls:
        - edit_box: ZZ_D2_WRK.DESCR100
          label: Description
          at: [120, 40]
          size: [200, 18]
        - drop_down: CS_CONT_SRCH_WK.EFF_STATUS
          label: Status
          at: [120, 70]
        - long_edit: CS_CONT_SRCH_WK.DESCRLONG
          label: Long text
          at: [120, 100]
        """;

    public static void Run(string dir)
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPNLDEFN"] = new(),
            ["PSRECDEFN"] = new() { R("RECNAME", "ZZ_D2_WRK", "RECTYPE", "2"), R("RECNAME", "CS_CONT_SRCH_WK", "RECTYPE", "2") },
            ["PSRECFIELD"] = new()
            {
                R("RECNAME", "ZZ_D2_WRK", "FIELDNAME", "DESCR100", "USEEDIT", "0"),
                R("RECNAME", "CS_CONT_SRCH_WK", "FIELDNAME", "EFF_STATUS", "USEEDIT", "8389120"),
                R("RECNAME", "CS_CONT_SRCH_WK", "FIELDNAME", "DESCRLONG", "USEEDIT", "8388608"),
            },
            ["PSRECFIELDDB"] = new(),
            ["PSDBFIELD"] = new() { R("FIELDNAME", "DESCR100", "LENGTH", "100"), R("FIELDNAME", "EFF_STATUS", "LENGTH", "1"), R("FIELDNAME", "DESCRLONG", "LENGTH", "0") },
            ["PSPNLGROUP"] = new(), ["PSPNLGRPDEFN"] = new(), ["PSPNLFIELD"] = new(), ["PSPCMPROG"] = new(), ["PSCONTDEFN"] = new(),
        };
        var db = FakeDb.Create(tables);
        var type = new PageChanges();
        void Write(string file, string? before, string? after)
        {
            var p = type.Plan(new ManagedContext(PageSyncHandler.PathFor("ZZ_LB_PG"), before, after, db, _ => null, _ => false, _ => new List<string>()));
            Console.WriteLine($"live {file}: canApply={p.CanApply} problems={string.Join(" | ", p.Problems)} warnings={string.Join(" | ", p.Warnings)}");
            File.WriteAllText(Path.Combine(dir, file + ".pcode"), (p.Program ?? "") + Tail(dir, file));
        }
        Write("lb-1-create", null, Page);
        tables["PSPNLDEFN"].Add(R("PNLNAME", "ZZ_LB_PG", "PNLTYPE", "0"));
        Write("lb-2-delete", Page, null);
    }

    static string Tail(string dir, string file)
    {
        string res = Path.Combine(dir, file + ".res").Replace('\\', '/');
        return $"\nLocal File &lbOut = GetFile(\"{res}\", \"W\", %FilePath_Absolute);\n&lbOut.WriteLine(&result);\n" +
               "Local SQL &lbQ;\nLocal string &b1, &b2, &b3, &b4, &b5, &b6;\n" +
               "&lbQ = CreateSQL(\"SELECT TO_CHAR(FIELDNUM) || ' type ' || TO_CHAR(FIELDTYPE) || ' lblloc ' || TO_CHAR(LBLLOC) || ' lbltype ' || TO_CHAR(LBLTYPE) || ' udl ' || TO_CHAR(USEDEFAULTLABEL), RECNAME || '.' || FIELDNAME, 'F ' || TO_CHAR(FIELDLEFT) || ',' || TO_CHAR(FIELDTOP) || ',' || TO_CHAR(FIELDRIGHT) || ',' || TO_CHAR(FIELDBOTTOM), 'L ' || TO_CHAR(EDITLBLLEFT) || ',' || TO_CHAR(EDITLBLTOP) || ',' || TO_CHAR(EDITLBLRIGHT) || ',' || TO_CHAR(EDITLBLBOTTOM), '[' || LBLTEXT || '] ' || LABEL_ID, 'pad ' || TO_CHAR(LBLPADSIZE) || ' lst ' || TO_CHAR(LABELSIZETYPE) || ' fst ' || TO_CHAR(FIELDSIZETYPE) || ' style ' || LABELSTYLE FROM PSPNLFIELD WHERE PNLNAME = 'ZZ_LB_PG' ORDER BY FIELDNUM\");\n" +
               "While &lbQ.Fetch(&b1, &b2, &b3, &b4, &b5, &b6)\n   &lbOut.WriteLine(&b1 | \" | \" | &b2 | \" | \" | &b3 | \" | \" | &b4 | \" | \" | &b5 | \" | \" | &b6);\nEnd-While;\n&lbQ.Close();\n" +
               "SQLExec(\"SELECT TO_CHAR(COUNT(*)) FROM PSPNLDEFN WHERE PNLNAME = 'ZZ_LB_PG'\", &b1);\n&lbOut.WriteLine(\"PSPNLDEFN rows: \" | &b1);\n&lbOut.Close();\n";
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
