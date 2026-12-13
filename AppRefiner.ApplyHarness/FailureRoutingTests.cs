using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;

// A failed Apply: what caused it (FailureRouting.Classify), who gets the file (Route), and what that does to the
// tickets and the session ledger (SendBack, HandToDeveloper, Handle).
static class FailureRoutingTests
{
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    public static int Run()
    {
        fails = 0;
        Console.WriteLine("==== FailureRoutingTests");
        Classify();
        Route();
        DescribeCompile();
        OutcomeCauses();
        CanFixMyself();
        WithRoot(SendBackThenHandOver);
        WithRoot(HandOffHoldBecomesDevelopers);
        WithRoot(HandleRoutes);
        WithRoot(HandleLeavesEnvironmentAlone);
        return fails;
    }

    static void WithRoot(Action<string> test)
    {
        string root = Path.Combine(Path.GetTempPath(), "ar-route-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { test(root); }
        catch (Exception ex) { Check(false, $"{test.Method.Name} threw {ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            try
            {
                foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(root, true);
            }
            catch { }
        }
    }

    const string A = "app_packages/ZZ_P/A.pcode";

    static CodeAssistSession Session(string root) => new(root, "ZZ_G", null!);

    static void Write(string root, string path, string text)
    {
        string full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    static Ticket Submit(CodeAssistSession session, string path, TicketOrigin origin = TicketOrigin.Agent) =>
        session.Tickets.Create("s", new[] { (path, ReviewState.HashOf(session.Root, path)) }, origin);

    static ManagedApplyResult Failed(string message = "x not applied") => new(false, message);
    static readonly CompileError Error = new("Expecting ;", 12, 14);

    static void Classify()
    {
        Check(FailureRouting.Classify(Failed() with { SelfCommitted = true, ChangedDatabase = true }, false) == ApplyFailureCause.Partial,
            "classify: SelfCommitted → Partial");
        Check(FailureRouting.Classify(Failed() with { ChangedDatabase = true }, false) == ApplyFailureCause.Partial,
            "classify: ChangedDatabase → Partial");
        Check(FailureRouting.Classify(Failed() with { Cause = ApplyFailureCause.Content }, true) == ApplyFailureCause.Partial,
            "classify: a cycle that changed the database → Partial");
        Check(FailureRouting.Classify(Failed() with { Compile = Error, NoSelection = true }, false) == ApplyFailureCause.Partial,
            "classify: Compile with NoSelection (a stub) → Partial");
        Check(FailureRouting.Classify(Failed() with { Compile = Error }, false) == ApplyFailureCause.Content,
            "classify: Compile → Content");
        Check(FailureRouting.Classify(Failed() with { Compile = Error, ChangedDatabase = true }, false) == ApplyFailureCause.Content,
            "classify: Compile + ChangedDatabase (new class) → Content");
        Check(FailureRouting.Classify(Failed() with { Compile = Error }, true) == ApplyFailureCause.Partial,
            "classify: Compile in a cycle that changed the database → Partial");
        Check(FailureRouting.Classify(Failed() with { Cause = ApplyFailureCause.Content }, false) == ApplyFailureCause.Content,
            "classify: Cause=Content → Content");
        Check(FailureRouting.Classify(Failed(), false) == ApplyFailureCause.Environment && default(ApplyFailureCause) == ApplyFailureCause.Environment,
            "classify: the default → Environment");
    }

    static void Route()
    {
        Check(FailureRouting.Route(ApplyFailureCause.Environment, TicketOrigin.Agent, 0, false) == FailureRoute.None, "route: Environment → None");
        Check(FailureRouting.Route(ApplyFailureCause.Partial, TicketOrigin.Agent, 0, false) == FailureRoute.Developer, "route: Partial (Agent origin, 0 failures) → Developer");
        Check(FailureRouting.Route(ApplyFailureCause.Content, TicketOrigin.Agent, 0, false) == FailureRoute.Agent, "route: Content Agent 0 → Agent");
        Check(FailureRouting.Route(ApplyFailureCause.Content, TicketOrigin.Agent, 1, false) == FailureRoute.Developer, "route: Content Agent 1 → Developer");
        Check(FailureRouting.Route(ApplyFailureCause.Content, TicketOrigin.Import, 0, false) == FailureRoute.Developer, "route: Content Import 0 → Developer");
        Check(FailureRouting.Route(ApplyFailureCause.Content, TicketOrigin.Developer, 0, false) == FailureRoute.Developer, "route: Content Developer 0 → Developer");
        Check(FailureRouting.Route(ApplyFailureCause.Content, TicketOrigin.Agent, 0, true) == FailureRoute.Developer, "route: held, Content Agent 0 → Developer (holds win)");
        Check(FailureRouting.Route(ApplyFailureCause.Environment, TicketOrigin.Agent, 0, true) == FailureRoute.Developer, "route: held comes before every other rule");
    }

    static void DescribeCompile()
    {
        const string text = "class A\n   method M();\nend-class;\n";
        // 1-based offset 12 is the 'm' of "method" on line 2.
        Check(FailureRouting.DescribeCompile(text, new CompileError("Expecting ;", 12, 17), false) == "line 2: Expecting ;\n   method M();",
            "describe compile: line N, the message, then the source line: " + FailureRouting.DescribeCompile(text, new CompileError("Expecting ;", 12, 17), false).Replace("\n", "\\n"));
        Check(FailureRouting.DescribeCompile("class A\r\n   method M();\r\n", new CompileError("Expecting ;", 12, 17), false) == "line 2: Expecting ;\n   method M();",
            "describe compile: CRLF text is read as the save submitted it (LF)");
        Check(FailureRouting.DescribeCompile(text, new CompileError("Expecting ;", 12, 17), true) == "Expecting ;",
            "describe compile: a stub's error (noSelection) is just the message");
        Check(FailureRouting.DescribeCompile(null, new CompileError("Expecting ;", 12, 17), false) == "Expecting ;"
              && FailureRouting.DescribeCompile("", new CompileError("Expecting ;", 12, 17), false) == "Expecting ;",
            "describe compile: no text is just the message");
        Check(FailureRouting.DescribeCompile(text, new CompileError("Unexpected end", 9999, 9999), false).StartsWith("line ", StringComparison.Ordinal),
            "describe compile: an offset past the end doesn't throw");
    }

    // ManagedApplier.Outcome: a run whose steps ran but one didn't return OK is the content's fault; a run that failed
    // at a stage, a commit failure and "already exists" aren't.
    static void OutcomeCauses()
    {
        var stepErr = new ManagedApplier.RunOutcome(false, "a step didn't return OK, so nothing was saved (rolled back)", "step 1 (expect OK): ERR: no such field");
        var stageFail = new ManagedApplier.RunOutcome(false, "the run failed at Execute (Timeout)", "", StepsRan: false);
        var commitFail = new ManagedApplier.RunOutcome(false, "every step returned OK, but the run wasn't committed", "OK", StepsRan: true, CommitFailed: true);
        var ok = new ManagedApplier.RunOutcome(true, "", "OK");
        Check(ManagedApplier.Outcome("Record X", stepErr, null, false)?.Cause == ApplyFailureCause.Content,
            "outcome: a step that didn't return OK → Content");
        Check(ManagedApplier.Outcome("Record X", stageFail, null, false)?.Cause == ApplyFailureCause.Environment,
            "outcome: a run that failed at a stage → Environment");
        Check(ManagedApplier.Outcome("Record X", commitFail, null, false)?.Cause == ApplyFailureCause.Environment,
            "outcome: a commit failure → Environment");
        var exists = new ManagedApplier.RunOutcome(false, "a step didn't return OK, so nothing was saved (rolled back)", "step 1 (expect OK): ERR: X already exists");
        Check(PeopleCodeSave.IsAlreadyExists(exists.Log) && ManagedApplier.Outcome("X", exists, null, false)?.Cause == ApplyFailureCause.Environment,
            "outcome: already exists → Environment");
        var second = ManagedApplier.Outcome("Class X", ok, stepErr, true);
        Check(second is { ChangedDatabase: true } && FailureRouting.Classify(second, false) == ApplyFailureCause.Partial,
            "outcome: the class was created but its save failed → Partial");
        var selfCommitted = ManagedApplier.SelfCommitOutcome(true, "Page X",
            new ManagedApplier.RunOutcome(false, "a step didn't return OK", "step 2 (expect OK): ERR: " + ManagedApplier.SavedMarker + " the label failed."),
            new ManagedApplyResult(false, "Page X not applied") { Cause = ApplyFailureCause.Content });
        Check(selfCommitted.SelfCommitted && FailureRouting.Classify(selfCommitted, false) == ApplyFailureCause.Partial,
            "outcome: a self-committed save that then failed → Partial");
    }

    static ReviewItem Item(string path, Submission submission, bool program, ReviewStatus status = ReviewStatus.Pending) =>
        new(new ChangedFile(path, FileChange.Modified), ReviewCategory.Code)
        {
            Program = program ? new ProgramKeys(new[] { (PSCLASSID.PAGE, "ZZ_PG"), (PSCLASSID.METHOD, "Activate") }) : null,
            Submission = submission,
            Status = status,
        };

    static void CanFixMyself()
    {
        Check(FailureRouting.CanFixMyself(Item(A, Submission.Returned, true)) && FailureRouting.CanFixMyself(Item("records/X/record.yaml", Submission.Returned, false)),
            "fix it myself: any Returned item");
        Check(FailureRouting.CanFixMyself(Item(A, Submission.Held, true)), "fix it myself: a Held program not in the editor yet");
        Check(!FailureRouting.CanFixMyself(Item(A, Submission.Held, true, ReviewStatus.Applied)), "fix it myself: not a Held program already in the editor");
        Check(!FailureRouting.CanFixMyself(Item("records/X/record.yaml", Submission.Held, false)), "fix it myself: not a Held definition (nothing to put in an editor)");
        Check(!FailureRouting.CanFixMyself(Item(A, Submission.Submitted, true)) && !FailureRouting.CanFixMyself(Item(A, Submission.NotSubmitted, true))
              && !FailureRouting.CanFixMyself(Item(A, Submission.ChangedSinceSubmit, true)),
            "fix it myself: not a Submitted or agent-working item");
    }

    static void SendBackThenHandOver(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        var ticket = Submit(session, A);
        int ledgerChanges = 0;
        session.Ledger.Changed += () => ledgerChanges++;

        FailureRouting.SendBack(session, A, "line 1: Expecting ;\none");
        var latest = session.Tickets.LatestFor(A);
        Check(SubmissionGate.Evaluate(session, A) == Submission.Returned && session.Ledger.FailureCount(A) == 1
              && latest?.File.Outcome == TicketOutcome.Returned && latest?.File.Detail == "line 1: Expecting ;\none",
            "send back: Evaluate is Returned, FailureCount 1, the entry's detail is the exact error");
        Check(session.Tickets.TakeReturnedFor(ticket.Id).Count == 1, "send back: the agent gets the returned file");
        Check(session.TakeNotices().Count == 0, "send back: no notice (the ticket carries it)");

        FailureRouting.HandToDeveloper(session, A, "still doesn't compile", null);
        var hold = session.Ledger.HoldFor(A);
        var notices = session.TakeNotices();
        Check(SubmissionGate.Evaluate(session, A) == Submission.Held && session.Ledger.FailureCount(A) == 2
              && hold is { HandedOffByAgent: false, Reason: "still doesn't compile", AgentText: null },
            "hand over: Evaluate is Held, FailureCount 2, a developer hold with the reason");
        Check(notices.Count == 1 && notices[0].Path == A
              && notices[0].Why == "the developer is fixing this in App Designer after it failed to apply: don't edit it; you'll get their fix when they save",
            "hand over: the agent is told with a notice");
        Check(ledgerChanges >= 2, "send back and hand over raise Ledger.Changed (review restamps)");

        // Held whatever the agent does to the file next.
        Write(root, A, "edited by the agent anyway");
        Check(SubmissionGate.Evaluate(session, A) == Submission.Held, "hand over: still Held after the file changes");
    }

    // Carried from the Task 4 review: an agent hand-off hold whose Apply fails becomes the developer's hold.
    static void HandOffHoldBecomesDevelopers(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        Submit(session, A);
        var since = DateTime.UtcNow.AddMinutes(-5);
        session.Ledger.SetHold(A, new SessionLedger.Hold("needs a record I can't create", "please add the field, then save", since, HandedOffByAgent: true));
        Check(SubmissionGate.Evaluate(session, A) == Submission.Held, "hand-off hold: Held while the file is what was handed off");

        var decision = FailureRouting.Handle(session, A, Failed("A doesn't compile") with { Compile = new CompileError("Expecting ;", 1, 1), SubmittedText = "one" }, false);
        var hold = session.Ledger.HoldFor(A);
        Check(decision.Route == FailureRoute.Developer, "hand-off hold → failed Apply → Developer (held wins over the first-failure return)");
        Check(SubmissionGate.Evaluate(session, A) == Submission.Held && hold is { HandedOffByAgent: false },
            "hand-off hold → failed Apply → Evaluate is Held and the hold has HandedOffByAgent == false");
        Check(hold?.AgentText == "please add the field, then save" && hold?.Reason == "needs a record I can't create",
            "the developer's hold keeps the agent's text and reason");
        Check(session.Tickets.LatestFor(A)?.File.Outcome == null, "it is never Returned: the ticket entry stays open");
        Write(root, A, "the agent edits it after all");
        Check(SubmissionGate.Evaluate(session, A) == Submission.Held, "and never goes back to \"Agent working\": Held after an edit too");
    }

    static void HandleRoutes(string root)
    {
        var session = Session(root);
        Write(root, A, "class A\n   method M()\nend-class;\n");
        Submit(session, A);
        var compile = Failed("A doesn't compile") with { Compile = new CompileError("Expecting ;", 12, 17), SubmittedText = "class A\n   method M()\nend-class;\n" };

        var first = FailureRouting.Handle(session, A, compile, false);
        Check(first.Route == FailureRoute.Agent && first.Cause == ApplyFailureCause.Content && first.Error == "line 2: Expecting ;\n   method M()",
            "first content failure of an agent's file → Agent, with the compiler's line and text");
        Check(SubmissionGate.Evaluate(session, A) == Submission.Returned && session.Tickets.LatestFor(A)?.File.Detail == first.Error
              && session.Ledger.HoldFor(A) == null,
            "first failure: Returned with that error, nothing held");

        // The agent fixes it (so it thinks) and submits again.
        Write(root, A, "class A\n   method M();\nend-class\n");
        Submit(session, A);
        var second = FailureRouting.Handle(session, A, compile with { SubmittedText = "class A\n   method M();\nend-class\n" }, false);
        Check(second.Route == FailureRoute.Developer && session.Ledger.FailureCount(A) == 2
              && SubmissionGate.Evaluate(session, A) == Submission.Held && session.Ledger.HoldFor(A)?.Reason == second.Error,
            "second failure → Developer: held, with the error as the reason");

        // A file that came by zip import goes straight to the developer.
        const string B = "app_packages/ZZ_P/B.pcode";
        Write(root, B, "two");
        Submit(session, B, TicketOrigin.Import);
        var imported = FailureRouting.Handle(session, B, Failed("B not applied: a step didn't return OK.") with { Cause = ApplyFailureCause.Content }, false);
        Check(imported.Route == FailureRoute.Developer && imported.Error == "B not applied: a step didn't return OK."
              && session.Ledger.HoldFor(B) is { HandedOffByAgent: false } && session.Tickets.LatestFor(B)?.File.Outcome == null,
            "an imported file's content failure → Developer, not sent back");

        // Something already changed in the database: the developer's, first failure or not.
        const string C = "app_packages/ZZ_P/C.pcode";
        Write(root, C, "three");
        Submit(session, C);
        var partial = FailureRouting.Handle(session, C, Failed("C not applied") with { ChangedDatabase = true }, false);
        Check(partial.Route == FailureRoute.Developer && partial.Cause == ApplyFailureCause.Partial && session.Ledger.FailureCount(C) == 1,
            "a partial failure → Developer on the first failure");
    }

    static void HandleLeavesEnvironmentAlone(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        Submit(session, A);
        var none = FailureRouting.Handle(session, A, Failed("No database connection. Connect, then apply again."), false);
        Check(none.Route == FailureRoute.None && session.Ledger.FailureCount(A) == 0 && session.Ledger.HoldFor(A) == null
              && SubmissionGate.Evaluate(session, A) == Submission.Submitted && session.TakeNotices().Count == 0,
            "an environment failure isn't counted, held or sent back");

        // A held file's environment failure (a gate refusal, no database) changes nothing either: the hold stays as it was.
        var handOff = new SessionLedger.Hold("r", "t", DateTime.UtcNow, HandedOffByAgent: true);
        session.Ledger.SetHold(A, handOff);
        var held = FailureRouting.Handle(session, A, Failed("No database connection. Connect, then apply again."), false);
        Check(held.Route == FailureRoute.None && session.Ledger.FailureCount(A) == 0 && session.Ledger.HoldFor(A) == handOff,
            "an environment failure of a held file leaves the hold as it is (a hand-off stays the agent's hand-off)");
    }
}
