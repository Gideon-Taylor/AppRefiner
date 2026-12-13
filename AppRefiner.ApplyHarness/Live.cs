using System.Text;
using System.Text.RegularExpressions;
using AppRefiner.CodeAssist.Managed;

static class Live
{
    static readonly string Out = HarnessPaths.Out("live.out");

    public static void Run()
    {
        var baseTables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSRECDEFN"] = new() { R("RECNAME", "ACV_CONFIG_SBR", "RECTYPE", "3"), R("RECNAME", "PSOPRDEFN", "RECTYPE", "0") },
            ["PSDBFIELD"] = new() { R("FIELDNAME", "OPRID"), R("FIELDNAME", "DESCR"), R("FIELDNAME", "EFFDT"), R("FIELDNAME", "EFF_STATUS") },
            ["PSDBFLDLABL"] = new() { R("FIELDNAME", "DESCR", "LABEL_ID", "DESCR") },
        };
        var empty = FakeDb.Create(baseTables);
        var withRecs = new Dictionary<string, List<Dictionary<string, string>>>(baseTables);
        withRecs["PSRECDEFN"] = baseTables["PSRECDEFN"].Concat(new[] { R("RECNAME", "ZZ_AR_TREC", "RECTYPE", "0"), R("RECNAME", "ZZ_AR_TVW", "RECTYPE", "1") }).ToList();
        var existing = FakeDb.Create(withRecs);
        var type = new RecordDefinitionChanges();
        var files = new Dictionary<string, string> { ["records/ZZ_AR_TVW/view.sql"] = "SELECT OPRID\n     , OPRDEFNDESC\n  FROM PSOPRDEFN" };
        string Program(string path, string? before, string? after, AppRefiner.Database.IDataManager db)
        {
            var p = type.Plan(new ManagedContext(path, before, after, db, f => files.TryGetValue(f, out var t) ? t : null));
            if (!p.CanApply) throw new Exception($"{path}: " + string.Join("; ", p.Problems.Concat(p.Waiting.Select(w => w.Message))));
            Console.WriteLine($"{p.Action} {p.Display}: {string.Join(" | ", p.Operations)}");
            return p.Program!;
        }

        string created = """
record: ZZ_AR_TREC
type: table
description: AR record test
fields:
- name: OPRID
  key: true
  search_key: true
- name: EFFDT
  key: true
  descending_key: true
- name: EFF_STATUS
  required: true
- name: DESCR
  list_box_item: true
""";
        // What sync would write back for it (flags + raw use_edit incl. the default-label bit).
        string synced = """
record: ZZ_AR_TREC
type: table
description: AR record test
fields:
- name: OPRID
  key: true
  search_key: true
  use_edit: 8390657
- name: EFFDT
  key: true
  descending_key: true
  use_edit: 8388673
- name: EFF_STATUS
  required: true
  use_edit: 8388864
- name: DESCR
  list_box_item: true
  use_edit: 8388640
""";
        string updated = """
record: ZZ_AR_TREC
type: table
description: AR record test, updated
fields:
- name: DESCR
  list_box_item: true
  label_id: DESCR
  use_edit: 8388640
- name: OPRID
  key: true
  search_key: true
  list_box_item: true
  prompt_table: PSOPRDEFN
  use_edit: 8390657
- name: EFFDT
  key: true
  descending_key: true
  use_edit: 8388673
- name: ACV_CONFIG_SBR
  subrecord: true
""";
        string view = "record: ZZ_AR_TVW\ntype: view\ndescription: AR view test\nfields:\n- name: OPRID\n  key: true\n- name: DESCR\n";

        var programs = new (string Label, string Program)[]
        {
            ("create ZZ_AR_TREC", Program("records/ZZ_AR_TREC/record.yaml", null, created, empty)),
            ("update ZZ_AR_TREC", Program("records/ZZ_AR_TREC/record.yaml", synced, updated, existing)),
            ("create view ZZ_AR_TVW", Program("records/ZZ_AR_TVW/record.yaml", null, view, empty)),
            ("delete ZZ_AR_TREC", Program("records/ZZ_AR_TREC/record.yaml", updated, null, existing)),
            ("delete ZZ_AR_TVW", Program("records/ZZ_AR_TVW/record.yaml", view, null, existing)),
        };

        // One program: the helpers and imports once, each generated ArApply renamed, each step's script body then a dump.
        string first = programs[0].Program;
        int fn = first.IndexOf("Function ArApply()", StringComparison.Ordinal);
        var sb = new StringBuilder(first[..fn]);
        sb.Append("""
Global File &F;
Function Dump(&title As string)
   Local SQL &s;
   Local string &a, &b, &c, &d, &e2, &f2;
   &F.WriteLine("== " | &title);
   &s = CreateSQL("SELECT RECNAME, RECTYPE, FIELDCOUNT, BUILDSEQNO, RECDESCR FROM PSRECDEFN WHERE RECNAME IN ('ZZ_AR_TREC','ZZ_AR_TVW') ORDER BY 1");
   While &s.Fetch(&a, &b, &c, &d, &e2)
      &F.WriteLine("  REC " | &a | " type=" | &b | " count=" | &c | " build=" | &d | " descr=" | &e2);
   End-While;
   &s = CreateSQL("SELECT RECNAME, FIELDNUM, FIELDNAME, SUBRECORD, USEEDIT, LABEL_ID || '/' || EDITTABLE || '/' || DEFGUICONTROL FROM PSRECFIELD WHERE RECNAME IN ('ZZ_AR_TREC','ZZ_AR_TVW') ORDER BY 1, 2");
   While &s.Fetch(&a, &b, &c, &d, &e2, &f2)
      &F.WriteLine("    " | &a | " " | &b | " " | &c | " sub=" | &d | " useedit=" | &e2 | " label/edit/gui=" | &f2);
   End-While;
   &s = CreateSQL("SELECT RECNAME, INDEXID, KEYPOSN, FIELDNAME || ' ' || ASCDESC FROM PSKEYDEFN WHERE RECNAME IN ('ZZ_AR_TREC','ZZ_AR_TVW') ORDER BY 1, 2, 3");
   While &s.Fetch(&a, &b, &c, &d)
      &F.WriteLine("    key " | &a | " " | &b | " " | &c | " " | &d);
   End-While;
   &s = CreateSQL("SELECT SQLID, '[' || DBTYPE || ']', MARKET, TO_CHAR(EFFDT,'YYYY-MM-DD'), SQLTEXT FROM PSSQLTEXTDEFN WHERE SQLID IN ('ZZ_AR_TREC','ZZ_AR_TVW')");
   While &s.Fetch(&a, &b, &c, &d, &e2)
      &F.WriteLine("    sql " | &a | " " | &b | " " | &c | " " | &d | " " | &e2);
   End-While;
End-Function;

""");
        var main = new StringBuilder();
        main.Append($"&F = GetFile(\"{Out}\", \"W\", %FilePath_Absolute);\n");
        for (int i = 0; i < programs.Count(); i++)
        {
            string p = programs[i].Program;
            int start = p.IndexOf("Function ArApply()", StringComparison.Ordinal);
            int end = p.IndexOf("End-Function;", start, StringComparison.Ordinal) + "End-Function;".Length;
            sb.Append(p[start..end].Replace("ArApply()", $"ArApply{i + 1}()")).Append("\n\n");
            string script = p[end..].Replace("ArApply()", $"ArApply{i + 1}()")
                .Replace("Local string &result, &arLog, &arStep;\n", "").Replace("Local boolean &arPass = True;\n", "");
            main.Append($"&arPass = True;\n&arLog = \"\";\n{script}\n&F.WriteLine(\"##### {programs[i].Label}: \" | &result);\nDump(\"after {programs[i].Label}\");\n");
        }
        sb.Append("Local string &result, &arLog, &arStep;\nLocal boolean &arPass;\n");
        sb.Append(main).Append("&F.Close();\n&result = \"done\";\n");
        File.WriteAllText(HarnessPaths.Out("live.pcode"), sb.ToString());
        Console.WriteLine($"wrote live.pcode ({sb.Length} chars)");
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
