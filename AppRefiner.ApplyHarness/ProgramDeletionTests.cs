using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;

// Deleting a single page or component PeopleCode program (record PeopleCode is covered by PcDel / FinalFix2Tests).
static class ProgramDeletionTests
{
    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        static Dictionary<string, string> R(params string[] kv)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
            return d;
        }
        static ProgramKeys K(params (PSCLASSID, string)[] pairs) => new(pairs);

        var page = K((PSCLASSID.PAGE, "ZZ_PG"), (PSCLASSID.METHOD, "Activate"));
        var comp = K((PSCLASSID.COMPONENT, "ZZ_C"), (PSCLASSID.MARKET, "GBL"), (PSCLASSID.METHOD, "PostBuild"));
        var compRec = K((PSCLASSID.COMPONENT, "ZZ_C"), (PSCLASSID.MARKET, "GBL"), (PSCLASSID.RECORD, "ZZ_REC"), (PSCLASSID.METHOD, "RowInit"));
        var compField = K((PSCLASSID.COMPONENT, "ZZ_C"), (PSCLASSID.MARKET, "GBL"), (PSCLASSID.RECORD, "ZZ_REC"), (PSCLASSID.FIELD, "ZZ_FLD"), (PSCLASSID.METHOD, "FieldChange"));

        Check(ProgramDeletion.Supports(page), "supports: page PeopleCode");
        Check(ProgramDeletion.Supports(comp), "supports: component PeopleCode");
        Check(ProgramDeletion.Supports(compRec), "supports: component record PeopleCode");
        Check(ProgramDeletion.Supports(compField), "supports: component record field PeopleCode");
        Check(ProgramDeletion.Supports(K((PSCLASSID.RECORD, "ZZ_REC"), (PSCLASSID.FIELD, "ZZ_FLD"), (PSCLASSID.METHOD, "FieldChange"))), "supports: record PeopleCode still");
        Check(!ProgramDeletion.Supports(K((PSCLASSID.MENU, "ZZ_M"), (PSCLASSID.MENUBAR, "B"), (PSCLASSID.MENUITEM, "I"), (PSCLASSID.METHOD, "ItemSelected"))), "not supported: menu PeopleCode");
        Check(!ProgramDeletion.Supports(K((PSCLASSID.MESSAGE, "ZZ_MSG"), (PSCLASSID.METHOD, "OnRequest"))), "not supported: message PeopleCode");
        Check(!ProgramDeletion.Supports(K((PSCLASSID.COMPONENTINTERFACE, "ZZ_CI"), (PSCLASSID.METHOD, "OnExecute"))), "not supported: component interface PeopleCode");
        Check(!ProgramDeletion.Supports(K((PSCLASSID.AEAPPLICATIONID, "ZZ_AE"), (PSCLASSID.METHOD, "OnExecute"))), "not supported: App Engine PeopleCode");

        // The component's programs: one at component level, one at component record level, one at component record field level.
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPCMPROG"] = new()
            {
                R("OBJECTID1", "9", "OBJECTVALUE1", "ZZ_PG", "OBJECTID2", "12", "OBJECTVALUE2", "Activate", "OBJECTID3", "0"),
                R("OBJECTID1", "10", "OBJECTVALUE1", "ZZ_C", "OBJECTID2", "39", "OBJECTVALUE2", "GBL", "OBJECTID3", "12", "OBJECTVALUE3", "PostBuild", "OBJECTID4", "0"),
                R("OBJECTID1", "10", "OBJECTVALUE1", "ZZ_C", "OBJECTID2", "39", "OBJECTVALUE2", "GBL", "OBJECTID3", "1", "OBJECTVALUE3", "ZZ_REC",
                  "OBJECTID4", "12", "OBJECTVALUE4", "RowInit", "OBJECTID5", "0"),
                R("OBJECTID1", "10", "OBJECTVALUE1", "ZZ_C", "OBJECTID2", "39", "OBJECTVALUE2", "GBL", "OBJECTID3", "1", "OBJECTVALUE3", "ZZ_REC",
                  "OBJECTID4", "2", "OBJECTVALUE4", "ZZ_FLD", "OBJECTID5", "12", "OBJECTVALUE5", "FieldChange", "OBJECTID6", "0"),
            },
        };
        var db = FakeDb.Create(tables);
        ManagedPlan Plan(ProgramKeys keys, string path, IDataManager dm) =>
            new ProgramDeletion(keys).Plan(new ManagedContext(path, "Local string &x;\n", null, dm, _ => null));

        var pagePlan = Plan(page, "pages/ZZ_PG/Activate.pcode", db);
        Check(pagePlan.CanApply && !pagePlan.NothingToDo && pagePlan.Operations.Any(o => o.Contains("ZZ_PG.Activate")), "page program: planned as a delete of ZZ_PG.Activate");
        Check(pagePlan.Program!.Contains("create %metadata:Key(9, \"ZZ_PG\", 12, \"Activate\")"), "page program: DeleteDefn key is page 9, event 12");
        Check(pagePlan.Program.Contains("OBJECTID3 = 0"), "page program: count doesn't match longer keys");

        var compPlan = Plan(comp, "components/ZZ_C.GBL/PostBuild.pcode", db);
        Check(compPlan.CanApply && !compPlan.NothingToDo, "component program: planned");
        Check(compPlan.Program!.Contains("create %metadata:Key(10, \"ZZ_C\", 39, \"GBL\", 12, \"PostBuild\")") && compPlan.Program.Contains("OBJECTID4 = 0"),
            "component program: key component 10, market 39, event 12; OBJECTID4 = 0 so the component's record programs aren't counted");

        var recPlan = Plan(compRec, "components/ZZ_C.GBL/ZZ_REC/RowInit.pcode", db);
        Check(recPlan.CanApply && recPlan.Program!.Contains("create %metadata:Key(10, \"ZZ_C\", 39, \"GBL\", 1, \"ZZ_REC\", 12, \"RowInit\")") &&
              recPlan.Program.Contains("OBJECTID5 = 0"), "component record program: key with record 1; OBJECTID5 = 0 so field programs aren't counted");

        var fieldPlan = Plan(compField, "components/ZZ_C.GBL/ZZ_REC/ZZ_FLD.FieldChange.pcode", db);
        Check(fieldPlan.CanApply && fieldPlan.Program!.Contains("create %metadata:Key(10, \"ZZ_C\", 39, \"GBL\", 1, \"ZZ_REC\", 2, \"ZZ_FLD\", 12, \"FieldChange\")") &&
              fieldPlan.Program.Contains("OBJECTID6 = 0"), "component record field program: key with record 1 and field 2");
        Check(fieldPlan.Warnings.Count == 0, "component record field program: no web library warning (that's record PeopleCode only)");

        // Already gone (deleted in App Designer, or with its page or component): nothing to do but settle it.
        var gone = Plan(page, "pages/ZZ_PG/Activate.pcode", FakeDb.Create(new() { ["PSPCMPROG"] = new() }));
        Check(gone.NothingToDo && gone.Program == null, "page program already gone: nothing to do");
        // Another component's program of the same event doesn't make this one exist.
        var otherComp = Plan(K((PSCLASSID.COMPONENT, "ZZ_OTHER"), (PSCLASSID.MARKET, "GBL"), (PSCLASSID.METHOD, "PostBuild")), "components/ZZ_OTHER.GBL/PostBuild.pcode", db);
        Check(otherComp.NothingToDo, "component program: another component's PostBuild doesn't count as this one");
        // Same component, other market.
        var otherMarket = Plan(K((PSCLASSID.COMPONENT, "ZZ_C"), (PSCLASSID.MARKET, "USA"), (PSCLASSID.METHOD, "PostBuild")), "components/ZZ_C.USA/PostBuild.pcode", db);
        Check(otherMarket.NothingToDo, "component program: the GBL market's PostBuild doesn't count for USA");

        // Edits still go through PeopleCodeChanges: ProgramDeletion only deletes.
        var edit = new ProgramDeletion(page).Plan(new ManagedContext("pages/ZZ_PG/Activate.pcode", "old", "new", db, _ => null));
        Check(!edit.CanApply, "page program: ProgramDeletion refuses anything but a delete");
        return fails;
    }
}
