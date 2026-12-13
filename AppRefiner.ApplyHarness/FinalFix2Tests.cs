using System.Reflection;
using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;

/// <summary>Final whole-branch review fixes (wave 2): stub-journal read failures, web library delete warnings, record PeopleCode cap.</summary>
static class FinalFix2Tests
{
    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }

    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + "final-fix-2: " + what); if (!ok) fails++; }
        void Show(ManagedPlan p, string title)
        {
            Console.WriteLine($"  -- {title}: canApply={p.CanApply}");
            foreach (var x in p.Problems) Console.WriteLine("     problem: " + x);
            foreach (var x in p.Warnings) Console.WriteLine("     warning: " + x);
        }

        // ---- 3. Reading a program: missing (known) vs couldn't read (unknown); the stub journal keeps an entry it can't check.
        var keys = new ProgramKeys(new[] { (PSCLASSID.RECORD, "ZZ_DF_WRK"), (PSCLASSID.FIELD, "OPRID"), (PSCLASSID.METHOD, "FieldFormula") });
        var empty = new Dictionary<string, List<Dictionary<string, string>>>();
        var present = FakeDbPc.Create(empty, new Dictionary<string, string> { ["ZZ_DF_WRK.OPRID.FieldFormula"] = "stub text" });
        var missing = FakeDbPc.Create(empty, new Dictionary<string, string>());
        var broken = ThrowingPcDb.Create();
        var readPresent = DeclaredFunctions.ReadProgram(present, keys);
        var readMissing = DeclaredFunctions.ReadProgram(missing, keys);
        var readBroken = DeclaredFunctions.ReadProgram(broken, keys);
        Check(readPresent.Known && readPresent.Text == "stub text", "ReadProgram: a program that's there is known, with its text");
        Check(readMissing.Known && readMissing.Text == null, "ReadProgram: a missing program is known (no text)");
        Check(!readBroken.Known && readBroken.Text == null, "ReadProgram: a read that fails is unknown");
        var entry = new StubJournal.Entry("records/ZZ_DF_WRK/OPRID.FieldFormula.pcode", "ZZ_DF_WRK.OPRID.FieldFormula", "old", false, "stub text");
        Check(StubJournal.Check(entry, readPresent) == StubJournal.StubState.Stub, "stub journal: still the stub");
        Check(StubJournal.Check(entry, readMissing) == StubJournal.StubState.Stale, "stub journal: program gone is stale (entry removed)");
        Check(StubJournal.Check(entry, (true, "Function X()\nEnd-Function;\n")) == StubJournal.StubState.Stale, "stub journal: saved over is stale");
        Check(StubJournal.Check(entry, readBroken) == StubJournal.StubState.Unknown, "stub journal: a failed read is unknown (entry kept)");

        // ---- 4. Deleting a WEBLIB_ record or its iScript program warns about grants and content references.
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSRECDEFN"] = new() { R("RECNAME", "WEBLIB_ZZ", "RECTYPE", "2"), R("RECNAME", "ZZ_PLAIN", "RECTYPE", "2") },
            ["PSPCMPROG"] = new()
            {
                R("OBJECTID1", "1", "OBJECTVALUE1", "WEBLIB_ZZ", "OBJECTID2", "2", "OBJECTVALUE2", "ISCRIPT1", "OBJECTID3", "12", "OBJECTVALUE3", "FieldFormula", "OBJECTID4", "0", "PROGSEQ", "0"),
                R("OBJECTID1", "1", "OBJECTVALUE1", "ZZ_PLAIN", "OBJECTID2", "2", "OBJECTVALUE2", "DESCR", "OBJECTID3", "12", "OBJECTVALUE3", "FieldFormula", "OBJECTID4", "0", "PROGSEQ", "0"),
            },
            ["PSAUTHITEM"] = new()
            {
                R("CLASSID", "ZZ_PL", "MENUNAME", "WEBLIB_ZZ", "BARNAME", "ISCRIPT1", "BARITEMNAME", "FieldFormula", "PNLITEMNAME", "IScript_One"),
                R("CLASSID", "ZZ_PL2", "MENUNAME", "WEBLIB_ZZ", "BARNAME", "ISCRIPT2", "BARITEMNAME", "FieldFormula", "PNLITEMNAME", "IScript_Two"),
            },
            ["PSPRSMDEFN"] = new()
            {
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_IS_CREF", "PORTAL_CREF_URLT", "USCR",
                  "PORTAL_URI_SEG1", "WEBLIB_ZZ", "PORTAL_URI_SEG2", "ISCRIPT1", "PORTAL_URI_SEG3", "FieldFormula", "PORTAL_URI_SEG4", "IScript_One"),
            },
        };
        var db = FakeDb.Create(tables);
        var rec = new RecordDefinitionChanges();
        ManagedPlan RecDelete(string name) => rec.Plan(new ManagedContext($"records/{name}/record.yaml",
            $"record: {name}\ntype: derived\nfields:\n- name: DESCR\n", null, db, _ => null));
        var weblib = RecDelete("WEBLIB_ZZ");
        Show(weblib, "delete WEBLIB_ZZ");
        Check(weblib.CanApply && weblib.Warnings.Any(w => w.Contains("ZZ_PL") && w.Contains("ZZ_PL2") && w.Contains("PSAUTHITEM")),
            "record delete: a WEBLIB_ record warns which permission lists grant its iScripts");
        Check(weblib.Warnings.Any(w => w.Contains("EMPLOYEE/ZZ_IS_CREF")), "record delete: a WEBLIB_ record warns which content references open its iScripts");
        var plain = RecDelete("ZZ_PLAIN");
        Check(plain.CanApply && !plain.Warnings.Any(w => w.Contains("PSAUTHITEM") || w.Contains("content reference")), "record delete: no web library warning for another record");

        ProgramKeys Rf(string r, string f, string e) => new(new[] { (PSCLASSID.RECORD, r), (PSCLASSID.FIELD, f), (PSCLASSID.METHOD, e) });
        var progDelete = new ProgramDeletion(Rf("WEBLIB_ZZ", "ISCRIPT1", "FieldFormula")).Plan(new ManagedContext("records/WEBLIB_ZZ/ISCRIPT1.FieldFormula.pcode", "Function IScript_One()\nEnd-Function;\n", null, db, _ => null));
        if (progDelete != null) Show(progDelete, "delete WEBLIB_ZZ.ISCRIPT1.FieldFormula");
        Check(progDelete != null && progDelete.CanApply && progDelete.Warnings.Any(w => w.Contains("ZZ_PL") && !w.Contains("ZZ_PL2"))
              && progDelete.Warnings.Any(w => w.Contains("EMPLOYEE/ZZ_IS_CREF")),
            "program delete: an iScript program warns about its own grants (ZZ_PL, not ZZ_PL2's ISCRIPT2) and content references");
        var plainProg = new ProgramDeletion(Rf("ZZ_PLAIN", "DESCR", "FieldFormula")).Plan(
            new ManagedContext("records/ZZ_PLAIN/DESCR.FieldFormula.pcode", "Local string &x;\n", null, db, _ => null));
        Check(plainProg != null && plainProg.CanApply && plainProg.Warnings.Count == 0, "program delete: no web library warning for another record's program");

        // ---- 6. A record with more PeopleCode rows than the lookup reads says so plainly.
        var bigTables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSRECDEFN"] = new() { R("RECNAME", "ZZ_BIG", "RECTYPE", "2") },
            ["PSPCMPROG"] = new(),
        };
        for (int i = 0; i < 5000; i++)
            bigTables["PSPCMPROG"].Add(R("OBJECTID1", "1", "OBJECTVALUE1", "ZZ_BIG", "OBJECTID2", "2", "OBJECTVALUE2", $"F{i / 15}", "OBJECTID3", "12",
                "OBJECTVALUE3", WebLibraries.Events[i % 15], "OBJECTID4", "0", "PROGSEQ", "0"));
        var big = rec.Plan(new ManagedContext("records/ZZ_BIG/record.yaml", "record: ZZ_BIG\ntype: derived\nfields:\n- name: DESCR\n", null, FakeDb.Create(bigTables), _ => null));
        Show(big, "delete ZZ_BIG (5000 PeopleCode rows)");
        Check(!big.CanApply && big.Problems.Any(p => p.Contains("5000") && p.Contains("more")),
            "record delete: hitting the PSPCMPROG row cap is refused with a plain message");

        // ---- 8. The SQL proxy's HTML read matches CONTTYPE on the content side too.
        Check(AppRefiner.Database.SqlProxyQueries.SqlProxyQueryCatalog.GetHtmlDefinition.Contains("C.CONTTYPE = D.CONTTYPE"),
            "HTML read: PSCONTENT joined on CONTTYPE as well (a name that's also an image doesn't bring its rows)");

        // ---- 9. An iScript whose program is only an interrupted cycle's stub waits on the program file.
        const string progPath = "records/WEBLIB_ZZ/ISCRIPT1.FieldFormula.pcode";
        var script = new WebLibraries.IScript("WEBLIB_ZZ", "ISCRIPT1", "FieldFormula", "IScript_One");
        var stubEntry = new StubJournal.Entry(progPath, "WEBLIB_ZZ.ISCRIPT1.FieldFormula", null, true, "stub");
        string progText = "Function IScript_One()\n   %Response.Write(\"x\");\nEnd-Function;\n";
        ManagedPlan Require(bool journaled, bool changed)
        {
            var plan = new ManagedPlan(new ContentReferenceChanges(), "ZZ_IS_CREF", ManagedAction.Create);
            var ctx = new ManagedContext("portal_registry/EMPLOYEE/ZZ_IS_CREF.yaml", null, "x", db, p => p == progPath ? progText : null, p => changed && p == progPath)
            { InterruptedStub = p => journaled && p == progPath ? stubEntry : null };
            WebLibraries.RequireProgram(plan, ctx, script, "target");
            return plan;
        }
        var waits = Require(journaled: true, changed: true);
        Check(waits.Waiting.Count == 1 && waits.Waiting[0].SatisfiedBy == progPath && waits.Waiting[0].Message.Contains("stub"),
            "iScript: a program left as a stub waits on the agent's program file");
        var warns = Require(journaled: true, changed: false);
        Check(warns.Waiting.Count == 0 && warns.Warnings.Any(w => w.Contains("stub")), "iScript: a stub without a pending file is a warning");
        var plainReq = Require(journaled: false, changed: true);
        Check(plainReq.Waiting.Count == 0 && plainReq.Warnings.Count == 0, "iScript: no journal entry, program there: nothing to wait for");
        return fails;
    }
}

/// <summary>A database whose program reads fail.</summary>
public class ThrowingPcDb : FakeDb
{
    public static IDataManager Create()
    {
        var dm = DispatchProxy.Create<IDataManager, ThrowingPcDb>();
        ((ThrowingPcDb)(object)dm).Tables = new();
        return dm;
    }

    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
        if (m!.Name == "GetPeopleCodeProgram") throw new InvalidOperationException("connection busy");
        return base.Invoke(m, a);
    }
}
