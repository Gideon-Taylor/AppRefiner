using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;

// Review applies only files the agent submitted: an open ticket whose hash matches the file (or a developer hold).
static class SubmitGateTests
{
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    public static int Run()
    {
        fails = 0;
        Console.WriteLine("==== SubmitGateTests");
        WithRoot(NoTicket);
        WithRoot(SubmittedSameContent);
        WithRoot(SameBytesRewritten);
        WithRoot(EditedAfterSubmit);
        WithRoot(TicketWithoutHash);
        WithRoot(DeletedFileSubmitted);
        WithRoot(Returned);
        WithRoot(Held);
        WithRoot(OldLedgerHoldWithoutHash);
        WithRoot(BusyFile);
        WithRoot(RefusedAtApply);
        WithRoot(RestampStamps);
        WithRoot(RestampWaitsOnUnsubmitted);
        WithRoot(CycleWithUnsubmittedMemberWaits);
        WithRoot(ContentSiblingMustBeSubmitted);
        WithRoot(StampsFollowTheirItem);
        CanApplyRequiresSubmission();
        StatusTexts();
        WillFollowExcludesUnsubmitted();
        return fails;
    }

    static void WithRoot(Action<string> test)
    {
        string root = Path.Combine(Path.GetTempPath(), "ar-gate-" + Guid.NewGuid().ToString("N"));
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
    const string B = "app_packages/ZZ_P/B.pcode";
    const string C = "app_packages/ZZ_P/C.pcode";

    static CodeAssistSession Session(string root) => new(root, "ZZ_G", null!);

    static void Write(string root, string path, string text)
    {
        string full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    static Ticket Submit(CodeAssistSession session, params string[] paths) =>
        session.Tickets.Create("s", paths.Select(p => (p, ReviewState.HashOf(session.Root, p))).ToList());

    static SessionLedger.Hold SampleHold() => new("compile error", "please fix", DateTime.UtcNow, false);

    static void NoTicket(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        Check(SubmissionGate.Evaluate(session, A) == Submission.NotSubmitted, "no ticket → NotSubmitted");
    }

    static void SubmittedSameContent(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        Submit(session, A);
        Check(SubmissionGate.Evaluate(session, A) == Submission.Submitted, "submitted, same content → Submitted");
        Check(SubmissionGate.Evaluate(session, A.Replace('/', '\\').ToUpperInvariant()) == Submission.Submitted, "submitted: the path is compared ignoring case and slashes");
    }

    static void SameBytesRewritten(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        Submit(session, A);
        Write(root, A, "one");
        Check(SubmissionGate.Evaluate(session, A) == Submission.Submitted, "same bytes rewritten stay submitted");
    }

    static void EditedAfterSubmit(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        Submit(session, A);
        Write(root, A, "two");
        Check(SubmissionGate.Evaluate(session, A) == Submission.ChangedSinceSubmit, "edited after submit → ChangedSinceSubmit");
        Check(session.Tickets.OpenFor(A) != null, "edited after submit: the ticket stays open");
        Submit(session, A);
        Check(SubmissionGate.Evaluate(session, A) == Submission.Submitted, "submitted again → Submitted");
    }

    static void TicketWithoutHash(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        var ticket = Submit(session, A);
        ticket.Files[0].Sha256 = null; // a ticket from before hashes were recorded
        Check(SubmissionGate.Evaluate(session, A) == Submission.ChangedSinceSubmit, "open ticket without a hash → ChangedSinceSubmit");
    }

    static void DeletedFileSubmitted(string root)
    {
        var session = Session(root);
        Submit(session, A); // never written: the agent deleted it, and submitted the delete
        Check(SubmissionGate.Evaluate(session, A) == Submission.Submitted, "submitted delete (file gone) → Submitted");
        Write(root, A, "back");
        Check(SubmissionGate.Evaluate(session, A) == Submission.ChangedSinceSubmit, "submitted delete, file written again → ChangedSinceSubmit");
    }

    static void Returned(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        Submit(session, A);
        session.Tickets.Settle(A, TicketOutcome.Returned, "doesn't compile");
        bool untouched = SubmissionGate.Evaluate(session, A) == Submission.Returned;
        Write(root, A, "two");
        bool touched = SubmissionGate.Evaluate(session, A) == Submission.NotSubmitted;
        Check(untouched && touched, $"returned, untouched → Returned; touched → NotSubmitted ({untouched}, {touched})");
        string? touchedRefusal = SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A");
        Check(touchedRefusal == "ZZ_P:A: the agent changed it after submitting it; it can be applied once the agent submits it again",
            $"returned, touched: refused as changed after submitting (it was submitted once) ({touchedRefusal})");
        Write(root, B, "one");
        Submit(session, B);
        session.Tickets.Settle(B, TicketOutcome.Accepted, "saved");
        Check(SubmissionGate.Evaluate(session, B) == Submission.NotSubmitted, "accepted (settled) ticket, file a change again → NotSubmitted");
        Write(root, C, "one");
        var old = Submit(session, C);
        old.Files[0].Sha256 = null; // from before hashes were recorded
        session.Tickets.Settle(C, TicketOutcome.Accepted, "saved");
        string? noHash = SubmissionGate.RefuseUnlessSubmitted(session, C, "ZZ_P:C");
        Check(noHash == "ZZ_P:C can't be applied yet: the agent hasn't submitted it.", $"latest ticket entry without a hash: refused as never submitted ({noHash})");
    }

    static void Held(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        session.Ledger.SetHold(A, SampleHold());
        Check(SubmissionGate.Evaluate(session, A) == Submission.Held, "held → Held, even with no ticket");
        Check(session.Ledger.HoldFor(A)?.Sha256 == ReviewState.HashOf(root, A), "a hold is created with the file's content hash");
        var a = new ReviewItem(new ChangedFile(A, FileChange.Modified), ReviewCategory.Code) { Readiness = Readiness.Ready, Status = ReviewStatus.Pending };
        var items = new List<ReviewItem> { a };
        ReviewPlanner.Restamp(session, items);
        Check(a.CanApply && SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A", a.Reviewed) == null,
            "held, unchanged: a single Apply is allowed");
        Check(ReviewNaming.ApplyAllReady(items).Count == 0, "held, unchanged: not in Apply All Ready");

        // The agent edits the held file (its submit_changes is refused for it, so no ticket can vouch for the edit).
        Write(root, A, "two");
        Check(SubmissionGate.Evaluate(session, A) == Submission.NotSubmitted, $"held, then edited: not Held ({SubmissionGate.Evaluate(session, A)})");
        ReviewPlanner.Restamp(session, items);
        Check(!a.CanApply && a.Hold != null && a.HoldChanged && a.StatusText == "Agent working…" && SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A", a.Reviewed) != null,
            "held, then edited: not appliable, refused at Apply, the hold still stamped on it");
        Write(root, A, "one");
        Check(SubmissionGate.Evaluate(session, A) == Submission.Held, "held, back to the held content: Held again");

        // With a ticket: an edit drops it to what the ticket says.
        Submit(session, A);
        Write(root, A, "two");
        Check(SubmissionGate.Evaluate(session, A) == Submission.ChangedSinceSubmit, "held and submitted, then edited: what the ticket says (ChangedSinceSubmit)");
        // The developer acts: takes it as it is now (Fix It Myself), or treats it as submitted.
        FailureRouting.TakeAsItIs(session, A, null);
        Check(SubmissionGate.Evaluate(session, A) == Submission.Held && session.Ledger.HoldFor(A)?.Sha256 == ReviewState.HashOf(root, A),
            "held, edited, taken as it is now: Held again, with the new hash");
        Write(root, A, "three");
        SubmissionGate.TreatAsSubmitted(session.Tickets, root, new[] { A }, TicketOrigin.Developer, "mine");
        Check(SubmissionGate.Evaluate(session, A) == Submission.Held, "held, edited, treated as submitted: appliable (Held: the hold stands)");
        session.Ledger.ReleaseHold(A);
        Check(SubmissionGate.Evaluate(session, A) == Submission.Submitted, "hold released: back to what the ticket says");
    }

    // A session.json from before holds kept a hash: the hold counts as matching the file as it is when the ledger loads.
    static void OldLedgerHoldWithoutHash(string root)
    {
        Write(root, A, "one");
        string file = AppRefiner.ProjectSync.SyncPaths.Absolute(root, SessionLedger.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """
            {
              "StartCommit": "abc",
              "Holds": {
                "app_packages/ZZ_P/A.pcode": { "Reason": "compile error", "AgentText": null, "SinceUtc": "2026-12-01T10:00:00Z", "HandedOffByAgent": false }
              }
            }
            """);
        var session = Session(root);
        var hold = session.Ledger.HoldFor(A);
        Check(hold is { Reason: "compile error", HandedOffByAgent: false } && hold.Sha256 == ReviewState.HashOf(root, A),
            $"old ledger: a hold without a hash is stamped with the file as it is at load ({hold?.Sha256})");
        Check(SubmissionGate.Evaluate(session, A) == Submission.Held, "old ledger: Held at load");
        Check(File.ReadAllText(file).Contains(hold!.Sha256!), "old ledger: the stamped hash is saved (a second load doesn't stamp again)");
        Write(root, A, "two");
        Check(SubmissionGate.Evaluate(new CodeAssistSession(root, "ZZ_G", null!), A) == Submission.NotSubmitted, "old ledger: edited after that load, not Held (on a later load either)");
    }

    static void BusyFile(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        Submit(session, A);
        Submission result;
        string? refusal;
        using (new FileStream(Path.Combine(root, A.Replace('/', Path.DirectorySeparatorChar)), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            result = SubmissionGate.Evaluate(session, A);
            refusal = SubmissionGate.RefuseUnlessSubmitted(session, A);
        }
        Check(result == Submission.NotSubmitted, "busy file is not submitted");
        Check(refusal == A + " can't be applied yet: the agent is still writing it.", $"busy file is refused at Apply, saying the agent is writing it ({refusal})");
        Check(SubmissionGate.Evaluate(session, A) == Submission.Submitted, "busy file: Submitted again once the writer is done");
    }

    static void RefusedAtApply(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        string? never = SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A");
        Check(never == "ZZ_P:A can't be applied yet: the agent hasn't submitted it.", $"never submitted is refused at Apply, saying so ({never})");
        Submit(session, A);
        Check(SubmissionGate.RefuseUnlessSubmitted(session, A) == null, "submitted is not refused at Apply");
        Write(root, A, "two");
        string? refusal = SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A");
        Check(refusal == "ZZ_P:A: the agent changed it after submitting it; it can be applied once the agent submits it again",
            $"edited after submit is refused at Apply ({refusal})");
        Check(SubmissionGate.RefuseUnlessSubmitted(session, A) == A + ": the agent changed it after submitting it; it can be applied once the agent submits it again",
            "refusal names the path when there's no display name");
        session.Ledger.SetHold(A, SampleHold());
        Check(SubmissionGate.RefuseUnlessSubmitted(session, A) == null, "held (the developer is fixing it) is not refused at Apply");
        Write(root, A, "three");
        Check(SubmissionGate.RefuseUnlessSubmitted(session, A) != null, "held, but edited since the developer took it: refused at Apply");
    }

    static ReviewItem Item(string name, params string[] waitsOn)
    {
        var keys = new ProgramKeys(new[] { (PSCLASSID.APPLICATION_PACKAGE, "ZZ_P"), (PSCLASSID.APPLICATION_CLASS, name), (PSCLASSID.METHOD, "OnExecute") });
        var plan = new ManagedPlan(new PeopleCodeChanges(keys), "ZZ_P:" + name, ManagedAction.Update) { Program = "x" };
        foreach (string w in waitsOn) plan.Waiting.Add(new ManagedDependency("application class", "ZZ_P:" + w, $"Apply ZZ_P:{w} first.", P(w)));
        return new ReviewItem(new ChangedFile(P(name), FileChange.Modified), ReviewCategory.Code)
        {
            Managed = plan, Readiness = waitsOn.Length > 0 ? Readiness.Waiting : Readiness.Ready, Status = ReviewStatus.Pending,
        };
    }

    static string P(string name) => $"app_packages/ZZ_P/{name}.pcode";

    static void CanApplyRequiresSubmission()
    {
        ReviewItem Make(Submission s) => new(new ChangedFile(A, FileChange.Modified), ReviewCategory.Code)
            { Readiness = Readiness.Ready, Status = ReviewStatus.Pending, Submission = s };
        Check(new ReviewItem(new ChangedFile(A, FileChange.Modified), ReviewCategory.Code).Submission == Submission.NotSubmitted, "a new item is NotSubmitted");
        Check(!Make(Submission.NotSubmitted).CanApply && Make(Submission.Submitted).CanApply && Make(Submission.Held).CanApply,
            "CanApply requires submission");
        Check(!Make(Submission.ChangedSinceSubmit).CanApply && !Make(Submission.Returned).CanApply, "CanApply: not when changed since submit, or sent back");
    }

    static void StatusTexts()
    {
        ReviewItem Make(Submission s, ReviewStatus status = ReviewStatus.Pending) => new(new ChangedFile(A, FileChange.Modified), ReviewCategory.Code)
            { Readiness = Readiness.Ready, Status = status, Submission = s };
        Check(Make(Submission.NotSubmitted).StatusText == "Agent working…" && Make(Submission.ChangedSinceSubmit).StatusText == "Agent working…",
            "status: Agent working… for NotSubmitted and ChangedSinceSubmit");
        var noted = Make(Submission.NotSubmitted);
        noted.ProgressNote = ("fixing the loop", DateTime.UtcNow);
        Check(noted.StatusText == "Agent working: fixing the loop", $"status: the progress note ({noted.StatusText})");
        noted.ProgressNote = (new string('x', 60), DateTime.UtcNow);
        Check(noted.StatusText == "Agent working: " + new string('x', 39) + "…", $"status: a long progress note is cut to 40 characters ({noted.StatusText})");
        noted.ProgressNote = (new string('x', 40), DateTime.UtcNow);
        Check(noted.StatusText == "Agent working: " + new string('x', 40), "status: a 40 character note isn't cut");
        Check(Make(Submission.Returned).StatusText == "Sent back", "status: Sent back for Returned");
        Check(Make(Submission.Held).StatusText == "You're fixing this", "status: You're fixing this for Held");
        Check(Make(Submission.Submitted).StatusText == "Ready", "status: today's text when submitted");
        var submittedNoted = Make(Submission.Submitted);
        submittedNoted.ProgressNote = ("old note", DateTime.UtcNow);
        Check(submittedNoted.StatusText == "Ready", "status: a submitted file doesn't show a progress note");
        Check(Make(Submission.NotSubmitted, ReviewStatus.Applied).StatusText == "In editor, unsaved" && Make(Submission.Returned, ReviewStatus.Done).StatusText == "Done" &&
              Make(Submission.Held, ReviewStatus.Applied).StatusText == "In editor, unsaved",
            "status: In editor and Done keep their text whatever the submission state");
    }

    static void WillFollowExcludesUnsubmitted()
    {
        var a = Item("A");
        var b = Item("B", "A");
        a.Submission = Submission.Submitted;
        var items = new List<ReviewItem> { a, b };
        var scope = new HashSet<string>(new[] { a.Path, b.Path }, StringComparer.OrdinalIgnoreCase);
        bool without = !ApplyOrder.WillFollow(items, scope).Contains(b);
        b.Submission = Submission.Submitted;
        bool with = ApplyOrder.WillFollow(items, scope).Contains(b);
        Check(without && with, $"WillFollow excludes unsubmitted ({without}, {with})");
        b.Submission = Submission.Held;
        Check(!ApplyOrder.WillFollow(items, scope).Contains(b), "WillFollow leaves out a held file (the developer applies it on its own)");
        // A held change that is Ready and selected still goes, and what waits on it follows.
        b.Submission = Submission.Submitted;
        a.Submission = Submission.Held;
        Check(ApplyOrder.NextRound(items, scope, new HashSet<string>()).Contains(a) && ApplyOrder.WillFollow(items, scope).Contains(b),
            "a held change the developer selected is applied, and a submitted change waiting on it follows");
        // Apply All Ready leaves the held change out, and so what waits on it.
        var allScope = ApplyOrder.ApplyAllScope(items);
        Check(!allScope.Contains(a.Path) && ApplyOrder.WillFollow(items, allScope).Count == 0 && ReviewNaming.ApplyAllReady(items).Count == 0,
            "Apply All Ready: a held change is out of scope, and nothing follows it");
        a.Submission = Submission.Submitted;
        allScope = ApplyOrder.ApplyAllScope(items);
        Check(allScope.Contains(a.Path) && ApplyOrder.WillFollow(items, allScope).Contains(b) && ReviewNaming.ApplyAllReady(items).SequenceEqual(new[] { a }),
            "Apply All Ready: submitted changes are in scope, and what waits on them follows");

        // B is submitted, but what it waits on isn't: A doesn't go, so B doesn't follow.
        a.Submission = Submission.NotSubmitted;
        b.Submission = Submission.Submitted;
        Check(ApplyOrder.WillFollow(items, scope).Count == 0 && ApplyOrder.NextRound(items, scope, new HashSet<string>()).Count == 0,
            "nothing follows (or goes) when what it waits on isn't submitted");
    }

    static void RestampStamps(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        Write(root, B, "one");
        var a = Item("A");
        var b = Item("B");
        var items = new List<ReviewItem> { a, b };
        Check(!ReviewPlanner.Restamp(session, items) && a.Submission == Submission.NotSubmitted, "restamp: nothing submitted, nothing changed");

        Submit(session, A);
        Check(ReviewPlanner.Restamp(session, items) && a.Submission == Submission.Submitted && a.CanApply && !b.CanApply, "restamp: a submitted file becomes appliable");
        Check(!ReviewPlanner.Restamp(session, items), "restamp: false when nothing changed since");

        session.Ledger.SetProgress(new[] { B }, "writing the method");
        Check(ReviewPlanner.Restamp(session, items) && b.ProgressNote?.Note == "writing the method" && b.StatusText == "Agent working: writing the method",
            "restamp: the progress note");

        Write(root, A, "two");
        Check(ReviewPlanner.Restamp(session, items) && a.Submission == Submission.ChangedSinceSubmit && !a.CanApply, "restamp: edited after submit stops being appliable");

        Write(root, A, "one");
        ReviewPlanner.Restamp(session, items);
        session.Tickets.Settle(A, TicketOutcome.Returned, "doesn't compile: line 3");
        Check(ReviewPlanner.Restamp(session, items) && a.Submission == Submission.Returned && a.ReturnedDetail == "doesn't compile: line 3" && !a.CanApply,
            "restamp: sent back, with why");

        // The file moved under the item (one, two, one): its plan is stale until review plans it again (BF-4), as it does here.
        Check(a.PlanStale, "restamp: an item whose file moved has a stale plan");
        a.PlanStale = false;
        session.Ledger.SetHold(A, SampleHold());
        Check(ReviewPlanner.Restamp(session, items) && a.Submission == Submission.Held && a.Hold?.Reason == "compile error" && a.CanApply,
            "restamp: a held file, with its hold");
        session.Ledger.ReleaseHold(A);
        Check(ReviewPlanner.Restamp(session, items) && a.Hold == null && a.Submission == Submission.Returned, "restamp: hold released");

        Submit(session, A);
        Check(ReviewPlanner.Restamp(session, items) && a.Submission == Submission.Submitted && a.ReturnedDetail == null, "restamp: submitted again, no returned detail");
    }

    static void RestampWaitsOnUnsubmitted(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        Write(root, B, "one");
        var a = Item("A");
        var b = Item("B", "A", "C"); // C isn't among the changes
        var items = new List<ReviewItem> { a, b };
        Submit(session, B);
        ReviewPlanner.Restamp(session, items);
        Check(b.WaitsOnUnsubmitted == a.Path && a.WaitsOnUnsubmitted == null, $"waits on an unsubmitted file: its path ({b.WaitsOnUnsubmitted})");
        Submit(session, A);
        Check(ReviewPlanner.Restamp(session, items) && b.WaitsOnUnsubmitted == null, "waits on an unsubmitted file: cleared once it's submitted");
    }

    // A new view's record.yaml saves its view.sql too (ManagedPlan.ContentFiles): both must be submitted.
    static void ContentSiblingMustBeSubmitted(string root)
    {
        const string Rec = "records/ZZ_VW/record.yaml", Sql = "records/ZZ_VW/view.sql", Other = "records/ZZ_VW/other.sql";
        var session = Session(root);
        Write(root, Rec, "record: ZZ_VW\ntype: view\n");
        Write(root, Sql, "SELECT OPRID FROM PSOPRDEFN");
        var plan = new ManagedPlan(new RecordDefinitionChanges(), "ZZ_VW", ManagedAction.Create) { Program = "x" };
        plan.ContentFiles.Add(Sql);
        plan.ContentFiles.Add(Other); // not a change: what was synced, nothing to submit
        var rec = new ReviewItem(new ChangedFile(Rec, FileChange.Added), ReviewCategory.Definition) { Managed = plan, Readiness = Readiness.Ready, Status = ReviewStatus.Pending };
        var sql = new ReviewItem(new ChangedFile(Sql, FileChange.Added), ReviewCategory.Code) { Readiness = Readiness.Ready, Status = ReviewStatus.Pending };
        var items = new List<ReviewItem> { rec, sql };
        var changed = new HashSet<string>(new[] { Rec, Sql }, StringComparer.OrdinalIgnoreCase);
        var scope = new HashSet<string>(new[] { Rec, Sql }, StringComparer.OrdinalIgnoreCase);

        Submit(session, Rec);
        ReviewPlanner.Restamp(session, items);
        Check(rec.Submission == Submission.Submitted && !rec.CanApply && rec.WaitsOnUnsubmitted == Sql && rec.StatusText == "Waiting",
            $"record.yaml submitted, view.sql not: not appliable, waits on view.sql ({rec.WaitsOnUnsubmitted}, {rec.StatusText})");
        Check(rec.Details().Contains("the agent is still working on " + Sql), "record.yaml submitted, view.sql not: the details say what it waits on");
        Check(ApplyOrder.NextRound(items, scope, new HashSet<string>()).Count == 0, "record.yaml submitted, view.sql not: not in the next round");
        string? refusal = SubmissionGate.RefuseUnlessContentSubmitted(session, "Record ZZ_VW", plan.ContentFiles, changed.Contains);
        Check(refusal == "Record ZZ_VW can't be applied yet: it saves " + Sql + ", which the agent hasn't submitted (or changed after submitting).",
            $"record.yaml submitted, view.sql not: refused at Apply ({refusal})");
        Check(SubmissionGate.RefuseUnlessSubmitted(session, Rec) == null, "record.yaml submitted, view.sql not: record.yaml alone would have passed");

        Submit(session, Sql);
        Check(ReviewPlanner.Restamp(session, items) && rec.CanApply && rec.WaitsOnUnsubmitted == null && rec.StatusText == "Ready",
            "record.yaml and view.sql submitted: appliable");
        Check(SubmissionGate.RefuseUnlessContentSubmitted(session, "Record ZZ_VW", plan.ContentFiles, changed.Contains) == null, "record.yaml and view.sql submitted: allowed at Apply");
        Check(ApplyOrder.NextRound(items, scope, new HashSet<string>()).Contains(rec), "record.yaml and view.sql submitted: in the next round");

        Write(root, Sql, "SELECT OPRID FROM PSOPRDEFN WHERE 1 = 0");
        Check(ReviewPlanner.Restamp(session, items) && !rec.CanApply && rec.WaitsOnUnsubmitted == Sql, "view.sql edited after submit: record.yaml stops being appliable");
        Check(SubmissionGate.RefuseUnlessContentSubmitted(session, "Record ZZ_VW", plan.ContentFiles, changed.Contains) != null, "view.sql edited after submit: refused at Apply");

        // Review and By hand aren't applied: waiting on a sibling doesn't hide what they are.
        rec.Readiness = Readiness.Manual;
        bool byHand = rec.StatusText == "By hand";
        rec.Readiness = Readiness.Review;
        bool review = rec.StatusText == "Review";
        rec.Readiness = Readiness.ReadyWithWarnings;
        Check(byHand && review && rec.StatusText == "Waiting", "unsubmitted sibling: By hand and Review keep their text; Ready with warnings reads Waiting");
        rec.Readiness = Readiness.Ready;

        // view.sql moved under record.yaml's plan: stale until review plans it again (BF-4), as it does here.
        Check(rec.PlanStale, "view.sql edited after submit: record.yaml's plan is stale");
        rec.PlanStale = false;
        session.Ledger.SetHold(Sql, SampleHold());
        Check(ReviewPlanner.Restamp(session, items) && rec.CanApply && SubmissionGate.RefuseUnlessContentSubmitted(session, "Record ZZ_VW", plan.ContentFiles, changed.Contains) == null,
            "view.sql held by the developer: record.yaml appliable");
    }

    // Review's Reject removes an item from the list while stamps are being read off the UI thread: each stamp goes to its own item.
    static void StampsFollowTheirItem(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        Write(root, B, "one");
        var a = Item("A");
        var b = Item("B");
        var items = new List<ReviewItem> { a, b };
        Submit(session, B);
        session.Ledger.SetProgress(new[] { A }, "a's note");
        var stamps = ReviewPlanner.ReadStamps(session, items.ToList());
        items.Remove(a); // rejected meanwhile
        bool changed = ReviewPlanner.ApplyStamps(items, stamps);
        Check(changed && b.Submission == Submission.Submitted && b.ProgressNote == null && a.Submission == Submission.NotSubmitted && a.ProgressNote == null,
            $"stamps read before an item was removed land on their own items ({b.Submission}, {b.ProgressNote?.Note})");
        var c = Item("C");
        items.Insert(0, c); // not in the stamps: keeps what it had
        c.Submission = Submission.Submitted;
        Check(!ReviewPlanner.ApplyStamps(items, stamps) && c.Submission == Submission.Submitted && b.Submission == Submission.Submitted,
            "an item without a stamp keeps what it had");
    }

    static void CycleWithUnsubmittedMemberWaits(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        Write(root, B, "one");
        var a = Item("A", "B");
        var b = Item("B", "A");
        b.Warnings.Add("something");
        var items = new List<ReviewItem> { a, b };
        ApplyOrder.MarkCycles(items);
        Submit(session, A);
        ReviewPlanner.Restamp(session, items);
        Check(a.Readiness == Readiness.Waiting && b.Readiness == Readiness.Waiting && !a.CanApply && !b.CanApply,
            "cycle with an unsubmitted member waits");
        Check(a.Reason == "applied together with ZZ_P:B, which the agent is still working on", $"cycle with an unsubmitted member: the reason names it ({a.Reason})");
        Check(a.Submission == Submission.Submitted && a.StatusText == "Waiting" && b.StatusText == "Agent working…", "cycle with an unsubmitted member: the submitted one shows Waiting");
        var scope = new HashSet<string>(new[] { a.Path, b.Path }, StringComparer.OrdinalIgnoreCase);
        Check(ApplyOrder.NextRound(items, scope, new HashSet<string>()).Count == 0 && ApplyOrder.WillFollow(items, scope).Count == 0,
            "cycle with an unsubmitted member: nothing goes or follows");
        Check(!ReviewPlanner.Restamp(session, items), "cycle with an unsubmitted member: restamp is stable");

        Submit(session, B);
        Check(ReviewPlanner.Restamp(session, items) && a.Readiness == Readiness.Ready && b.Readiness == Readiness.ReadyWithWarnings &&
              a.Reason == null && b.Reason == null && a.CanApply && b.CanApply,
            "cycle: Ready together once every member is submitted");
        Check(ApplyOrder.NextRound(items, scope, new HashSet<string>()).Count == 2, "cycle: both go once submitted");

        // A held member: the cycle can be applied (selected), but Apply All Ready leaves the whole cycle out.
        session.Ledger.SetHold(B, SampleHold());
        ReviewPlanner.Restamp(session, items);
        Check(b.Submission == Submission.Held && a.CanApply && b.CanApply && ApplyOrder.NextRound(items, scope, new HashSet<string>()).Count == 2,
            "cycle with a held member: selected, both go");
        Check(ReviewNaming.ApplyAllReady(items).Count == 0 && ApplyOrder.ApplyAllScope(items).Count == 0,
            "cycle with a held member: Apply All Ready leaves the whole cycle out");
        session.Ledger.ReleaseHold(B);
        ReviewPlanner.Restamp(session, items);
        Check(ReviewNaming.ApplyAllReady(items).Count == 2, "cycle, hold released: Apply All Ready takes it again");

        Write(root, A, "two");
        Check(ReviewPlanner.Restamp(session, items) && a.Readiness == Readiness.Waiting && b.Readiness == Readiness.Waiting &&
              b.Reason == "applied together with ZZ_P:A, which the agent is still working on",
            "cycle: a member edited after submit makes the cycle wait again");
    }
}
