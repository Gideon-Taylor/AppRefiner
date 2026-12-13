using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;
using AppRefiner.Metadata;

static class PeopleCodeApplyTests
{
    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var rec = new ProgramKeys(new[] { (PSCLASSID.RECORD, "ZZ_REC"), (PSCLASSID.FIELD, "ZZ_FLD"), (PSCLASSID.METHOD, "FieldChange") });
        string fn = PeopleCodeSave.SaveFunction("ArSave1", rec, "ZZ_REC.ZZ_FLD.FieldChange", "If\tTrue Then\r\n   WinMessage(\"é\");\r\nEnd-If;");
        Check(fn.Contains("&d.ObjectID#0# = 1;") && fn.Contains("&d.ObjectID#2# = 12;"), "save: new key pairs 0-based");
        Check(fn.Contains("create %metadata:Key(1, \"ZZ_REC\", 2, \"ZZ_FLD\", 12, \"FieldChange\")"), "save: existing key");
        Check(fn.Contains("OBJECTID4 = 0"), "save: shorter key guard");
        Check(fn.Contains("Char(9)") && !fn.Contains("\r"), "save: tab kept, CR dropped");
        Check(!System.Text.RegularExpressions.Regex.IsMatch(fn, @"\b(INSERT|UPDATE|DELETE)\b"), "save: SELECT only");
        var sub = new ProgramKeys(new[] { (PSCLASSID.APPLICATION_PACKAGE, "ZZ_P"), (PSCLASSID.APPLICATION_PACKAGE1, "Sub"), (PSCLASSID.APPLICATION_CLASS, "C"), (PSCLASSID.METHOD, "OnExecute") });
        Check(PeopleCodeSave.SaveFunction("ArSave2", sub, "ZZ_P:Sub:C", "class C end-class;").Contains("&d.ObjectID#1# = 105;"), "save: subpackage id 105");
        Check(PeopleCodeSave.NormalisedText("a\r\nb\rc") == "a\nb\nc", "normalised text LF");
        var err = PeopleCodeSave.ParseCompileError("1 save (expect OK): ERR: compile: Package ZZ_ARPC:Missing not found. (2,90) [8,22]\n");
        Check(err is { Start: 8, End: 22 } && err.Message == "Package ZZ_ARPC:Missing not found. (2,90)", "compile error parsed");
        Check(PeopleCodeSave.ParseCompileError("1 save (expect OK): OK: saved X\n") == null, "no compile error");
        Check(MetadataTemplates.StrExact(new string('x', 450) + "\t\"q\"").Contains("Char(9)"), "StrExact long + tab + quote");
        // C1: an added program refuses one that already exists; an edit doesn't check.
        string fnNew = PeopleCodeSave.SaveFunction("ArSave1", rec, "ZZ_REC.ZZ_FLD.FieldChange", "x", expectNew: true);
        int iGuard = fnNew.IndexOf("If &n > 0 Then\n         Return \"ERR: \" | \"ZZ_REC.ZZ_FLD.FieldChange\" | \" already exists\";");
        Check(iGuard > fnNew.IndexOf("SELECT COUNT(*) FROM PSPCMPROG") && iGuard < fnNew.IndexOf("&isNew = (&n = 0);"), "save expectNew: &n > 0 returns ERR already exists, after the count, before CreateDefn/GetDefnToUpdate");
        Check(!fn.Contains("already exists") && fn.Contains("GetDefnToUpdate"), "save default (update): no already-exists branch");
        Check(PeopleCodeSave.BuildSaveProgram(rec, "L", "x", expectNew: true).Contains("already exists") && !PeopleCodeSave.BuildSaveProgram(rec, "L", "x").Contains("already exists"), "BuildSaveProgram passes expectNew");
        Check(PeopleCodeSave.IsAlreadyExists("1 ZZ (expect OK): ERR: ZZ_P:A already exists\n") && !PeopleCodeSave.IsAlreadyExists("1 save: ERR: compile: x [1,2]"), "IsAlreadyExists");
        // Task 2: the compiler message is one line before it's returned.
        int iSub = fn.IndexOf("&msg = Substitute(Substitute(&msg, Char(13), \" \"), Char(10), \" \");");
        Check(iSub > 0 && iSub < fn.IndexOf("Return \"ERR: compile: \""), "save: compile message line breaks replaced before return");
        fails += PlanTests();
        fails += ApplyTests();
        fails += PackageChainTests();
        fails += ApplyOrderTests();
        fails += CycleTests();
        return fails;
    }

    static int CycleTests()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        string cls =
            "import ZZ_P:B;\r\n" +
            "\r\n" +
            "class A\r\n" +
            "   method A();\r\n" +
            "   method Count(&b As ZZ_P:B) Returns integer;\r\n" +
            "   method Touch();\r\n" +
            "   property string Label get set;\r\n" +
            "private\r\n" +
            "   instance string &label;\r\n" +
            "end-class;\r\n" +
            "\r\n" +
            "method A\r\n" +
            "   &label = \"start\";\r\n" +
            "end-method;\r\n" +
            "\r\n" +
            "method Count\r\n" +
            "   /+ &b as ZZ_P:B +/\r\n" +
            "   /+ Returns Integer +/\r\n" +
            "   Local integer &n = &b.Size();\r\n" +
            "   If &n > 3 Then\r\n" +
            "      WinMessage(\"big\");\r\n" +
            "   End-If;\r\n" +
            "   Return &n;\r\n" +
            "end-method;\r\n" +
            "\r\n" +
            "method Touch\r\n" +
            "end-method;\r\n" +
            "\r\n" +
            "get Label\r\n" +
            "   /+ Returns String +/\r\n" +
            "   Return Upper(&label);\r\n" +
            "end-get;\r\n" +
            "\r\n" +
            "set Label\r\n" +
            "   /+ &NewValue as String +/\r\n" +
            "   &label = &NewValue | \"!\";\r\n" +
            "end-set;\r\n";
        string? stub = ClassStub.Build(cls);
        Check(stub != null, "stub: built");
        if (stub != null)
        {
            var scan = AppRefiner.ProjectSync.References.ReferenceScanner.ScanPeopleCode(stub);
            Check(scan.ParseErrors == 0, "stub: parses with 0 errors");
            Check(stub.Contains("method Count(&b As ZZ_P:B) Returns integer;") && stub.Contains("method A\r\n") && stub.Contains("method Count\r\n") &&
                  stub.Contains("method Touch\r\nend-method;") && System.Text.RegularExpressions.Regex.Matches(stub, "end-method;").Count == 3,
                  "stub: every method header and end-method kept");
            Check(stub.Contains("get Label") && stub.Contains("end-get;") && stub.Contains("set Label") && stub.Contains("end-set;"), "stub: get/set kept");
            Check(stub.Contains("/+ Returns Integer +/") && stub.Contains("/+ &b as ZZ_P:B +/") && stub.Contains("/+ Returns String +/"), "stub: annotations kept");
            Check(stub.StartsWith("import ZZ_P:B;\r\n\r\nclass A\r\n") && stub.Contains("   instance string &label;\r\nend-class;\r\n"), "stub: imports and declarations byte-identical");
            Check(!stub.Contains("\"start\"") && !stub.Contains("Size()") && !stub.Contains("WinMessage") && !stub.Contains("Return &n") &&
                  !stub.Contains("Upper(") && !stub.Contains("\"!\""), "stub: no statement from the bodies");
        }
        Check(ClassStub.Build("class A\n   method X(;\nend-class;\n") == null, "stub: parse error -> null");
        Check(ClassStub.Build("class A\nend-class;\n") == "class A\nend-class;\n", "stub: nothing to empty -> same text");

        // Order: the member with the fewest uses of the others is saved in full first; the rest are stubs.
        CycleApplier.Member M(string name, string text, bool isNew = false, string? db = "old") =>
            new($"app_packages/ZZ_P/{name}.pcode", "ZZ_P:" + name, text, isNew, isNew ? null : db);
        var a = M("A", "import ZZ_P:B;\nclass A\n method F(&b As B);\nend-class;\nmethod F\n /+ &b as ZZ_P:B +/\n Local B &x = &b;\n &x = create B();\n &x = create ZZ_P:B();\nend-method;\n");
        var b = M("B", "import ZZ_P:A;\nclass B\n method G(&a As A);\nend-class;\nmethod G\n /+ &a as ZZ_P:A +/\nend-method;\n", isNew: true);
        var order = CycleApplier.Order(new[] { a, b });
        // An existing class is never stubbed while a new one can be: B (new) is the stub, A (existing) saved in full first.
        Check(order.FullFirst == a.Path && order.Stubs.SequenceEqual(new[] { b.Path }), "order: the new class is stubbed, the existing one saved in full first");
        var bOld = b with { IsNew = false, DatabaseText = "old" };
        var orderOld = CycleApplier.Order(new[] { a, bOld });
        Check(orderOld.FullFirst == bOld.Path && orderOld.Stubs.SequenceEqual(new[] { a.Path }), "order: all existing: fewest uses saved in full first");
        Check(CycleApplier.Uses(a, new[] { b }) > CycleApplier.Uses(b, new[] { a }), "order: uses counted");
        var tie1 = M("C", "import ZZ_P:D;\nclass C\nend-class;\n");
        var tie2 = M("D", "import ZZ_P:C;\nclass D\nend-class;\n");
        var tie = CycleApplier.Order(new[] { tie2, tie1 });
        Check(tie.FullFirst == tie1.Path && tie.Stubs.SequenceEqual(new[] { tie2.Path }), "order: tie -> path order");

        var steps = CycleApplier.Steps(new[] { a, b });
        string Line(IEnumerable<CycleApplier.Step> s) => string.Join(" ", s.Select(x => $"{x.Kind}:{x.Path.Split('/')[^1][..1]}"));
        Check(Line(steps) == "Create:B Stub:B Full:A Full:B", "steps: create, stub (the new class), full first, then the rest: " + Line(steps));
        var three = new[] { M("Y", "import ZZ_P:*;\nclass Y\nend-class;\nmethod q\n &x = create ZZ_P:Z();\n &y = create ZZ_P:X();\nend-method;\n"),
                            M("X", "import ZZ_P:*;\nclass X\nend-class;\n", isNew: true),
                            M("Z", "import ZZ_P:*;\nclass Z\nend-class;\nmethod q\n &x = create X();\nend-method;\n", isNew: true) };
        var steps3 = CycleApplier.Steps(three);
        Check(Line(steps3) == "Create:X Create:Z Stub:X Stub:Z Full:Y Full:X Full:Z", "steps: three members, the new ones stubbed: " + Line(steps3));
        int iStub = steps.FindIndex(s => s.Kind == CycleApplier.StepKind.Stub), iFull = steps.FindIndex(s => s.Kind == CycleApplier.StepKind.Full);
        Check(iStub >= 0 && iStub < iFull && steps[iFull].Path == order.FullFirst, "steps: stub precedes the chosen class's full save");

        // Restore: stubbed but not saved in full: an existing class gets its database text back, a new one loses its program.
        var restore = CycleApplier.RestorePlan(three, stubbed: new[] { three[0].Path, three[2].Path }, fullSaved: new[] { three[1].Path });
        Check(restore.Count == 2 && restore[0] == (three[0].Path, CycleApplier.RestoreKind.SaveDatabaseText) &&
              restore[1] == (three[2].Path, CycleApplier.RestoreKind.DeleteProgram), "restore: existing -> database text, new -> delete program");
        var restore2 = CycleApplier.RestorePlan(three, stubbed: new[] { three[0].Path, three[2].Path }, fullSaved: new[] { three[1].Path, three[0].Path });
        Check(restore2.Count == 1 && restore2[0].Path == three[2].Path, "restore: a member saved in full stays");
        var noDb = M("W", "class W\nend-class;\n", db: null);
        Check(CycleApplier.RestorePlan(new[] { noDb }, new[] { noDb.Path }, Array.Empty<string>()).Single().Kind == CycleApplier.RestoreKind.CantRestore,
              "restore: existing class whose text couldn't be read -> never deleted (CantRestore)");
        var emptyBefore = noDb with { NoProgramBefore = true };
        Check(CycleApplier.RestorePlan(new[] { emptyBefore }, new[] { emptyBefore.Path }, Array.Empty<string>()).Single().Kind == CycleApplier.RestoreKind.DeleteProgram,
              "restore: existing class known to have had no program -> delete program");
        var newNoDb = M("V", "class V\nend-class;\n", isNew: true);
        Check(CycleApplier.RestorePlan(new[] { newNoDb }, new[] { newNoDb.Path }, Array.Empty<string>()).Single().Kind == CycleApplier.RestoreKind.DeleteProgram,
              "restore: class created in this Apply -> delete program");
        var withText = M("U", "class U\nend-class;\n") with { NoProgramBefore = true };
        Check(CycleApplier.RestorePlan(new[] { withText }, new[] { withText.Path }, Array.Empty<string>()).Single().Kind == CycleApplier.RestoreKind.SaveDatabaseText,
              "restore: database text wins");
        var delFn = CycleApplier.RestoreProgram(new ProgramKeys(new[] { (PSCLASSID.APPLICATION_PACKAGE, "ZZ_P"), (PSCLASSID.APPLICATION_CLASS, "Z"), (PSCLASSID.METHOD, "OnExecute") }),
            "ZZ_P:Z", null);
        Check(delFn.Contains("DeleteDefn") && delFn.Contains("OK: no program") && !System.Text.RegularExpressions.Regex.IsMatch(delFn, @"\b(INSERT|UPDATE|DELETE) "), "restore program: delete, missing is OK, SELECT only");
        var saveFn = CycleApplier.RestoreProgram(new ProgramKeys(new[] { (PSCLASSID.APPLICATION_PACKAGE, "ZZ_P"), (PSCLASSID.APPLICATION_CLASS, "Y"), (PSCLASSID.METHOD, "OnExecute") }),
            "ZZ_P:Y", "class Y\nend-class;\n");
        Check(saveFn.Contains("UpdateProgram") && !saveFn.Contains("DeleteDefn"), "restore program: save database text");
        return fails;
    }

    static int ApplyOrderTests()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        ReviewItem Item(string name, params string[] waitsOn)
        {
            var keys = new ProgramKeys(new[] { (PSCLASSID.APPLICATION_PACKAGE, "ZZ_P"), (PSCLASSID.APPLICATION_CLASS, name), (PSCLASSID.METHOD, "OnExecute") });
            var plan = new ManagedPlan(new PeopleCodeChanges(keys), "ZZ_P:" + name, ManagedAction.Update) { Program = "x" };
            foreach (string w in waitsOn) plan.Waiting.Add(new ManagedDependency("application class", "ZZ_P:" + w, $"Apply ZZ_P:{w} first.", P(w)));
            return new ReviewItem(new ChangedFile(P(name), FileChange.Modified), ReviewCategory.Code)
            {
                Managed = plan, Readiness = waitsOn.Length > 0 ? Readiness.Waiting : Readiness.Ready, Status = ReviewStatus.Pending, Submission = Submission.Submitted,
            };
        }
        static string P(string name) => $"app_packages/ZZ_P/{name}.pcode";
        HashSet<string> Set(params string[] names) => new(names.Select(P), StringComparer.OrdinalIgnoreCase);
        string Names(IEnumerable<ReviewItem> items) => string.Join(",", items.Select(i => i.Managed!.Name[5..]));
        void Applied(List<ReviewItem> items, string name)
        {
            items.RemoveAll(i => i.Path == P(name));
            foreach (var i in items)
                if (i.Managed!.Waiting.RemoveAll(w => w.SatisfiedBy == P(name)) > 0 && i.Managed.Waiting.Count == 0) i.Readiness = Readiness.Ready;
        }

        // A <-> B: one cycle, both Ready after marking.
        var ab = new List<ReviewItem> { Item("A", "B"), Item("B", "A") };
        var cyc = ApplyOrder.Cycles(ab);
        Check(cyc.Count == 1 && cyc[0].SequenceEqual(new[] { P("A"), P("B") }), "cycles: A<->B is one group, sorted");
        Check(ApplyOrder.WillFollow(ab, Set("A", "B")).Count == 2, "will follow: unmarked A<->B both follow");
        ApplyOrder.MarkCycles(ab);
        Check(ab.All(i => i.Readiness == Readiness.Ready && i.CanApply && i.Managed!.Waiting.Count == 0), "mark: A<->B Ready, in-cycle Waiting dropped");
        Check(ab[0].Managed!.CycleWith.SequenceEqual(new[] { P("B") }) && ab[1].Managed!.CycleWith.SequenceEqual(new[] { P("A") }), "mark: CycleWith the other member");
        Check(ab[0].Notes.Contains("Applied together with ZZ_P:B (they import each other): one is saved as a stub first."), "mark: note");
        Check(Names(ApplyOrder.NextRound(ab, Set("A", "B"), Set())) == "A,B", "next round: a cycle's members come together");
        Check(ApplyOrder.NextRound(ab, Set("A"), Set()).Count == 0, "next round: a cycle member outside the scope isn't pulled in");
        Check(ApplyOrder.NextRound(ab, Set("A", "B"), Set("B")).Count == 0, "next round: failed member, none of the cycle");

        // A <-> B, B also waits on pending-new C: not Ready until C is applied.
        var abc = new List<ReviewItem> { Item("A", "B"), Item("B", "A", "C"), Item("C") };
        Check(ApplyOrder.Cycles(abc).Count == 1, "cycles: A<->B with outside C, one group");
        ApplyOrder.MarkCycles(abc);
        Check(abc[0].Readiness == Readiness.Waiting && abc[1].Readiness == Readiness.Waiting && abc[0].Managed!.CycleWith.Count == 0 &&
              abc[1].Managed!.Waiting.Count == 2, "mark: cycle waiting on outside C stays Waiting, untouched");
        var all = Set("A", "B", "C");
        Check(Names(ApplyOrder.NextRound(abc, all, Set())) == "C", "next round: C only");
        Check(Names(ApplyOrder.WillFollow(abc, all)) == "A,B", "will follow: A and B after C");
        Check(ApplyOrder.WillFollow(abc, Set("A", "B")).Count == 0, "will follow: not without C in scope");
        Check(ApplyOrder.NextRound(abc, all, Set("C")).Count == 0, "next round: C failed, A and B never");
        Applied(abc, "C");
        ApplyOrder.MarkCycles(abc);
        Check(abc.All(i => i.Readiness == Readiness.Ready) && Names(ApplyOrder.NextRound(abc, all, Set())) == "A,B", "after C: A and B Ready, next round A,B");

        // Confirmed scope frozen: A<->B both wait on C.
        foreach (var (sel, expect) in new[] { (new[] { "A", "C" }, ""), (new[] { "A", "B", "C" }, "A,B") })
        {
            var its = new List<ReviewItem> { Item("A", "B", "C"), Item("B", "A", "C"), Item("C") };
            ApplyOrder.MarkCycles(its);
            var selection = Set(sel);
            var follow = ApplyOrder.WillFollow(its, selection);
            var ready = ApplyOrder.NextRound(its, selection, Set());
            var confirmed = new HashSet<string>(ready.Concat(follow).Select(i => i.Path), StringComparer.OrdinalIgnoreCase);
            string tag = string.Join("", sel);
            Check(Names(ready) == "C" && Names(follow) == expect, $"confirm {tag}: ready C, will follow '{expect}' (got '{Names(follow)}')");
            Applied(its, "C");
            ApplyOrder.MarkCycles(its);
            Check(its.All(i => i.Readiness == Readiness.Ready), $"confirm {tag}: after C, A and B Ready");
            Check(Names(ApplyOrder.NextRound(its, confirmed, Set())) == expect, $"confirm {tag}: round 2 gives '{expect}'");
        }

        // A cycle member with a problem, or open in an editor: not Ready.
        var prob = new List<ReviewItem> { Item("A", "B"), Item("B", "A") };
        prob[1].Managed!.Problems.Add("bad");
        ApplyOrder.MarkCycles(prob);
        Check(prob[0].Readiness == Readiness.Waiting && prob[0].Managed!.Waiting.Count == 1, "mark: member with a problem, cycle not Ready");
        var ed = new List<ReviewItem> { Item("A", "B"), Item("B", "A") };
        ed[0].WaitingOnEditor = true;
        ApplyOrder.MarkCycles(ed);
        Check(ed[1].Readiness == Readiness.Waiting, "mark: member open in an editor, cycle not Ready");

        // I1: a cycle member applied into the editor (didn't compile) is still part of the cycle.
        var app = new List<ReviewItem> { Item("A", "B"), Item("B", "A") };
        app[1].Status = ReviewStatus.Applied;
        Check(ApplyOrder.Cycles(app).Count == 1, "cycles: one member Applied, still found");
        Check(Names(ApplyOrder.WillFollow(app, Set("A", "B"))) == "A,B", "will follow: cycle with an Applied member");
        ApplyOrder.MarkCycles(app);
        Check(app.All(i => i.Readiness == Readiness.Ready && i.CanApply) && app[0].Managed!.CycleWith.SequenceEqual(new[] { P("B") }), "mark: cycle with an Applied member Ready");
        Check(ApplyOrder.WithCycles(app, new[] { P("A") }).SetEquals(Set("A", "B")), "with cycles: Pending A brings Applied B");
        Check(Names(ApplyOrder.NextRound(app, ApplyOrder.WithCycles(app, new[] { P("A") }), Set())) == "A,B", "next round: Apply All Ready scope (Pending A) applies the whole cycle");
        var done = new List<ReviewItem> { Item("A", "B"), Item("B", "A") };
        done[1].Status = ReviewStatus.Done;
        Check(ApplyOrder.Cycles(done).Count == 0, "cycles: a Done member isn't a node");
        var unmarked = new List<ReviewItem> { Item("A", "B", "C"), Item("B", "A"), Item("C") };
        Check(ApplyOrder.WithCycles(unmarked, new[] { P("B") }).SetEquals(Set("A", "B")), "with cycles: unmarked cycle members too, not what they wait on");
        Check(ApplyOrder.WithCycles(unmarked, new[] { P("C") }).SetEquals(Set("C")), "with cycles: no cycle, scope unchanged");

        // I2: a member open in an editor (known even while Waiting on its partner) blocks the cycle and waits on the editor.
        var op = new List<ReviewItem> { Item("A", "B"), Item("B", "A") };
        op[1].OpenInEditor = true;
        ApplyOrder.MarkCycles(op);
        Check(op.All(i => i.Readiness == Readiness.Waiting && !i.CanApply && i.Managed!.CycleWith.Count == 0), "mark: open member, cycle not Ready");
        Check(op[1].WaitingOnEditor && op[1].Reason == ReviewItem.OpenEditorReason("ZZ_P:B") && !op[0].WaitingOnEditor, "mark: open member WaitingOnEditor with the editor reason");
        Check(op[1].Managed!.Waiting.Count == 1, "mark: open member's plan Waiting untouched (editor never enters the plan)");
        var opOut = new List<ReviewItem> { Item("A", "B"), Item("B", "A", "C"), Item("C") };
        opOut[1].OpenInEditor = true;
        opOut[1].Reason = "Apply ZZ_P:A first. Apply ZZ_P:C first. Then check again.";
        ApplyOrder.MarkCycles(opOut);
        Check(opOut[1].WaitingOnEditor && opOut[1].Reason!.StartsWith(ReviewItem.OpenEditorReason("ZZ_P:B")) && opOut[1].Reason.Contains("ZZ_P:C"), "mark: open member also waiting outside keeps that reason");
        Check(ApplyOrder.WillFollow(opOut, Set("A", "B", "C")).Count == 0, "will follow: not a cycle with an open member");
        var opMan = new List<ReviewItem> { Item("A", "B"), Item("B", "A") };
        opMan[1].OpenInEditor = true; opMan[1].Managed!.Problems.Add("bad"); opMan[1].Readiness = Readiness.Manual;
        ApplyOrder.MarkCycles(opMan);
        Check(opMan[1].Readiness == Readiness.Manual && !opMan[1].WaitingOnEditor, "mark: open member with a problem stays By hand");

        // Chain: A waits on B, B waits on C.
        var chain = new List<ReviewItem> { Item("A", "B"), Item("B", "C"), Item("C") };
        Check(ApplyOrder.Cycles(chain).Count == 0, "cycles: chain has none");
        var scope = Set("A", "B", "C");
        Check(Names(ApplyOrder.WillFollow(chain, scope)) == "A,B", "will follow: chain A,B");
        Check(Names(ApplyOrder.NextRound(chain, scope, Set())) == "C", "chain round 1: C");
        Applied(chain, "C");
        Check(Names(ApplyOrder.NextRound(chain, scope, Set())) == "B", "chain round 2: B");
        Applied(chain, "B");
        Check(Names(ApplyOrder.NextRound(chain, scope, Set())) == "A", "chain round 3: A");

        // Failed C: A and B never returned.
        var chain2 = new List<ReviewItem> { Item("A", "C"), Item("B", "C"), Item("C") };
        Check(ApplyOrder.NextRound(chain2, Set("A", "B", "C"), Set("C")).Count == 0, "failed C: nothing");
        chain2[0].Managed!.Waiting.Clear(); chain2[0].Readiness = Readiness.Ready; // A no longer needs C
        Check(Names(ApplyOrder.NextRound(chain2, Set("A", "B", "C"), Set("C"))) == "A", "failed C: independent A still goes");
        return fails;
    }

    static int PackageChainTests()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var pkgs = new[] { "ZZ_P", "Sub", "Sub2" };
        AppRefiner.LiveProject.LiveProjectItem Pkg(int depth, int status = 3)
        {
            var k = AppRefiner.LiveProject.AppPackagePathCompleter.PackageKeys(pkgs.ToList(), depth);
            return new AppRefiner.LiveProject.LiveProjectItem { ObjectType = 57, Status = status, Keys = k };
        }
        AppRefiner.LiveProject.LiveProjectState Snap(params AppRefiner.LiveProject.LiveProjectItem[] items) =>
            new() { Status = AppRefiner.LiveProject.LiveProjectStatus.Ok, Items = items };
        var m = AppRefiner.LiveProject.AppPackagePathCompleter.MissingPackagesFor(Snap(Pkg(0)), pkgs);
        Check(m.Count == 2 && m[0].Path == "ZZ_P:Sub" && m[1].Path == "ZZ_P:Sub:Sub2", "chain: root present -> Sub, Sub2 in order");
        // Qualify paths follow PSPACKAGEDEFN: "." root, ":" a direct subpackage, deeper the path below the root.
        Check(m.Count == 2 && m[0].Keys[2].Value == ":" && m[1].Keys[2].Value == "Sub", $"chain: qualify paths ({(m.Count == 2 ? m[0].Keys[2].Value + " / " + m[1].Keys[2].Value : "?")})");
        Check(AppRefiner.LiveProject.AppPackagePathCompleter.PackageKeys(pkgs, 0)[2].Value == ".", "chain: root qualify path is '.'");
        Check(AppRefiner.LiveProject.AppPackagePathCompleter.PackageKeys(new[] { "R", "A", "B", "C" }, 3)[2].Value == "A:B", "chain: depth 3 qualify path is the path below the root");
        // Keyed as App Designer has it (Tim's project: package Test, root ZZ_CF, qualify path ":").
        var asAppDesigner = new AppRefiner.LiveProject.LiveProjectItem
        {
            ObjectType = 57, Status = 3,
            Keys = new[] { new AppRefiner.LiveProject.LiveProjectKey(104, "Test"), new AppRefiner.LiveProject.LiveProjectKey(116, "ZZ_CF"), new AppRefiner.LiveProject.LiveProjectKey(117, ":") },
        };
        var cf = AppRefiner.LiveProject.AppPackagePathCompleter.MissingPackagesFor(Snap(asAppDesigner), new[] { "ZZ_CF", "Test" });
        Check(cf.Count == 1 && cf[0].Path == "ZZ_CF", $"chain: a subpackage keyed as App Designer has it (qualify path ':') counts as present ({string.Join(",", cf.Select(x => x.Path))})");
        // The live watcher: an added, unsaved class in ZZ_CF:Test with that subpackage and the root present needs nothing.
        var cls = new AppRefiner.LiveProject.LiveProjectItem
        {
            ObjectType = 58, Status = AppRefiner.LiveProject.LiveProjectItemStatus.AddedUnsaved,
            Keys = new[] { new AppRefiner.LiveProject.LiveProjectKey(104, "ZZ_CF"), new AppRefiner.LiveProject.LiveProjectKey(105, "Test"), new AppRefiner.LiveProject.LiveProjectKey(107, "C") },
        };
        var rootCf = new AppRefiner.LiveProject.LiveProjectItem
        {
            ObjectType = 57, Status = 3,
            Keys = new[] { new AppRefiner.LiveProject.LiveProjectKey(104, "ZZ_CF"), new AppRefiner.LiveProject.LiveProjectKey(116, "ZZ_CF"), new AppRefiner.LiveProject.LiveProjectKey(117, ".") },
        };
        Check(AppRefiner.LiveProject.AppPackagePathCompleter.FindMissingPackages(Snap(cls, rootCf, asAppDesigner)).Count == 0, "chain: watcher finds nothing missing when the packages are keyed as App Designer has them");
        var w = AppRefiner.LiveProject.AppPackagePathCompleter.FindMissingPackages(Snap(cls, rootCf));
        Check(w.Count == 1 && w[0].Path == "ZZ_CF:Test" && w[0].Keys[0].Value == "Test" && w[0].Keys[1].Value == "ZZ_CF" && w[0].Keys[2].Value == ":", "chain: watcher adds ZZ_CF:Test as Test / ZZ_CF / ':'");
        Check(AppRefiner.LiveProject.AppPackagePathCompleter.MissingPackagesFor(Snap(Pkg(0), Pkg(1), Pkg(2)), pkgs).Count == 0, "chain: all present -> none");
        var e = AppRefiner.LiveProject.AppPackagePathCompleter.MissingPackagesFor(Snap(), pkgs);
        Check(e.Count == 3 && e[0].Path == "ZZ_P" && e[2].Path == "ZZ_P:Sub:Sub2", "chain: empty -> three, root first");
        Check(AppRefiner.LiveProject.AppPackagePathCompleter.MissingPackagesFor(Snap(Pkg(0, 1)), pkgs).Count == 2, "chain: removed (status 1) root counts as present");
        var pi = (params (PSCLASSID, string)[] x) => ManagedApplier.ProjectItemForProgram(new ProgramKeys(x));
        var ac = pi((PSCLASSID.APPLICATION_PACKAGE, "ZZ_P"), (PSCLASSID.APPLICATION_PACKAGE1, "Sub"), (PSCLASSID.APPLICATION_CLASS, "C"), (PSCLASSID.METHOD, "OnExecute"));
        Check(ac is { ObjectType: 58 } && ac.Keys.Count == 3 && ac.Keys[2].ClassId == (int)PSCLASSID.APPLICATION_CLASS, "program item: app class 58, METHOD dropped");
        var rf = pi((PSCLASSID.RECORD, "R"), (PSCLASSID.FIELD, "F"), (PSCLASSID.METHOD, "FieldChange"));
        Check(rf is { ObjectType: 8 } && rf.Keys.Count == 3 && rf.Keys[2].Value == "FieldChange", "program item: record field 8");
        var cp = pi((PSCLASSID.COMPONENT, "C"), (PSCLASSID.MARKET, "GBL"), (PSCLASSID.METHOD, "PreBuild"));
        Check(cp is { ObjectType: 46 } && cp.Keys.Count == 3, "program item: component 46");
        var pg = pi((PSCLASSID.PAGE, "P"), (PSCLASSID.METHOD, "Activate"));
        Check(pg is { ObjectType: 44 } && pg.Keys.Count == 2, "program item: page 44");
        Check(pi((PSCLASSID.MENU, "M"), (PSCLASSID.MENUBAR, "B"), (PSCLASSID.MENUITEM, "I"), (PSCLASSID.METHOD, "ItemSelected")) == null, "program item: unmapped kind null");
        return fails;
    }

    static int ApplyTests()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        Check(EditorApplier.LineColumn("ab\ncd", 1) == (0, 0), "LineColumn 1 -> (0,0)");
        Check(EditorApplier.LineColumn("ab\ncd", 4) == (1, 0), "LineColumn 4 -> (1,0)");
        Check(EditorApplier.LineColumn("ab\ncd", 5) == (1, 1), "LineColumn 5 -> (1,1)");
        Check(EditorApplier.LineColumn("ab\ncd", 99) == (1, 1), "LineColumn past end clamps to last char");
        Check(EditorApplier.LineColumn("ab\ncd", 0) == (0, 0), "LineColumn 0 clamps to first char");
        Check(EditorApplier.LineColumn("", 3) == (0, 0), "LineColumn empty text");
        Check(EditorApplier.LineColumn("a\tb\n\nc", 6) == (2, 0), "LineColumn after blank line, tab counts 1");

        // Byte columns (Scintilla positions are UTF-8 bytes); End is inclusive.
        var imp = EditorApplier.CompileErrorRange("import ZZ_ARPC:Missing;\n", new CompileError("m", 8, 22));
        Check(imp == (0, 7, 0, 22), $"range: missing import spans class name {imp}");
        var acc = EditorApplier.CompileErrorRange("x\nn\u00e9 y", new CompileError("m", 4, 4));
        Check(acc == (1, 1, 1, 3), $"range: non-ASCII char is 2 bytes {acc}");
        var after = EditorApplier.CompileErrorRange("x\nn\u00e9 y", new CompileError("m", 6, 6));
        Check(after == (1, 4, 1, 5), $"range: column after non-ASCII in bytes {after}");
        var multi = EditorApplier.CompileErrorRange("ab\ncd", new CompileError("m", 2, 5));
        Check(multi == (0, 1, 1, 2), $"range: across lines {multi}");
        var swapped = EditorApplier.CompileErrorRange("abcd", new CompileError("m", 3, 1));
        Check(swapped == (0, 2, 0, 3), $"range: end before start selects start char {swapped}");

        // Which run's log has the compile error, and what a failure says.
        const string D = "PeopleCode program ZZ:Foo";
        var ok = new ManagedApplier.RunOutcome(true, "", "1 save: OK");
        var compile = new ManagedApplier.RunOutcome(false, "a step didn't return OK", "1 save: ERR: compile: Syntax error. (2,4) [3,5]");
        var other = new ManagedApplier.RunOutcome(false, "the run failed at Eval (Error)", "boom");
        Check(ManagedApplier.Outcome(D, ok, null, false) == null, "outcome: one run ok");
        Check(ManagedApplier.Outcome(D, ok, ok, true) == null, "outcome: two runs ok");
        var c1 = ManagedApplier.Outcome(D, compile, null, false);
        Check(c1 is { Applied: false, Compile: { Start: 3, End: 5 } } && c1.Message == $"{D} doesn't compile: Syntax error. (2,4). It's in the editor to fix.", "outcome: one run compile error");
        var c2 = ManagedApplier.Outcome(D, ok, compile, true);
        Check(c2 is { Applied: false, Compile: { Start: 3 } } && c2.Log!.Contains("1 save: OK") && c2.Log.Contains("ERR: compile"), "outcome: save run compile error, both logs");
        var f1 = ManagedApplier.Outcome(D, compile, null, true);
        Check(f1 is { Applied: false, Compile: null } && !f1.Message.Contains("created"), "outcome: create run failed, compile text in it ignored");
        var f2 = ManagedApplier.Outcome(D, ok, other, true);
        Check(f2 is { Applied: false, Compile: null } && f2.Message.Contains("class was created") && f2.Message.Contains("code wasn't saved"), "outcome: save run failed otherwise: class created, code not saved");
        var exists = new ManagedApplier.RunOutcome(false, "a step didn't return OK", "1 save: ERR: ZZ:Foo already exists");
        var ex1 = ManagedApplier.Outcome(D, exists, null, false);
        Check(ex1 is { Applied: false, Compile: null, ChangedDatabase: false } && ex1.Message.Contains("already exists in the database") && ex1.Message.Contains("get_definition"), "outcome: added program already exists");
        var f3 = ManagedApplier.Outcome(D, other, null, false);
        Check(f3 is { Applied: false, Compile: null } && f3.Message == $"{D} not applied: the run failed at Eval (Error).", "outcome: one run other failure");
        return fails;
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>();
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }

    static int PlanTests()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var db = FakeDb.Create(new()
        {
            ["PSPACKAGEDEFN"] = new()
            {
                R("PACKAGEROOT", "ZZ_HAS", "PACKAGEID", "ZZ_HAS", "QUALIFYPATH", ".", "PACKAGELEVEL", "0"),
                R("PACKAGEROOT", "ZZ_HAS", "PACKAGEID", "Sub", "QUALIFYPATH", ":", "PACKAGELEVEL", "1"),
            },
            ["PSAPPCLASSDEFN"] = new()
            {
                R("PACKAGEROOT", "ZZ_HAS", "QUALIFYPATH", ":", "APPCLASSID", "Foo"),
                R("PACKAGEROOT", "ZZ_HAS", "QUALIFYPATH", ":", "APPCLASSID", "Bar"),
                R("PACKAGEROOT", "ZZ_HAS", "QUALIFYPATH", "Sub", "APPCLASSID", "Only"),
            },
            ["PSPCMPROG"] = new()
            {
                R("OBJECTID1", "104", "OBJECTVALUE1", "ZZ_HAS", "OBJECTID2", "107", "OBJECTVALUE2", "Foo", "OBJECTID3", "12", "OBJECTVALUE3", "OnExecute", "OBJECTID4", "0"),
                R("OBJECTID1", "1", "OBJECTVALUE1", "R", "OBJECTID2", "2", "OBJECTVALUE2", "F", "OBJECTID3", "12", "OBJECTVALUE3", "FieldChange", "OBJECTID4", "0"),
            },
        });
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ManagedPlan Plan(string[] packages, string cls, string? before, string after)
        {
            var pairs = packages.Select((p, i) => (PSCLASSID.APPLICATION_PACKAGE + i, p)).ToList();
            pairs.Add((PSCLASSID.APPLICATION_CLASS, cls));
            pairs.Add((PSCLASSID.METHOD, "OnExecute"));
            string path = "app_packages/" + string.Join("/", packages) + "/" + cls + ".pcode";
            return new PeopleCodeChanges(new ProgramKeys(pairs)).Plan(new ManagedContext(path, before, after, db, p => files.TryGetValue(p, out var t) ? t : null,
                changed.Contains, folder => files.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList()));
        }
        const string Body = "class Foo\nend-class;\n";

        var e1 = Plan(new[] { "ZZ_HAS" }, "Foo", Body, Body + "/* x */\n");
        Check(e1.CanApply && e1.SecondProgram == null && e1.Program!.Contains("UpdateProgram") && e1.PatchMode && e1.SettlesFile &&
              e1.SavesProgram != null && e1.SubmittedText == Body + "/* x */\n" && e1.Name == "ZZ_HAS:Foo", "edit of existing class: one run");
        Check(e1.Operations.Count == 1 && e1.Operations[0].StartsWith("Save the PeopleCode ZZ_HAS:Foo"), "edit: save operation");
        // C1: an added file whose program exists in PSPCMPROG is refused, not saved over it.
        var dup = Plan(new[] { "ZZ_HAS" }, "Foo", null, Body);
        Check(!dup.CanApply && dup.Program == null && dup.Problems.Count == 1 &&
              dup.Problems[0] == "PeopleCode program ZZ_HAS:Foo already exists in the database: get it (get_definition) and edit that instead.", "added file, program exists: refused (" + string.Join("|", dup.Problems) + ")");
        var dupRec = new PeopleCodeChanges(new ProgramKeys(new[] { (PSCLASSID.RECORD, "R"), (PSCLASSID.FIELD, "F"), (PSCLASSID.METHOD, "FieldChange") }))
            .Plan(new ManagedContext("records/R/F.FieldChange.pcode", null, "y", db, _ => null));
        Check(!dupRec.CanApply && dupRec.Problems.Single().Contains("already exists in the database"), "added record program that exists: refused");
        Check(PeopleCodeChanges.ProgramExists(db, new ProgramKeys(new[] { (PSCLASSID.RECORD, "R"), (PSCLASSID.FIELD, "F"), (PSCLASSID.METHOD, "FieldChange") })) &&
              !PeopleCodeChanges.ProgramExists(db, new ProgramKeys(new[] { (PSCLASSID.RECORD, "R"), (PSCLASSID.FIELD, "F") })), "ProgramExists: exact keys, a shorter key doesn't match");

        var n1 = Plan(new[] { "ZZ_NEW" }, "Bar", null, Body);
        Check(n1.CanApply && n1.SettlesFile && n1.Program!.Contains("ApEnsurePackage") && n1.SecondProgram!.Contains("SaveNewDefn") &&
              n1.Operations.Count == 3 && n1.Operations[0] == "Create application package ZZ_NEW" && n1.Operations[2].StartsWith("Save the PeopleCode"), "new class: create then save");
        Check(n1.SecondProgram!.Contains("If &n > 0 Then"), "new class: save refuses an existing program (expectNew)");
        Check(!e1.Program!.Contains("If &n > 0 Then"), "edit: save has no already-exists branch");
        var emptyCls = Plan(new[] { "ZZ_HAS" }, "Bar", null, Body);
        Check(emptyCls.CanApply && emptyCls.SecondProgram == null && emptyCls.Program!.Contains("If &n > 0 Then") && emptyCls.Program.Contains("SaveNewDefn"),
              "added file, class exists empty (no PSPCMPROG): applies, refusing an existing program");
        var long1 = Plan(new[] { "ZZ_NEW" }, new string('X', 40), null, Body);
        Check(long1.Problems.Count > 0 && !long1.CanApply, "new class with too-long name: problem copied");

        var m1 = Plan(new[] { "ZZ_HAS" }, "Foo", Body, "import ZZ_HAS:Missing;\nclass Foo\nend-class;\n");
        Check(m1.Problems.Count == 1 && m1.Problems[0].Contains("ZZ_HAS:Missing") && m1.Waiting.Count == 0, "missing class: problem");

        files["app_packages/ZZ_NEW/Bar.pcode"] = Body;
        changed.Add("app_packages/ZZ_NEW/Bar.pcode");
        var w1 = Plan(new[] { "ZZ_HAS" }, "Foo", Body, "import ZZ_NEW:Bar;\nclass Foo\nend-class;\n");
        Check(w1.Problems.Count == 0 && w1.Waiting.Count == 1 && w1.Waiting[0].SatisfiedBy == "app_packages/ZZ_NEW/Bar.pcode" && !w1.CanApply, "pending new class: waiting");

        var wc1 = Plan(new[] { "ZZ_HAS" }, "Foo", Body, "import ZZ_NEW:*;\nclass Foo\nend-class;\n");
        Check(wc1.Problems.Count == 0 && wc1.Waiting.Count == 1 && wc1.Waiting[0].SatisfiedBy == "app_packages/ZZ_NEW/Bar.pcode", "wildcard of pending package: waiting");
        files.Clear(); changed.Clear();
        var wc2 = Plan(new[] { "ZZ_HAS" }, "Foo", Body, "import ZZ_NEW:*;\nclass Foo\nend-class;\n");
        Check(wc2.Problems.Count == 1 && wc2.Waiting.Count == 0, "wildcard of missing package: problem");
        var wc3 = Plan(new[] { "ZZ_HAS" }, "Foo", Body, "import ZZ_HAS:Sub:*;\nclass Foo\nend-class;\n");
        Check(wc3.Problems.Count == 0 && wc3.Waiting.Count == 0, "wildcard of existing subpackage: fine");

        changed.Add("app_packages/ZZ_HAS/Sub/Only.pcode");
        var del1 = Plan(new[] { "ZZ_HAS" }, "Foo", Body, "import ZZ_HAS:Sub:Only;\nclass Foo\nend-class;\n");
        Check(del1.Problems.Count == 1 && del1.Problems[0].Contains("being deleted") && del1.Waiting.Count == 0, "reference to deleted class file: problem");
        files["app_packages/ZZ_DEL/Z.pcode"] = Body;
        changed.Add("app_packages/ZZ_DEL/Gone.pcode");
        changed.Remove("app_packages/ZZ_DEL/Z.pcode");
        var delw = Plan(new[] { "ZZ_HAS" }, "Foo", Body, "import ZZ_DEL:*;\nclass Foo\nend-class;\n");
        Check(delw.Problems.Count == 1 && delw.Waiting.Count == 0, "wildcard with only unchanged/deleted files: problem");
        files.Remove("app_packages/ZZ_DEL/Z.pcode");
        files["app_packages/ZZ_HAS/Sub/Only.pcode"] = Body;
        string withOnly = "import ZZ_HAS:Sub:Only;\nclass Foo\nend-class;\n";
        var o1 = Plan(new[] { "ZZ_HAS" }, "Foo", withOnly, withOnly + "/* x */\n");
        Check(o1.Problems.Count == 0 && o1.Waiting.Count == 1 && o1.Waiting[0].Message.StartsWith("Apply the change to") &&
              o1.Waiting[0].SatisfiedBy == "app_packages/ZZ_HAS/Sub/Only.pcode", "old reference to a class with a pending change: waiting");
        changed.Clear();
        var o2 = Plan(new[] { "ZZ_HAS" }, "Foo", withOnly, withOnly + "/* x */\n");
        Check(o2.CanApply && o2.Waiting.Count == 0, "existing reference, nothing pending: fine");
        var ownWild = Plan(new[] { "ZZ_NEW" }, "Bar", null, "import ZZ_NEW:*;\nclass Bar\nend-class;\n");
        files["app_packages/ZZ_NEW/Bar.pcode"] = Body; changed.Add("app_packages/ZZ_NEW/Bar.pcode");
        var ownWild2 = Plan(new[] { "ZZ_NEW" }, "Bar", null, "import ZZ_NEW:*;\nclass Bar\nend-class;\n");
        files.Remove("app_packages/ZZ_NEW/Bar.pcode"); changed.Remove("app_packages/ZZ_NEW/Bar.pcode");
        Check(ownWild.Problems.Count == 0 && ownWild.Waiting.Count == 0 && ownWild2.Problems.Count == 0 && ownWild2.Waiting.Count == 0 && ownWild2.CanApply, "own package wildcard: no dependency");
        var self = Plan(new[] { "ZZ_HAS" }, "Foo", Body, "import ZZ_HAS:Foo;\nclass Foo\nend-class;\n");
        Check(self.Problems.Count == 0, "own class skipped");

        var del = new PeopleCodeChanges(new ProgramKeys(new[] { (PSCLASSID.RECORD, "R"), (PSCLASSID.FIELD, "F"), (PSCLASSID.METHOD, "FieldChange") }))
            .Plan(new ManagedContext("records/R/F.FieldChange.pcode", "x", null, db, _ => null));
        Check(del.Problems.Count == 1, "delete refused");
        var recPlan = new PeopleCodeChanges(new ProgramKeys(new[] { (PSCLASSID.RECORD, "R"), (PSCLASSID.FIELD, "F"), (PSCLASSID.METHOD, "FieldChange") }))
            .Plan(new ManagedContext("records/R/F.FieldChange.pcode", "x", "y", db, _ => null));
        Check(recPlan.CanApply && recPlan.SecondProgram == null && recPlan.Program!.Contains("UpdateProgram"), "record program plan");

        // ManagedDefinitions.For needs a CodeAssistSession; check what it uses: Supports and ProgramPaths.Find.
        string temp = Path.Combine(Path.GetTempPath(), "ar-pcc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var paths = new ProgramPaths(temp);
            var rec = paths.Find("records/ZZ_REC/ZZ_FLD.FieldChange.pcode", out bool isRef);
            Check(rec != null && !isRef && PeopleCodeChanges.Supports(rec), "record path: supported");
            var cls = paths.Find("app_packages/ZZ_HAS/Sub/Only.pcode", out _);
            Check(cls != null && PeopleCodeChanges.Supports(cls) && AppClassChanges.Supports(cls), "class path: supported");
            var ae = new ProgramKeys(new[] { (PSCLASSID.AEAPPLICATIONID, "AE1"), (PSCLASSID.AESECTION, "MAIN") });
            Check(!PeopleCodeChanges.Supports(ae), "App Engine PeopleCode: not supported");
        }
        finally { Directory.Delete(temp, true); }
        Check(PeopleCodeChanges.ClassPath("PKG:SUB:Class") == "app_packages/PKG/SUB/Class.pcode", "ClassPath");

        // Open editors: IsOpenIn
        AppRefiner.LiveProject.OpenDefinition Open(params (PSCLASSID Id, string V)[] keys) =>
            new() { Keys = keys.Select(k => new AppRefiner.LiveProject.LiveProjectKey((int)k.Id, k.V)).ToList() };
        var fieldProg = new ProgramKeys(new[] { (PSCLASSID.RECORD, "ZZ_REC"), (PSCLASSID.FIELD, "ZZ_FLD"), (PSCLASSID.METHOD, "FieldChange") });
        Check(OpenEditors.IsOpenIn(fieldProg, new[] { Open((PSCLASSID.RECORD, "ZZ_REC")) }), "open: record open covers its field program");
        Check(!OpenEditors.IsOpenIn(fieldProg, new[] { Open((PSCLASSID.RECORD, "ZZ_OTHER")) }), "open: other record not open");
        Check(OpenEditors.IsOpenIn(fieldProg, new[] { Open((PSCLASSID.RECORD, "zz_rec"), (PSCLASSID.FIELD, "zz_fld"), (PSCLASSID.METHOD, "fieldchange")) }), "open: lowercase exact program");
        Check(!OpenEditors.IsOpenIn(fieldProg, new[] { Open((PSCLASSID.RECORD, "ZZ_REC"), (PSCLASSID.FIELD, "ZZ_OTHER")) }), "open: other field of same record not open");
        var hasFoo = new ProgramKeys(new[] { (PSCLASSID.APPLICATION_PACKAGE, "ZZ_HAS"), (PSCLASSID.APPLICATION_CLASS, "Foo"), (PSCLASSID.METHOD, "OnExecute") });
        Check(OpenEditors.IsOpenIn(hasFoo, new[] { Open((PSCLASSID.APPLICATION_PACKAGE, "ZZ_HAS"), (PSCLASSID.APPLICATION_CLASS, "Foo")) }), "open: class without OnExecute");
        Check(OpenEditors.IsOpenIn(hasFoo, new[] { Open((PSCLASSID.APPLICATION_PACKAGE, "ZZ_HAS"), (PSCLASSID.APPLICATION_CLASS, "Foo"), (PSCLASSID.METHOD, "OnExecute")) }), "open: class with OnExecute");
        Check(OpenEditors.IsOpenIn(hasFoo, new[] { Open((PSCLASSID.APPLICATION_PACKAGE, "ZZ_HAS")) }), "open: package covers class");
        Check(!OpenEditors.IsOpenIn(hasFoo, new[] { Open((PSCLASSID.APPLICATION_PACKAGE, "ZZ_HAS"), (PSCLASSID.APPLICATION_CLASS, "Bar")) }), "open: other class not open");
        var comp = new ProgramKeys(new[] { (PSCLASSID.COMPONENT, "ZZ_C"), (PSCLASSID.MARKET, "GBL"), (PSCLASSID.METHOD, "PreBuild") });
        Check(OpenEditors.IsOpenIn(comp, new[] { Open((PSCLASSID.COMPONENT, "ZZ_C"), (PSCLASSID.MARKET, "GBL")) }), "open: component covers its program");
        Check(!OpenEditors.IsOpenIn(comp, new[] { Open((PSCLASSID.COMPONENT, "ZZ_C"), (PSCLASSID.MARKET, "FRA")) }), "open: other market not open");
        var compFoo = new ProgramKeys(new[] { (PSCLASSID.COMPONENT, "FOO"), (PSCLASSID.MARKET, "GBL"), (PSCLASSID.METHOD, "PreBuild") });
        Check(!OpenEditors.IsOpenIn(compFoo, new[] { Open((PSCLASSID.PAGE, "FOO")) }), "open: page FOO is not component FOO");
        Check(!OpenEditors.IsOpenIn(compFoo, new[] { Open((PSCLASSID.RECORD, "FOO")) }), "open: record FOO is not component FOO");
        Check(OpenEditors.IsOpenIn(compFoo, new[] { Open((PSCLASSID.COMPONENT, "FOO"), (PSCLASSID.MARKET, "GBL")) }), "open: component FOO.GBL matches");
        Check(OpenEditors.IsOpenIn(fieldProg, new[] { Open((PSCLASSID.RECORD, "ZZ_REC"), (PSCLASSID.FIELD, ""), (PSCLASSID.METHOD, "FieldChange")) }), "open: blank middle key is a wildcard");
        Check(!OpenEditors.IsOpenIn(fieldProg, new[] { Open((PSCLASSID.RECORD, ""), (PSCLASSID.FIELD, "")) }), "open: all-blank never matches");
        Check(!OpenEditors.IsOpenIn(comp, new[] { new AppRefiner.LiveProject.OpenDefinition() }), "open: no keys never matches");
        Check(!OpenEditors.IsOpenIn(comp, Array.Empty<AppRefiner.LiveProject.OpenDefinition>()), "open: nothing open");
        return fails;
    }
}
