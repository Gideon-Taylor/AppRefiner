using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;
using AppRefiner.LiveProject;

/// <summary>
/// E2E fix A: E1 (record field PeopleCode stuck Waiting after its record applied), E4 (defaults-only read-back is a plain
/// accept), E5 (connector requests queue instead of "busy").
/// </summary>
static partial class E2eFixTests
{
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    public static int Run()
    {
        fails = 0;
        E1();
        E4();
        E5();
        return fails;
    }

    static void E1()
    {
        // The stuck state: Apply applies the record, then "shows what changed" by opening RECORD.ZZ_E2E_WRK in App Designer.
        // The re-plan of the FieldChange program then finds its record open (an open record holds its programs, by design),
        // so it waits on the editor and the rest of the Apply skips it.
        var recPlan = new ManagedPlan(new RecordDefinitionChanges(), "ZZ_E2E_WRK", ManagedAction.Create) { Program = "x" };
        string? target = ManagedApplier.OpenTargetFor(recPlan);
        Check(target == "RECORD.ZZ_E2E_WRK", $"E1: a record opens as RECORD.X (Open in App Designer) ({target})");
        var fc = new ProgramKeys(new[] { (PSCLASSID.RECORD, "ZZ_E2E_WRK"), (PSCLASSID.FIELD, "ZZ_E2E_GREET_BTN"), (PSCLASSID.METHOD, "FieldChange") });
        var openRecord = new OpenDefinition { Keys = new[] { new LiveProjectKey((int)PSCLASSID.RECORD, "ZZ_E2E_WRK"), new LiveProjectKey(0, "") } };
        Check(OpenEditors.IsOpenIn(fc, new[] { openRecord }), "E1: the opened record holds its FieldChange program (the stuck Waiting-on-editor state)");
        // The reason names what's open (the record), not the program: the developer opened and saved the program to "close" it.
        var holder = OpenEditors.Holder(fc, new[] { openRecord });
        string reason = ReviewItem.OpenEditorReason(fc.Display, holder);
        Check(holder == openRecord && reason.Contains("Record ZZ_E2E_WRK is open in App Designer") && reason.Contains("Close the record"),
            $"E1: the Waiting reason names the open record ({reason})");
        var openProgram = new OpenDefinition { Keys = new[] { new LiveProjectKey((int)PSCLASSID.RECORD, "ZZ_E2E_WRK"),
            new LiveProjectKey((int)PSCLASSID.FIELD, "ZZ_E2E_GREET_BTN"), new LiveProjectKey((int)PSCLASSID.METHOD, "FieldChange") } };
        string own = ReviewItem.OpenEditorReason(fc.Display, OpenEditors.Holder(fc, new[] { openProgram }));
        Check(own.StartsWith(fc.Display + " is open in App Designer"), $"E1: the program's own editor keeps today's reason ({own})");
        var delPlan = new ManagedPlan(new RecordDefinitionChanges(), "ZZ_E2E_WRK", ManagedAction.Delete) { Program = "x" };
        Check(ManagedApplier.OpenTargetFor(delPlan) == null, "E1: a delete opens nothing");

        // The fix: Apply doesn't open what it applied at all (the developer opens it from review's list: Open in App
        // Designer), so nothing it opens blocks a program later in the same Apply. What an open would hold is ReviewOpen.Holds
        // (ReviewOpenTests).

        // Review fix 3: the round loop at planning level. Record applied -> re-plan -> the program's open-editor check.
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSRECDEFN"] = new() { R("RECNAME", "ZZ_E2E_WRK") },
            ["PSRECFIELD"] = new() { R("RECNAME", "ZZ_E2E_WRK", "FIELDNAME", "ZZ_E2E_GREET_BTN") },
            ["PSPCMPROG"] = new(),
        };
        var db = FakeDb.Create(tables);
        const string PcPath = "records/ZZ_E2E_WRK/ZZ_E2E_GREET_BTN.FieldChange.pcode";
        const string RecPath = "records/ZZ_E2E_WRK/record.yaml";
        string code = "WinMessage(\"Hi\");\n";
        var recItem = new ReviewItem(new ChangedFile(RecPath, FileChange.Added), ReviewCategory.Definition)
            { Managed = recPlan, Readiness = Readiness.Ready, Status = ReviewStatus.Done };
        var confirmed = new HashSet<string>(new[] { RecPath, PcPath }, StringComparer.OrdinalIgnoreCase);
        ReviewItem Replan(IReadOnlyList<OpenDefinition>? open)
        {
            var plan = new PeopleCodeChanges(fc).Plan(new ManagedContext(PcPath, null, code, db, _ => null, _ => false));
            var item = new ReviewItem(new ChangedFile(PcPath, FileChange.Added), ReviewCategory.Code) { Program = fc, Status = ReviewStatus.Pending, Submission = Submission.Submitted };
            ReviewPlanner.WaitOnContainers(item, plan, ReviewPlanner.Containers(db, fc, _ => false, _ => null).Supplied);
            ReviewPlanner.CheckOpenEditor(item, open);
            return item;
        }
        var stuck = Replan(new[] { openRecord });
        Check(stuck.Readiness == Readiness.Waiting && stuck.WaitingOnEditor && ApplyOrder.NextRound(new[] { stuck, recItem }, confirmed, new HashSet<string>()).Count == 0,
            "E1: before: with the applied record opened, the re-planned program waits on the editor and the next round is empty");
        var free = Replan(Array.Empty<OpenDefinition>());
        Check(free.Readiness == Readiness.Ready && ApplyOrder.NextRound(new[] { free, recItem }, confirmed, new HashSet<string>()) is { Count: 1 } next && next[0] == free,
            "E1: after: nothing opened between rounds, the program is Ready and in the next round");
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
