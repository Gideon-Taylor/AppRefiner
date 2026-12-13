using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync.Handlers;

// Writes the live test programs for Task 7 pages (run by hand through pcrun-auto against EP92U058).
static class LivePageGen
{
    public const string Sub = "page: ZZ_C7_SUB\ntype: subpage\ndescription: C7 subpage\nsize: {width: 300, height: 40}\ncontrols:\n- static_text: C7 subpage text\n  at: [4, 4]\n";
    public const string Sec = "page: ZZ_C7_SEC\ntype: secondary\ndescription: C7 secondary\ncontrols:\n- static_text: C7 secondary text\n- edit_box: ZZ_D2_WRK.DESCR100\n";
    public const string All = """
        page: ZZ_C7_ALL
        description: C7 every type
        controls:
        - static_text: C7 every type
          at: [8, 8]
        - frame: ''
          at: [8, 24]
          size: [600, 44]
          controls:
          - edit_box: ZZ_D2_WRK.DESCR100
            label: C7 message
        - group_box: C7 group box
          at: [8, 76]
          size: [600, 200]
          controls:
          - drop_down: CS_CONT_SRCH_WK.EFF_STATUS
            at: [148, 100]
          - long_edit: CS_CONT_SRCH_WK.DESCRLONG
          - check_box: CS_CONT_SRCH_WK.EFF_STATUS
            on_value: A
            off_value: I
          - radio_button: CS_CONT_SRCH_WK.EFF_STATUS
            value: A
            label: C7 active
          - radio_button: CS_CONT_SRCH_WK.EFF_STATUS
            at: [260, 204]
            value: I
          - push_button: ZZ_D2_WRK.SAVE_PB
            at: [148, 228]
            label: C7 button
        - horizontal_rule: ''
        - subpage: ZZ_C7_SUB
        - secondary_page: ZZ_C7_SEC
        - grid: ZZ_C7_GRID
          record: PSLANGUAGES
          label: C7 grid
          size: [400, 108]
          columns:
          - edit_box: PSLANGUAGES.LANGUAGE_CD
            size: [60, 15]
          - edit_box: PSLANGUAGES.ISO_LOCALE
        - scroll_area: PSCLASSDEFN
          label: C7 scroll area
          size: [600, 120]
          controls:
          - edit_box: PSCLASSDEFN.CLASSID
        """;

    public static void Run(string dir)
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPNLDEFN"] = new(),
            ["PSRECDEFN"] = new()
            {
                R("RECNAME", "ZZ_D2_WRK", "RECTYPE", "2"), R("RECNAME", "CS_CONT_SRCH_WK", "RECTYPE", "2"),
                R("RECNAME", "PSLANGUAGES", "RECTYPE", "0"), R("RECNAME", "PSCLASSDEFN", "RECTYPE", "0"),
            },
            ["PSRECFIELD"] = new()
            {
                R("RECNAME", "ZZ_D2_WRK", "FIELDNAME", "DESCR100", "USEEDIT", "0"), R("RECNAME", "ZZ_D2_WRK", "FIELDNAME", "SAVE_PB", "USEEDIT", "0"),
                R("RECNAME", "CS_CONT_SRCH_WK", "FIELDNAME", "EFF_STATUS", "USEEDIT", "8389120"), R("RECNAME", "CS_CONT_SRCH_WK", "FIELDNAME", "DESCRLONG", "USEEDIT", "8388608"),
                R("RECNAME", "PSLANGUAGES", "FIELDNAME", "LANGUAGE_CD", "USEEDIT", "1"), R("RECNAME", "PSLANGUAGES", "FIELDNAME", "ISO_LOCALE", "USEEDIT", "0"),
                R("RECNAME", "PSCLASSDEFN", "FIELDNAME", "CLASSID", "USEEDIT", "1"),
            },
            ["PSDBFIELD"] = new()
            {
                R("FIELDNAME", "DESCR100", "LENGTH", "100"), R("FIELDNAME", "SAVE_PB", "LENGTH", "1"), R("FIELDNAME", "EFF_STATUS", "LENGTH", "1"),
                R("FIELDNAME", "DESCRLONG", "LENGTH", "0"), R("FIELDNAME", "LANGUAGE_CD", "LENGTH", "3"), R("FIELDNAME", "ISO_LOCALE", "LENGTH", "10"),
                R("FIELDNAME", "CLASSID", "LENGTH", "30"),
            },
            ["PSPNLGROUP"] = new(), ["PSPNLGRPDEFN"] = new(), ["PSPNLFIELD"] = new(), ["PSPCMPROG"] = new(), ["PSCONTDEFN"] = new(),
        };
        var db = FakeDb.Create(tables);
        var type = new PageChanges();
        void Write(string file, string page, string? before, string? after, string[] pages)
        {
            var p = type.Plan(new ManagedContext(PageSyncHandler.PathFor(page), before, after, db, _ => null, _ => false, _ => new List<string>()));
            Console.WriteLine($"live {file}: canApply={p.CanApply} problems={string.Join(" | ", p.Problems)} warnings={string.Join(" | ", p.Warnings)}");
            foreach (var o in p.Operations) Console.WriteLine("   op: " + o);
            File.WriteAllText(Path.Combine(dir, file + ".pcode"), p.Program ?? "");
            File.WriteAllText(Path.Combine(dir, file + "-run.pcode"), (p.Program ?? "") + Tail(dir, file, pages));
        }
        string spec = PageTests.SpecPage.Replace("ZZ_DEMO_WRK", "ZZ_D2_WRK").Replace("Demo page", "C7 spec page");
        Write("c7-1-sub", "ZZ_C7_SUB", null, Sub, new[] { "ZZ_C7_SUB" });
        Write("c7-2-sec", "ZZ_C7_SEC", null, Sec, new[] { "ZZ_C7_SEC" });
        Write("c7-3-pg", "ZZ_C7_PG", null, spec, new[] { "ZZ_C7_PG" });
        tables["PSPNLDEFN"] = new() { R("PNLNAME", "ZZ_C7_SUB", "PNLTYPE", "1", "PANELRIGHT", "300", "PANELBOTTOM", "40"), R("PNLNAME", "ZZ_C7_SEC", "PNLTYPE", "2") };
        Write("c7-4-all", "ZZ_C7_ALL", null, All, new[] { "ZZ_C7_ALL" });
        // Deletes (planned as the database will be by then).
        tables["PSPNLDEFN"].Add(R("PNLNAME", "ZZ_C7_PG", "PNLTYPE", "0"));
        tables["PSPNLDEFN"].Add(R("PNLNAME", "ZZ_C7_ALL", "PNLTYPE", "0"));
        tables["PSPCMPROG"] = new() { R("OBJECTID1", "9", "OBJECTVALUE1", "ZZ_C7_PG", "OBJECTID2", "12", "OBJECTVALUE2", "Activate", "OBJECTID3", "0") };
        Write("c7-7-del-pg", "ZZ_C7_PG", spec, null, new[] { "ZZ_C7_PG" });
        Write("c7-7-del-all", "ZZ_C7_ALL", All, null, new[] { "ZZ_C7_ALL" });
        Write("c7-8-del-sub", "ZZ_C7_SUB", Sub, null, new[] { "ZZ_C7_SUB", "ZZ_C7_ALL" });
        Write("c7-8-del-sec", "ZZ_C7_SEC", Sec, null, new[] { "ZZ_C7_SEC" });
    }

    static string Tail(string dir, string file, string[] pages)
    {
        string res = Path.Combine(dir, file + ".res").Replace('\\', '/');
        var sb = new System.Text.StringBuilder();
        sb.Append($"\nLocal File &arOut = GetFile(\"{res}\", \"W\", %FilePath_Absolute);\n&arOut.WriteLine(&result);\n");
        sb.Append("Local SQL &arQ;\nLocal string &a1, &a2, &a3, &a4, &a5, &a6, &a7, &a8;\n");
        foreach (var page in pages)
        {
            sb.Append($"&arQ = CreateSQL(\"SELECT PNLNAME, TO_CHAR(PNLTYPE), TO_CHAR(FIELDCOUNT), TO_CHAR(MAXPNLFLDID), TO_CHAR(PANELRIGHT) || 'x' || TO_CHAR(PANELBOTTOM), DESCR, TO_CHAR(DEFERPROC), ' ' FROM PSPNLDEFN WHERE PNLNAME = '{page}'\");\n");
            sb.Append("While &arQ.Fetch(&a1, &a2, &a3, &a4, &a5, &a6, &a7, &a8)\n   &arOut.WriteLine(\"DEFN \" | &a1 | \" type \" | &a2 | \" count \" | &a3 | \" maxid \" | &a4 | \" size \" | &a5 | \" \" | &a6 | \" defer \" | &a7);\nEnd-While;\n&arQ.Close();\n");
            sb.Append($"&arQ = CreateSQL(\"SELECT TO_CHAR(FIELDNUM), TO_CHAR(FIELDTYPE) || ' L' || TO_CHAR(OCCURSLEVEL), RECNAME || '.' || FIELDNAME, TO_CHAR(FIELDLEFT) || ',' || TO_CHAR(FIELDTOP) || ',' || TO_CHAR(FIELDRIGHT) || ',' || TO_CHAR(FIELDBOTTOM), '[' || LBLTEXT || '] lbl' || TO_CHAR(LBLTYPE), 'sub ' || SUBPNLNAME || ' pf ' || PNLFIELDNAME, 'use ' || TO_CHAR(FIELDUSE) || ' on ' || ONVALUE || '/' || OFFVALUE, 'id ' || TO_CHAR(PNLFLDID) FROM PSPNLFIELD WHERE PNLNAME = '{page}' ORDER BY FIELDNUM\");\n");
            sb.Append("While &arQ.Fetch(&a1, &a2, &a3, &a4, &a5, &a6, &a7, &a8)\n   &arOut.WriteLine(\"PFT \" | &a1 | \" | \" | &a2 | \" | \" | &a3 | \" | \" | &a4 | \" | \" | &a5 | \" | \" | &a6 | \" | \" | &a7 | \" | \" | &a8);\nEnd-While;\n&arQ.Close();\n");
            sb.Append($"SQLExec(\"SELECT TO_CHAR(COUNT(*)) FROM PSPNLCNTRLDATA WHERE PNLNAME = '{page}'\", &a1);\nSQLExec(\"SELECT TO_CHAR(COUNT(*)) FROM PSPNLBTNDATA WHERE PNLNAME = '{page}'\", &a2);\nSQLExec(\"SELECT TO_CHAR(COUNT(*)) FROM PSPCMPROG WHERE OBJECTID1 = 9 AND OBJECTVALUE1 = '{page}'\", &a3);\n");
            sb.Append($"&arOut.WriteLine(\"{page}: PSPNLCNTRLDATA=\" | &a1 | \" PSPNLBTNDATA=\" | &a2 | \" PSPCMPROG=\" | &a3);\n");
        }
        sb.Append("&arOut.Close();\n");
        return sb.ToString();
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
