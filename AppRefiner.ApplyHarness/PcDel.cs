using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;

static class PcDel
{
    public static void Run()
    {
        var keys = new ProgramKeys(new[] { (PSCLASSID.RECORD, "WEBLIB_AUC"), (PSCLASSID.FIELD, "AUC_BID_STATUS"), (PSCLASSID.METHOD, "FieldFormula") });
        var db = FakeDb.Create(new() { ["PSPCMPROG"] = new() { new() {
            ["OBJECTID1"] = "1", ["OBJECTVALUE1"] = "WEBLIB_AUC", ["OBJECTID2"] = "2", ["OBJECTVALUE2"] = "AUC_BID_STATUS",
            ["OBJECTID3"] = "12", ["OBJECTVALUE3"] = "FieldFormula" } } });
        var p = new ProgramDeletion(keys).Plan(new ManagedContext("x.pcode", "old", null, db, _ => null));
        Console.WriteLine($"{p.Display}: {string.Join(" | ", p.Operations)} canApply={p.CanApply}");
        // The same program, then the record's remaining PeopleCode counted (rolled back by the host).
        string program = p.Program! + "\nLocal integer &left;\nSQLExec(\"SELECT COUNT(*) FROM PSPCMPROG WHERE OBJECTID1 = 1 AND OBJECTVALUE1 = 'WEBLIB_AUC'\", &left);\n" +
            "&result = &result | Char(10) | \"programs left on WEBLIB_AUC: \" | &left;\n";
        File.WriteAllText(HarnessPaths.Out("gen-del.pcode"), program);
        var none = new ProgramDeletion(keys).Plan(new ManagedContext("x.pcode", "old", null, FakeDb.Create(new()), _ => null));
        Console.WriteLine($"already gone: nothingToDo={none.NothingToDo}");
    }
}
