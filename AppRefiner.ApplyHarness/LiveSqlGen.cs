using AppRefiner.CodeAssist.Managed;

// Writes the live test programs for ZZ_SQ_L1 (run by hand through pcrun-auto against EP92U058).
static class LiveSqlGen
{
    public static void Run(string dir)
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>> { ["PSSQLDEFN"] = new(), ["PSSQLTEXTDEFN"] = new(), ["PSPCMNAME"] = new() };
        var db = FakeDb.Create(tables);
        var type = new SqlObjectChanges();
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ManagedPlan Plan(string path, string? before, string? after) =>
            type.Plan(new ManagedContext(path, before, after, db, p => files.TryGetValue(p, out var t) ? t : null, _ => false,
                folder => files.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList()));
        void Write(string file, ManagedPlan p)
        {
            Console.WriteLine($"live {file}: canApply={p.CanApply} ops={string.Join(" | ", p.Operations)} problems={string.Join(" | ", p.Problems)}");
            string res = (dir + "/" + file.Replace(".pcode", ".res")).Replace('\\', '/');
            string tail = $"\nLocal File &arOut = GetFile(\"{res}\", \"W\", %FilePath_Absolute);\n&arOut.WriteLine(&result);\n" +
                          "Local SQL &arQ = CreateSQL(\"SELECT MARKET, '[' || DBTYPE || ']', %DateOut(EFFDT), SEQNUM, SQLTEXT FROM PSSQLTEXTDEFN WHERE SQLID = 'ZZ_SQ_L1' ORDER BY MARKET, DBTYPE\");\n" +
                          "Local string &a1, &a2, &a3, &a4, &a5;\nWhile &arQ.Fetch(&a1, &a2, &a3, &a4, &a5)\n   &arOut.WriteLine(\"ROW \" | &a1 | \" \" | &a2 | \" \" | &a3 | \" \" | &a4 | \" | \" | Substitute(&a5, Char(10), \"\\\\n\"));\nEnd-While;\n&arQ.Close();\n&arOut.Close();\n";
            File.WriteAllText(System.IO.Path.Combine(dir, file), (p.Program ?? "") + tail);
        }
        string v1 = "SELECT 'L1' AS A\r\nFROM PS_INSTALLATION\r\nWHERE 'x' = \"y\" OR 1 = 1\r\n";
        Write("sq-l1-create.pcode", Plan("sql/ZZ_SQ_L1.sql", null, v1));
        tables["PSSQLDEFN"].Add(R("SQLID", "ZZ_SQ_L1", "SQLTYPE", "0"));
        tables["PSSQLTEXTDEFN"].Add(R("SQLID", "ZZ_SQ_L1", "SQLTYPE", "0", "MARKET", "GBL", "DBTYPE", " "));
        string v2 = "SELECT 'L1 updated' AS A\n\tFROM PS_INSTALLATION";
        Write("sq-l2-update.pcode", Plan("sql/ZZ_SQ_L1.sql", v1, v2));
        string o1 = "SELECT 'ORA' AS A FROM DUAL";
        Write("sq-l3-add-oracle.pcode", Plan("sql/ZZ_SQ_L1.ORACLE.sql", null, o1));
        tables["PSSQLTEXTDEFN"].Add(R("SQLID", "ZZ_SQ_L1", "SQLTYPE", "0", "MARKET", "GBL", "DBTYPE", "2"));
        Write("sq-l4-update-oracle.pcode", Plan("sql/ZZ_SQ_L1.ORACLE.sql", o1, "SELECT 'ORA 2' AS A FROM DUAL"));
        Write("sq-l5-remove-oracle.pcode", Plan("sql/ZZ_SQ_L1.ORACLE.sql", "SELECT 'ORA 2' AS A FROM DUAL", null));
        tables["PSSQLTEXTDEFN"].RemoveAt(1);
        Write("sq-l6-delete.pcode", Plan("sql/ZZ_SQ_L1.sql", v2, null));
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
