using AppRefiner.CodeAssist.Managed;
using System.Text;

// Writes the live test programs for ZZ_XL_G1 (translate values) and ZZ_XL_G2 (format / owner id), run by hand through
// pcrun-auto against EP92U058. Each program writes &result and the field's PSDBFIELD / PSXLATITEM / PSXLATDEFN rows to <file>.res.
static class LiveXlatGen
{
    public static void Run(string dir)
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSDBFIELD"] = new(), ["PSXLATITEM"] = new() { R("FIELDNAME", "OBJECTOWNERID", "FIELDVALUE", "PPT") }, ["PSXLATDEFN"] = new(), ["PSRECFIELD"] = new(),
        };
        var db = FakeDb.Create(tables);
        var type = new FieldDefinitionChanges();
        ManagedPlan Plan(string path, string? before, string? after) =>
            type.Plan(new ManagedContext(path, before, after, db, _ => null, _ => false, _ => Array.Empty<string>()));
        void Write(string file, ManagedPlan p, Func<string, string>? edit = null)
        {
            Console.WriteLine($"live {file}: canApply={p.CanApply} selfCommits={p.SelfCommits} ops={string.Join(" | ", p.Operations)} problems={string.Join(" | ", p.Problems)} warnings={string.Join(" | ", p.Warnings)}");
            string res = (dir + "/" + file.Replace(".pcode", ".res")).Replace('\\', '/');
            string tail = $"\nLocal File &arOut = GetFile(\"{res}\", \"W\", %FilePath_Absolute);\n&arOut.WriteLine(&result);\n" +
                          "Local SQL &arQ;\nLocal string &a1, &a2, &a3, &a4, &a5, &a6, &a7;\n" +
                          "&arQ = CreateSQL(\"SELECT FIELDNAME, FIELDTYPE, LENGTH, FORMAT, '[' || OBJECTOWNERID || ']', VERSION, LASTUPDOPRID FROM PSDBFIELD WHERE FIELDNAME LIKE 'ZZ_XL_G%' ORDER BY 1\");\n" +
                          "While &arQ.Fetch(&a1, &a2, &a3, &a4, &a5, &a6, &a7)\n   &arOut.WriteLine(\"FIELD \" | &a1 | \" type=\" | &a2 | \" len=\" | &a3 | \" format=\" | &a4 | \" owner=\" | &a5 | \" v=\" | &a6 | \" \" | &a7);\nEnd-While;\n&arQ.Close();\n" +
                          "&arQ = CreateSQL(\"SELECT FIELDNAME, FIELDVALUE, TO_CHAR(EFFDT, 'YYYY-MM-DD'), EFF_STATUS, XLATLONGNAME, XLATSHORTNAME, SYNCID FROM PSXLATITEM WHERE FIELDNAME LIKE 'ZZ_XL_G%' ORDER BY 1, 2, 3\");\n" +
                          "While &arQ.Fetch(&a1, &a2, &a3, &a4, &a5, &a6, &a7)\n   &arOut.WriteLine(\"XLAT \" | &a1 | \" \" | &a2 | \" \" | &a3 | \" \" | &a4 | \" [\" | &a5 | \"] [\" | &a6 | \"] sync=\" | &a7);\nEnd-While;\n&arQ.Close();\n" +
                          "&arQ = CreateSQL(\"SELECT FIELDNAME, VERSION FROM PSXLATDEFN WHERE FIELDNAME LIKE 'ZZ_XL_G%' ORDER BY 1\");\n" +
                          "While &arQ.Fetch(&a1, &a2)\n   &arOut.WriteLine(\"XLATDEFN \" | &a1 | \" v=\" | &a2);\nEnd-While;\n&arQ.Close();\n&arOut.Close();\n";
            string program = p.Program ?? "";
            if (edit != null) program = edit(program);
            File.WriteAllText(Path.Combine(dir, file), program + tail, new UTF8Encoding(false));
        }
        string Tv(string value, string longName, string shortName, string date = "1900-01-01", string status = "active") =>
            $"- value: \"{value}\"\n  effective_date: {date}\n  status: {status}\n  long: {longName}\n  short: {shortName}\n";
        string G1(string label, string translates) =>
            $"field: ZZ_XL_G1\ntype: char\nlength: 4\nformat: 0\nlabels:\n- id: ZZ_XL_G1\n  long: {label}\n  short: Pay\n  default: true\n" + (translates.Length > 0 ? "translate_values:\n" + translates : "");
        string G2(string format, string owner) =>
            $"field: ZZ_XL_G2\ntype: char\nlength: 30\nformat: {format}\n{owner}labels:\n- id: ZZ_XL_G2\n  long: XL Comment\n  short: Comment\n  default: true\n";

        string v1 = G1("Pay Method", Tv("CASH", "Cash \"quoted\" & 'single'", "Cash") + Tv("CHK", "Cheque", "Chq") + Tv("EFT", "Electronic Transfer", "EFT"));
        Write("xl-l1-create-g1.pcode", Plan("fields/ZZ_XL_G1.yaml", null, v1));
        Write("xl-l1b-create-g2.pcode", Plan("fields/ZZ_XL_G2.yaml", null, G2("6", "owner_id: PPT\n")));
        tables["PSDBFIELD"].Add(R("FIELDNAME", "ZZ_XL_G1", "FIELDTYPE", "0", "LENGTH", "4", "DECIMALPOS", "0"));
        tables["PSDBFIELD"].Add(R("FIELDNAME", "ZZ_XL_G2", "FIELDTYPE", "0", "LENGTH", "30", "DECIMALPOS", "0"));
        tables["PSXLATDEFN"].Add(R("FIELDNAME", "ZZ_XL_G1"));
        // 2. translate values only (UpdateDefn is the run's first write): change CASH, remove CHK, add WIRE and a 2025 CASH row.
        string v2 = G1("Pay Method", Tv("CASH", "Cash payment", "Cash2", "1900-01-01", "inactive") + Tv("CASH", "Cash again", "Cash", "2025-01-01") + Tv("EFT", "Electronic Transfer", "EFT") + Tv("WIRE", "Wire", "Wire"));
        Write("xl-l2-update-values.pcode", Plan("fields/ZZ_XL_G1.yaml", v1, v2));
        // Negative control (run with --hostrollback): the same plan with a failing step first; the translate step must not run.
        string v2b = v2.Replace("Pay Method", "Pay Method X");
        Write("xl-ctl-skip.pcode", Plan("fields/ZZ_XL_G1.yaml", v2, v2b.Replace(Tv("WIRE", "Wire", "Wire"), "")),
            p => p.Replace("UpsertFieldLabel(\"ZZ_XL_G1\", \"ZZ_XL_G1\"", "UpsertFieldLabel(\"ZZ_XL_NOFIELD\", \"ZZ_XL_G1\""));
        // 3. label change + a new value: the field's steps first, the translate save last.
        string v3 = G1("Payment Method", Tv("CASH", "Cash payment", "Cash2", "1900-01-01", "inactive") + Tv("CASH", "Cash again", "Cash", "2025-01-01") + Tv("EFT", "Electronic Transfer", "EFT") + Tv("WIRE", "Wire", "Wire") + Tv("CARD", "Card", "Card"));
        Write("xl-l3-update-label-and-value.pcode", Plan("fields/ZZ_XL_G1.yaml", v2, v3));
        // 4. remove every value.
        Write("xl-l4-remove-all.pcode", Plan("fields/ZZ_XL_G1.yaml", v3, G1("Payment Method", "")));
        // 5. format 6 -> 1 (name) and clear the owner id.
        Write("xl-l5-format-owner.pcode", Plan("fields/ZZ_XL_G2.yaml", G2("6", "owner_id: PPT\n"), G2("1", "")));
        // 6. first values again on the existing field (CreateDefn + SaveNewDefn), then delete both fields.
        tables["PSXLATDEFN"].Clear();
        string v6 = G1("Payment Method", Tv("Y", "Yes", "Yes"));
        Write("xl-l6-first-values.pcode", Plan("fields/ZZ_XL_G1.yaml", G1("Payment Method", ""), v6));
        tables["PSXLATDEFN"].Add(R("FIELDNAME", "ZZ_XL_G1"));
        Write("xl-l7-delete-g1.pcode", Plan("fields/ZZ_XL_G1.yaml", v6, null));
        Write("xl-l7b-delete-g2.pcode", Plan("fields/ZZ_XL_G2.yaml", G2("1", ""), null));
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
