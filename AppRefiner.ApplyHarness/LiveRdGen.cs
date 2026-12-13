using AppRefiner.CodeAssist.Managed;

// Record delete with record PeopleCode (ZZ_RD_DER derived, ZZ_RD_TBL table), run by hand through pcrun-auto against EP92U058.
static class LiveRdGen
{
    public static void Run(string dir)
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSRECDEFN"] = new() { R("RECNAME", "ZZ_RD_DER", "RECTYPE", "2"), R("RECNAME", "ZZ_RD_TBL", "RECTYPE", "0") },
            ["PSPCMPROG"] = new()
            {
                R("OBJECTID1", "1", "OBJECTVALUE1", "ZZ_RD_DER", "OBJECTID2", "2", "OBJECTVALUE2", "DESCR", "OBJECTID3", "12", "OBJECTVALUE3", "FieldChange", "OBJECTID4", "0", "PROGSEQ", "0"),
                R("OBJECTID1", "1", "OBJECTVALUE1", "ZZ_RD_TBL", "OBJECTID2", "2", "OBJECTVALUE2", "DESCR", "OBJECTID3", "12", "OBJECTVALUE3", "FieldChange", "OBJECTID4", "0", "PROGSEQ", "0"),
            },
        };
        var db = FakeDb.Create(tables);
        foreach (var (name, type) in new[] { ("ZZ_RD_DER", "derived"), ("ZZ_RD_TBL", "table") })
        {
            var p = new RecordDefinitionChanges().Plan(new ManagedContext($"records/{name}/record.yaml", $"record: {name}\ntype: {type}\nfields:\n- name: DESCR\n", null, db, _ => null));
            Console.WriteLine($"live {name}: canApply={p.CanApply} ops={string.Join(" | ", p.Operations)} problems={string.Join(" | ", p.Problems)}");
            string res = Path.Combine(dir, $"rd-del-{name}.res");
            File.WriteAllText(Path.Combine(dir, $"rd-del-{name}.pcode"), (p.Program ?? "") +
                "\nLocal File &arOut = GetFile(\"" + res + "\", \"W\", %FilePath_Absolute);\n&arOut.WriteLine(&result);\n&arOut.Close();\n");
        }
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
