using System.Reflection;
using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;
using AppRefiner.Database.Models;

/// <summary>
/// Declare Function ordering: a program that declares a function from another of the agent's pending programs waits on it
/// (SatisfiedBy its path) and is applied after it in the same Apply; a declared program or function that doesn't exist waits
/// with a reason; two programs that declare each other's functions are a cycle, applied with a function stub first
/// (live-proven on EP92U058: the compile refuses a Declare whose program or function doesn't exist, and a function stub with
/// "Local any &amp;r; Return &amp;r;" compiles). Also: a change that removes a function other programs declare warns.
/// </summary>
static class DeclaredFunctionWaitTests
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
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSRECDEFN"] = new() { R("RECNAME", "ZZ_DF_WRK"), R("RECNAME", "ZZ_DF_OTH") },
            ["PSRECFIELD"] = new() { R("RECNAME", "ZZ_DF_WRK", "FIELDNAME", "DESCR"), R("RECNAME", "ZZ_DF_WRK", "FIELDNAME", "OPRID") },
            ["PSPCMPROG"] = new(), ["PSPCMNAME"] = new(),
        };
        var programs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var db = FakeDbPc.Create(tables, programs);
        var files = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        bool IsChanged(string p) => files.ContainsKey(p);
        string? ReadFile(string p) => files.TryGetValue(p, out var t) ? t : null;
        ProgramKeys Rf(string rec, string fld, string ev) => new(new[] { (PSCLASSID.RECORD, rec), (PSCLASSID.FIELD, fld), (PSCLASSID.METHOD, ev) });
        Dictionary<string, string> Prog(string rec, string fld, string ev) =>
            R("OBJECTID1", "1", "OBJECTVALUE1", rec, "OBJECTID2", "2", "OBJECTVALUE2", fld, "OBJECTID3", "12", "OBJECTVALUE3", ev, "OBJECTID4", "0");

        const string APath = "records/ZZ_DF_WRK/DESCR.FieldFormula.pcode";
        const string BPath = "records/ZZ_DF_WRK/OPRID.FieldFormula.pcode";
        var a = Rf("ZZ_DF_WRK", "DESCR", "FieldFormula");
        var b = Rf("ZZ_DF_WRK", "OPRID", "FieldFormula");
        string aText = "Declare Function DfB PeopleCode ZZ_DF_WRK.OPRID FieldFormula;\n\nFunction DfA() Returns string\n   Return \"a\" | DfB();\nEnd-Function;\n";
        string bText = "Function DfB() Returns string\n   Return \"b\";\nEnd-Function;\n";
        ManagedPlan PlanOf(ProgramKeys k, string path, string? before, string text) =>
            new PeopleCodeChanges(k).Plan(new ManagedContext(path, before, text, db, ReadFile, IsChanged));

        // ---- Parsing.
        var decls = DeclaredFunctions.Declarations(aText + "Declare Function Other PeopleCode FUNCLIB_X.F1 fieldformula;\nDeclare Function GetIt Library \"x.dll\";\n");
        Check(decls.Count == 2 && decls[0].Function == "DfB" && decls[0].Record == "ZZ_DF_WRK" && decls[0].Field == "OPRID" && decls[0].Event == "FieldFormula"
              && decls[1].Event == "FieldFormula" && decls[1].Path == "records/FUNCLIB_X/F1.FieldFormula.pcode",
            $"Declarations: PeopleCode declares only, event in PSPCMPROG spelling, path ({string.Join("; ", decls)})");
        Check(DeclaredFunctions.Defines(aText).SetEquals(new[] { "DfA" }), "Defines: the program's own functions, not its declares");

        // ---- Target pending and defines it: waits on it, exact reason.
        files[BPath] = bText;
        files[APath] = aText;
        var pa = PlanOf(a, APath, null, aText);
        var dep = pa.Waiting.SingleOrDefault(w => w.SatisfiedBy == BPath);
        Check(pa.Problems.Count == 0 && dep != null && dep.Message == $"Waits for {BPath} (it defines DfB); applied after it.",
            $"pending target defines it: waits on {BPath} ({string.Join(" | ", pa.Waiting.Select(w => w.Message))}{string.Join(" | ", pa.Problems)})");

        // Two functions from the same pending program: one dependency naming both.
        string aTwo = "Declare Function DfB PeopleCode ZZ_DF_WRK.OPRID FieldFormula;\nDeclare Function DfB2 PeopleCode ZZ_DF_WRK.OPRID FieldFormula;\n" +
                      "Function DfA() Returns string\n   Return DfB() | DfB2();\nEnd-Function;\n";
        files[BPath] = bText + "\nFunction DfB2() Returns string\n   Return \"b2\";\nEnd-Function;\n";
        var pTwo = PlanOf(a, APath, null, aTwo);
        Check(pTwo.Waiting.Count(w => w.SatisfiedBy == BPath) == 1 && pTwo.Waiting.Single(w => w.SatisfiedBy == BPath).Message.Contains("it defines DfB, DfB2"),
            "two functions from one pending program: one wait naming both");

        // ---- Pending target whose database version already defines it, same parameter count: no wait. Programs that already
        // declare each other don't become a cycle (and get stubbed over live code) just because both are edited.
        files[BPath] = bText;
        tables["PSPCMPROG"].Add(Prog("ZZ_DF_WRK", "OPRID", "FieldFormula"));
        programs["ZZ_DF_WRK.OPRID.FieldFormula"] = "Function DfB() Returns string\n   Return \"old\";\nEnd-Function;\n";
        Check(PlanOf(a, APath, null, aText).Waiting.Count == 0, "pending target, database version defines it (same parameters): no wait");
        programs["ZZ_DF_WRK.OPRID.FieldFormula"] = "Function DfB(&x As number) Returns string\n   Return \"old\";\nEnd-Function;\n";
        Check(PlanOf(a, APath, null, aText).Waiting.Any(w => w.SatisfiedBy == BPath), "database version with other parameters: waits on the pending file");
        programs["ZZ_DF_WRK.OPRID.FieldFormula"] = "Function Other()\nEnd-Function;\n";
        Check(PlanOf(a, APath, null, aText).Waiting.Any(w => w.SatisfiedBy == BPath), "database version without it: waits on the pending file");
        // Both exist and already declare each other; both edited: neither waits, so no cycle.
        string aDb = aText.Replace("\"a\"", "\"a0\"");
        string bBoth = "Declare Function DfA PeopleCode ZZ_DF_WRK.DESCR FieldFormula;\n\nFunction DfB() Returns string\n   Return \"b\" | DfA();\nEnd-Function;\n";
        tables["PSPCMPROG"].Add(Prog("ZZ_DF_WRK", "DESCR", "FieldFormula"));
        programs["ZZ_DF_WRK.DESCR.FieldFormula"] = aDb;
        programs["ZZ_DF_WRK.OPRID.FieldFormula"] = bBoth.Replace("\"b\"", "\"b0\"");
        files[BPath] = bBoth;
        var eA = PlanOf(a, APath, aDb, aText);
        var eB = PlanOf(b, BPath, bBoth.Replace("\"b\"", "\"b0\""), bBoth);
        Check(eA.Waiting.Count == 0 && eB.Waiting.Count == 0 && eA.CanApply && eB.CanApply, "existing programs that declare each other, both edited: no waits, no cycle");
        tables["PSPCMPROG"].Clear();
        programs.Clear();

        // ---- Pending target that doesn't define it: a problem.
        files[BPath] = "Function Other() Returns string\n   Return \"x\";\nEnd-Function;\n";
        var pNo = PlanOf(a, APath, null, aText);
        Check(pNo.Problems.Any(p => p.Contains("ZZ_DF_WRK.OPRID FieldFormula doesn't define Function DfB")) && !pNo.CanApply,
            $"pending target without the function: problem ({string.Join(" | ", pNo.Problems)})");

        // ---- Pending target deleted: a problem.
        files[BPath] = null;
        var pDel = PlanOf(a, APath, null, aText);
        Check(pDel.Problems.Any(p => p.Contains("being deleted") && p.Contains("DfB")), $"pending-deleted target: problem ({string.Join(" | ", pDel.Problems)})");
        files.Remove(BPath);

        // ---- Declaring from itself: ignored.
        string self = "Declare Function DfA PeopleCode ZZ_DF_WRK.DESCR FieldFormula;\nFunction DfA() Returns string\n   Return \"a\";\nEnd-Function;\n";
        var pSelf = PlanOf(a, APath, null, self);
        Check(pSelf.Waiting.Count == 0 && pSelf.Problems.Count == 0, "declares from itself: nothing");

        // ---- Not pending, not in the database: waits for the developer (no SatisfiedBy), naming program and function.
        var pMissing = PlanOf(a, APath, null, aText);
        var wMissing = pMissing.Waiting.SingleOrDefault();
        Check(wMissing != null && wMissing.SatisfiedBy == null && wMissing.Message.Contains("ZZ_DF_WRK.OPRID FieldFormula doesn't exist") && wMissing.Message.Contains("DfB")
              && pMissing.Problems.Count == 0 && !pMissing.CanApply,
            $"target missing from the database: waits ({wMissing?.Message})");

        // ---- In the database, defines it: nothing to wait on.
        tables["PSPCMPROG"].Add(Prog("ZZ_DF_WRK", "OPRID", "FieldFormula"));
        programs["ZZ_DF_WRK.OPRID.FieldFormula"] = bText;
        var pDb = PlanOf(a, APath, null, aText);
        Check(pDb.Waiting.Count == 0 && pDb.Problems.Count == 0 && pDb.CanApply, "target in the database defines it: Ready");
        // In the database without the function: waits, naming it.
        programs["ZZ_DF_WRK.OPRID.FieldFormula"] = "Function Other()\nEnd-Function;\n";
        var pDbNo = PlanOf(a, APath, null, aText);
        Check(pDbNo.Waiting.SingleOrDefault() is { SatisfiedBy: null } w2 && w2.Message.Contains("doesn't define Function DfB"),
            $"target in the database without the function: waits ({string.Join(" | ", pDbNo.Waiting.Select(w => w.Message))})");
        // Text unreadable: existence is enough.
        programs.Remove("ZZ_DF_WRK.OPRID.FieldFormula");
        Check(PlanOf(a, APath, null, aText).Waiting.Count == 0, "target exists, text unreadable: no wait");
        // A declaration the baseline already had isn't re-checked against the database.
        tables["PSPCMPROG"].Clear();
        Check(PlanOf(a, APath, aText.Replace("\"a\"", "\"A\""), aText).Waiting.Count == 0, "declaration unchanged from the baseline: not re-checked");

        // ---- Any container type: a component record program declaring from a pending record program.
        files[BPath] = bText;
        var comp = new ProgramKeys(new[] { (PSCLASSID.COMPONENT, "ZZ_DF_CMP"), (PSCLASSID.MARKET, "GBL"), (PSCLASSID.RECORD, "ZZ_DF_WRK"), (PSCLASSID.METHOD, "RowInit") });
        string compText = "Declare Function DfB PeopleCode ZZ_DF_WRK.OPRID FieldFormula;\nLocal string &x = DfB();\n";
        var pComp = PlanOf(comp, "components/ZZ_DF_CMP.GBL/ZZ_DF_WRK.RowInit.pcode", null, compText);
        Check(pComp.Waiting.Any(w => w.SatisfiedBy == BPath), "component record PeopleCode: waits on the pending record program");
        // An app class declaring from a pending record program.
        var cls = new ProgramKeys(new[] { (PSCLASSID.APPLICATION_PACKAGE, "ZZ_DF"), (PSCLASSID.APPLICATION_CLASS, "Thing"), (PSCLASSID.METHOD, "OnExecute") });
        string clsText = "class Thing\n   method Go();\nend-class;\nDeclare Function DfB PeopleCode ZZ_DF_WRK.OPRID FieldFormula;\nmethod Go\n   Local string &x = DfB();\nend-method;\n";
        var clsDecls = DeclaredFunctions.Declarations(clsText);
        Check(clsDecls.Count == 1 && clsDecls[0].Path == BPath, "app class: its Declare Function lines are found");

        // ---- Same Apply: B Ready, A waits on B; Apply All Ready applies B first, then A.
        var aItem = new ReviewItem(new ChangedFile(APath, FileChange.Added), ReviewCategory.Code) { Program = a, Status = ReviewStatus.Pending, Submission = Submission.Submitted };
        ReviewPlanner.WaitOnContainers(aItem, PlanOf(a, APath, null, aText), Array.Empty<ManagedDependency>());
        var bPlan = PlanOf(b, BPath, null, bText);
        var bItem = new ReviewItem(new ChangedFile(BPath, FileChange.Added), ReviewCategory.Code) { Program = b, Status = ReviewStatus.Pending, Submission = Submission.Submitted };
        ReviewPlanner.WaitOnContainers(bItem, bPlan, Array.Empty<ManagedDependency>());
        Check(aItem.Readiness == Readiness.Waiting && bItem.Readiness == Readiness.Ready, $"A waits, B Ready ({aItem.Reason})");
        Check(aItem.Reason != null && aItem.Reason.StartsWith($"Waits for {BPath} (it defines DfB); applied after it."), $"A's reason: {aItem.Reason}");
        var items = new List<ReviewItem> { aItem, bItem };
        ApplyOrder.MarkCycles(items);
        Check(aItem.Managed!.CycleWith.Count == 0 && aItem.Readiness == Readiness.Waiting, "no cycle: A still waits");
        var scope = ApplyOrder.WithCycles(items, items.Select(i => i.Path));
        Check(ApplyOrder.WillFollow(items, scope).SequenceEqual(new[] { aItem }), "Apply All Ready: A will follow B");
        Check(ApplyOrder.NextRound(items, scope, new HashSet<string>()) is { Count: 1 } r1 && r1[0] == bItem, "round 1: B only");
        Check(ApplyOrder.NextRound(items, scope, new HashSet<string>(new[] { BPath })).Count == 0, "B failed: A isn't attempted");

        // ---- Cycle: A declares from B and B from A, both pending.
        string bCycle = "Declare Function DfA PeopleCode ZZ_DF_WRK.DESCR FieldFormula;\n\nFunction DfB() Returns string\n   Return \"b\";\nEnd-Function;\n\n" +
                        "Function DfB2(&n As number, &s As string) Returns number\n   Return &n + Len(DfA());\nEnd-Function;\n";
        files[BPath] = bCycle;
        var ca = new ReviewItem(new ChangedFile(APath, FileChange.Added), ReviewCategory.Code) { Program = a, Status = ReviewStatus.Pending, Submission = Submission.Submitted };
        ReviewPlanner.WaitOnContainers(ca, PlanOf(a, APath, null, aText), Array.Empty<ManagedDependency>());
        var cb = new ReviewItem(new ChangedFile(BPath, FileChange.Added), ReviewCategory.Code) { Program = b, Status = ReviewStatus.Pending, Submission = Submission.Submitted };
        ReviewPlanner.WaitOnContainers(cb, PlanOf(b, BPath, null, bCycle), Array.Empty<ManagedDependency>());
        var cycleItems = new List<ReviewItem> { ca, cb };
        Check(ApplyOrder.Cycles(cycleItems) is { Count: 1 } cyc && cyc[0].Count == 2, "A and B declare from each other: a cycle");
        ApplyOrder.MarkCycles(cycleItems);
        Check(ca.CanApply && cb.CanApply && ca.Managed!.CycleWith.SequenceEqual(new[] { BPath }) && cb.Managed!.CycleWith.SequenceEqual(new[] { APath }),
            "cycle: Ready together, each with the other");
        string note = string.Join(" ", ca.Notes);
        Check(note.Contains("declare each other's functions") && note.Contains("stub"), $"cycle note says why and how ({note})");
        Check(ApplyOrder.NextRound(cycleItems, ApplyOrder.WithCycles(cycleItems, new[] { APath }), new HashSet<string>()).Count == 2, "cycle: applied as one unit");

        // ---- The function stub (what a cycle saves first).
        string? stub = FunctionStub.Build("import ZZ_DF:*;\n" + bCycle + "\nFunction DfP(&x As number)\n   WinMessage(\"p\");\nEnd-Function;\nLocal string &top = DfA();\n");
        Console.WriteLine("---- stub:\n" + stub);
        Check(stub != null && stub.Contains("import ZZ_DF:*;") && !stub.Contains("Declare Function") && !stub.Contains("&top")
              && stub.Contains("Function DfB() Returns string\n   Local any &arStub;\n   Return &arStub;\nEnd-Function;")
              && stub.Contains("Function DfB2(&n As number, &s As string) Returns number\n   Local any &arStub;\n   Return &arStub;\nEnd-Function;")
              && stub.Contains("Function DfP(&x As number)\nEnd-Function;") && !stub.Contains("WinMessage"),
            "function stub: imports and headers kept, bodies replaced (Return of an any for Returns), declares and main-line code dropped");
        Check(stub != null && FunctionStub.Build(stub) != null && DeclaredFunctions.Defines(stub).SetEquals(new[] { "DfB", "DfB2", "DfP" }), "function stub parses (its own stub builds), 3 functions");
        Check(FunctionStub.Build("Function Broken(\n") == null, "function stub: parser errors give null");
        Check(CycleApplier.StubFor(b, bCycle) == FunctionStub.Build(bCycle), "CycleApplier.StubFor: a record program gets the function stub");
        string clsStubText = "class Thing\n   method Go();\nend-class;\n\nDeclare Function DfB PeopleCode ZZ_DF_WRK.OPRID FieldFormula;\n\nmethod Go\n   Local string &x = DfB();\nend-method;\n";
        string? clsStub = CycleApplier.StubFor(cls, clsStubText);
        Check(clsStub != null && !clsStub.Contains("Declare Function") && clsStub.Contains("method Go();") && !clsStub.Contains("&x"),
            $"CycleApplier.StubFor: a class gets its class stub, without Declare Function ({clsStub})");

        // Steps for a function cycle: no Create (record programs aren't created), one stub, then both in full.
        var members = new List<CycleApplier.Member>
        {
            new(APath, "ZZ_DF_WRK.DESCR.FieldFormula", aText, false, null, NoProgramBefore: true) { Names = new[] { "DfA" } },
            new(BPath, "ZZ_DF_WRK.OPRID.FieldFormula", bCycle, false, null, NoProgramBefore: true) { Names = new[] { "DfB", "DfB2" } },
        };
        var steps = CycleApplier.Steps(members);
        Check(steps.Count == 3 && steps[0].Kind == CycleApplier.StepKind.Stub && steps[1].Kind == CycleApplier.StepKind.Full && steps[2].Kind == CycleApplier.StepKind.Full
              && steps[0].Path == steps[2].Path && steps[1].Path != steps[0].Path,
            $"function cycle steps: stub, full, full ({string.Join(", ", steps)})");
        // A uses DfB once, B uses DfA once: tie, path order: A (DESCR) full first, B stubbed.
        Check(steps[0].Path == BPath, "tie on uses: path order picks A to save in full first");
        Check(CycleApplier.RestorePlan(members, new[] { BPath }, Array.Empty<string>()).SequenceEqual(new[] { (BPath, CycleApplier.RestoreKind.DeleteProgram) }),
            "a stubbed new record program is deleted on failure");

        // ---- No stub when the database versions already give each save what it needs.
        string aOld = "Function DfA() Returns string\n   Return \"a0\";\nEnd-Function;\n";
        string bOld = "Function DfB() Returns string\n   Return \"b0\";\nEnd-Function;\n\nFunction DfB2(&n As number, &s As string) Returns number\n   Return 0;\nEnd-Function;\n";
        CycleApplier.Member Fm(string path, string text, string? db, bool noProgramBefore = false) =>
            new(path, path == APath ? "ZZ_DF_WRK.DESCR.FieldFormula" : "ZZ_DF_WRK.OPRID.FieldFormula", text, false, db, noProgramBefore) { Names = DeclaredFunctions.Defines(text).ToList(), Needs = CycleApplier.FunctionNeeds(text, new[] { APath, BPath }) };
        string Line(IEnumerable<CycleApplier.Step> st) => string.Join(" ", st.Select(x => $"{x.Kind}:{(x.Path == APath ? "A" : "B")}"));
        // B's database version defines DfB() (what A declares): A in full first (against B's old version), then B: no stub.
        var covered = CycleApplier.Steps(new[] { Fm(APath, aText, null, true), Fm(BPath, bCycle, bOld) });
        Check(Line(covered) == "Full:A Full:B", $"database version covers it: no stub ({Line(covered)})");
        // Nothing in the database covers: stub route, the new program stubbed, the existing one saved in full first.
        var newA = CycleApplier.Steps(new[] { Fm(APath, aText, null, true), Fm(BPath, bCycle, "Function Other()\nEnd-Function;\n") });
        Check(Line(newA) == "Stub:A Full:B Full:A", $"new and existing: the new one is stubbed, never the existing one ({Line(newA)})");
        var newB = CycleApplier.Steps(new[] { Fm(APath, aText, "Function Other()\nEnd-Function;\n"), Fm(BPath, bCycle, null, true) });
        Check(Line(newB) == "Stub:B Full:A Full:B", $"new and existing, other way round ({Line(newB)})");
        // Both exist, neither covers: one existing stubbed (uses, then path order).
        var bothOld = CycleApplier.Steps(new[] { Fm(APath, aText, "Function Other()\nEnd-Function;\n"), Fm(BPath, bCycle, "Function Other()\nEnd-Function;\n") });
        Check(Line(bothOld) == "Stub:B Full:A Full:B", $"both exist: one stubbed ({Line(bothOld)})");
        // B's old DfB2 has other parameters: not covered.
        var otherParams = CycleApplier.Steps(new[] { Fm(APath, aText.Replace("DfB()", "DfB2(1, \"x\")").Replace("Function DfB ", "Function DfB2 "), null, true),
                                                    Fm(BPath, bCycle, "Function DfB2(&n As number) Returns number\n   Return 0;\nEnd-Function;\n") });
        Check(otherParams.Any(st => st.Kind == CycleApplier.StepKind.Stub), $"database version with other parameters: stub route ({Line(otherParams)})");
        // Fallback after a "covered" first save didn't compile: every member but the first is stubbed, covered or not.
        var coverMembers = new[] { Fm(APath, aText, null, true), Fm(BPath, bCycle, bOld) };
        var fallback = CycleApplier.Steps(coverMembers, allowNoStub: false);
        Check(Line(fallback) == "Stub:A Full:B Full:A", $"fallback: the stub route stubs every member but the first ({Line(fallback)})");
        var fallbackOld = CycleApplier.Steps(new[] { Fm(APath, aText, aOld), Fm(BPath, bCycle, bOld) }, allowNoStub: false);
        Check(fallbackOld.Count(st => st.Kind == CycleApplier.StepKind.Stub) == 1, $"fallback, both existing and covered: one stubbed anyway ({Line(fallbackOld)})");
        Check(CycleApplier.FunctionNeeds(aText, new[] { APath, BPath }).SequenceEqual(new[] { new CycleApplier.FunctionNeed(BPath, "DfB") }), "FunctionNeeds: declares from other members only");

        // ---- After a partial failure: a member saved in full that declares what a restored one doesn't define is named.
        var gapMembers = new[] { Fm(APath, aText, null, true), Fm(BPath, bCycle, aOld.Replace("DfA", "DfOld")) };
        var gaps = CycleApplier.DeclarationGaps(gapMembers, fullSaved: new[] { APath });
        Check(gaps.Count == 1 && gaps[0] == "ZZ_DF_WRK.DESCR.FieldFormula now declares Function DfB, which ZZ_DF_WRK.OPRID.FieldFormula doesn't define until it is applied.",
            $"partial failure: the gap is named ({string.Join(" | ", gaps)})");
        Check(CycleApplier.DeclarationGaps(gapMembers, fullSaved: new[] { APath, BPath }).Count == 0, "all saved in full: no gap");
        // The put-back version defines it, but with another parameter count: still a gap.
        var gapParams = new[] { Fm(APath, aText, null, true), Fm(BPath, bCycle, "Function DfB(&x As number) Returns string\n   Return \"\";\nEnd-Function;\n") };
        Check(CycleApplier.DeclarationGaps(gapParams, fullSaved: new[] { APath }).Count == 1, "partial failure: a put-back version with other parameters is a gap");
        Check(CycleApplier.DeclarationGaps(new[] { Fm(APath, aText, null, true), Fm(BPath, bCycle, bOld) }, fullSaved: new[] { APath }).Count == 0,
            "partial failure: a put-back version with the same function and parameters is no gap");

        // ---- Stub journal: written before a stub save, cleared after the full save or restore; review warns from it.
        string root = Path.Combine(Path.GetTempPath(), "df-journal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Check(StubJournal.Load(root).Count == 0, "journal: empty to start");
            StubJournal.Add(root, new StubJournal.Entry(BPath, "ZZ_DF_WRK.OPRID.FieldFormula", "old text", false, "stub text"));
            var loaded = StubJournal.Load(root);
            Check(loaded.Count == 1 && loaded[0].Path == BPath && loaded[0].DatabaseText == "old text" && loaded[0].StubText == "stub text", "journal: entry kept with the pre-stub text");
            Check(StubJournal.Find(root, BPath.ToUpperInvariant()) != null && StubJournal.Find(root, APath) == null, "journal: found by path, case-insensitively");
            Check(StubJournal.Warning(loaded[0]).Contains("left as a stub in the database by an interrupted Apply") && StubJournal.Warning(loaded[0]).Contains("Apply it again"),
                $"journal warning: {StubJournal.Warning(loaded[0])}");
            Check(StubJournal.LooksLikeStub("Function DfB() Returns string\n   Local any &arStub;\n   Return &arStub;\nEnd-Function;\n") && !StubJournal.LooksLikeStub(bText),
                "a database text with &arStub is recognised as a stub");
            StubJournal.Remove(root, BPath);
            Check(StubJournal.Load(root).Count == 0, "journal: cleared after the full save or restore");
            // Is it still our stub? A function stub by its shape, a class stub by its text; anything else isn't.
            var e2 = new StubJournal.Entry(BPath, "B", null, true, "class Q\r\nend-class;\r\n");
            Check(StubJournal.IsStillStub(e2, "Function DfB() Returns string\n   Local any &arStub;\n   Return &arStub;\nEnd-Function;\n"), "still a stub: function stub shape");
            Check(StubJournal.IsStillStub(e2, "class Q\nend-class;\n"), "still a stub: same text as the journaled stub (line endings aside)");
            Check(!StubJournal.IsStillStub(e2, bText) && !StubJournal.IsStillStub(e2, null), "not a stub: real code, or no program");
        }
        finally { Directory.Delete(root, true); }

        // ---- Minor: a header whose parameter list starts on the next line.
        string nl = "Function DfQ\n   ()\n   Returns string\n   Return \"q\";\nEnd-Function;\nFunction DfR\n   (&x As number)\n   Return;\nEnd-Function;\n";
        string? nlStub = FunctionStub.Build(nl);
        Check(nlStub != null && nlStub.Contains("Function DfQ\n   ()\n   Returns string\n   Local any &arStub;") && nlStub.Contains("Function DfR\n   (&x As number)\nEnd-Function;"),
            $"function stub: header across lines kept whole ({nlStub})");

        // ---- An added program left as our stub isn't refused as "already exists"; one that isn't our stub (any more) is.
        tables["PSPCMPROG"].Add(Prog("ZZ_DF_WRK", "OPRID", "FieldFormula"));
        var journaledB = new StubJournal.Entry(BPath, "ZZ_DF_WRK.OPRID.FieldFormula", null, true, FunctionStub.Build(bText)!);
        ManagedPlan PlanAdded(string? dbText)
        {
            if (dbText == null) programs.Remove("ZZ_DF_WRK.OPRID.FieldFormula"); else programs["ZZ_DF_WRK.OPRID.FieldFormula"] = dbText;
            return new PeopleCodeChanges(b).Plan(new ManagedContext(BPath, null, bText, db, ReadFile, IsChanged) { InterruptedStub = p => p == BPath ? journaledB : null });
        }
        var ownStub = PlanAdded(FunctionStub.Build(bText));
        Check(!ownStub.Problems.Any(p => p.Contains("already exists")) && ownStub.CanApply && !ownStub.Program!.Contains("already exists\""),
            $"added program that is still our stub: applies over it ({string.Join(" | ", ownStub.Problems)})");
        var notStub = PlanAdded("Function DfB() Returns string\n   Return \"someone's\";\nEnd-Function;\n");
        Check(notStub.Problems.Any(p => p.Contains("already exists")), "added program whose database text isn't our stub (any more): refused as already existing");
        tables["PSPCMPROG"].Clear();
        programs.Clear();

        // ---- Reverse: a change that removes a function other programs declare.
        files.Clear();
        tables["PSPCMPROG"].Add(Prog("ZZ_DF_WRK", "OPRID", "FieldFormula"));
        tables["PSPCMNAME"].Add(R("OBJECTID1", "1", "OBJECTVALUE1", "ZZ_DF_OTH", "OBJECTID2", "2", "OBJECTVALUE2", "EMPLID", "OBJECTID3", "12", "OBJECTVALUE3", "FieldChange", "OBJECTID4", "0",
            "NAMENUM", "2", "RECNAME", "ZZ_DF_WRK", "REFNAME", "OPRID"));
        tables["PSPCMNAME"].Add(R("OBJECTID1", "1", "OBJECTVALUE1", "ZZ_DF_WRK", "OBJECTID2", "2", "OBJECTVALUE2", "OPRID", "OBJECTID3", "12", "OBJECTVALUE3", "FieldFormula", "OBJECTID4", "0",
            "NAMENUM", "1", "RECNAME", "ZZ_DF_WRK", "REFNAME", "OPRID"));
        programs["ZZ_DF_OTH.EMPLID.FieldChange"] = "Declare Function DfB PeopleCode ZZ_DF_WRK.OPRID FieldFormula;\nLocal string &x = DfB();\n";
        string bWithout = "Function DfB3() Returns string\n   Return \"b3\";\nEnd-Function;\n";
        var pRemove = PlanOf(b, BPath, bText, bWithout);
        Check(pRemove.Warnings.Any(w => w.Contains("DfB") && w.Contains("ZZ_DF_OTH.EMPLID.FieldChange")) && pRemove.CanApply,
            $"removing a function another program declares: warning naming it ({string.Join(" | ", pRemove.Warnings)})");
        // The declarer is itself pending (its own plan reports it): no warning here.
        files["records/ZZ_DF_OTH/EMPLID.FieldChange.pcode"] = "Local string &x = \"no more\";\n";
        Check(!PlanOf(b, BPath, bText, bWithout).Warnings.Any(w => w.Contains("ZZ_DF_OTH")), "pending declarer: no reverse warning");
        files.Clear();
        // A program that only refers to the field (no declare of the removed function): no warning.
        programs["ZZ_DF_OTH.EMPLID.FieldChange"] = "Local string &x = ZZ_DF_WRK.OPRID;\n";
        Check(!PlanOf(b, BPath, bText, bWithout).Warnings.Any(w => w.Contains("ZZ_DF_OTH")), "a field reference, not a declare: no warning");
        // ---- The guide says it.
        var guideType = typeof(AppRefiner.ProjectSync.SyncYaml).Assembly.GetType("AppRefiner.ProjectSync.SyncGuide")!;
        string guide = (string)guideType.GetProperty("Text", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!;
        Check(guide.Contains("`Declare Function X PeopleCode REC.FIELD EVENT` from one of your own programs is applied in order"), "guide: declared functions from your own programs are applied in order");
        // Keeping the function: nothing is looked up.
        Check(PlanOf(b, BPath, bText, bText + "\n").Warnings.Count == 0, "function kept: no warning");
        return fails;
    }
}

/// <summary>FakeDb plus program text (GetPeopleCodeProgram), keyed by the dotted object values.</summary>
public class FakeDbPc : FakeDb
{
    public Dictionary<string, string> Programs = new();

    public static IDataManager Create(Dictionary<string, List<Dictionary<string, string>>> tables, Dictionary<string, string> programs)
    {
        var dm = DispatchProxy.Create<IDataManager, FakeDbPc>();
        ((FakeDbPc)(object)dm).Tables = tables;
        ((FakeDbPc)(object)dm).Programs = programs;
        return dm;
    }

    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
        if (m!.Name == "GetPeopleCodeProgram")
        {
            var target = (OpenTarget)a![0]!;
            string key = string.Join(".", target.ObjectValues.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()));
            return Programs.TryGetValue(key, out var text) ? text : null;
        }
        return base.Invoke(m, a);
    }
}
