using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using RH = AppRefiner.CodeAssist.ReviewHeadline;
using RN = AppRefiner.CodeAssist.ReviewNaming;

/// <summary>Review's details pane: the one headline a change's state gets, its lines, footer and links.</summary>
static class ReviewHeadlineTests
{
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    const string ProgramPath = "records/R/F.FieldChange.pcode", FieldPath = "fields/ZZ_F.yaml", RecordPath = "records/ZZ_R/record.yaml";
    static readonly DateTime Now = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

    static ReviewItem Make(Submission s, Readiness r = Readiness.Ready, ReviewStatus status = ReviewStatus.Pending, ReviewCategory c = ReviewCategory.Code,
        string path = ProgramPath, FileChange change = FileChange.Modified) =>
        new(new ChangedFile(path, change), c) { Readiness = r, Status = status, Submission = s };

    static ReviewItem Managed(Submission s, Readiness r, Action<ManagedPlan> fill, string path = RecordPath)
    {
        var item = Make(s, r, c: ReviewCategory.Definition, path: path);
        var plan = new ManagedPlan(new FieldDefinitionChanges(), "ZZ_R", ManagedAction.Create);
        fill(plan);
        item.Managed = plan;
        return item;
    }

    static Headline For(ReviewItem item, Ticket? ticket = null, Func<string, string?>? display = null) =>
        RH.For(item, "Record PeopleCode", "R.F  FieldChange", ticket, display ?? (_ => null), Now);

    static string Links(Headline h) => string.Join(",", h.Links.Select(l => l.Action));
    static string Show(Headline h) => $"\"{h.Text}\" {h.Tone} [{string.Join(" | ", h.Lines)}] links {Links(h)}";
    static bool EndsWithFullPlan(Headline h) => h.Links.Count > 0 && h.Links[^1].Action == "fullPlan" && h.Links[^1].Text == "Full plan";

    public static int Run()
    {
        fails = 0;
        Console.WriteLine("==== ReviewHeadlineTests");
        try
        {
            Held();
            Returned();
            Working();
            InEditor();
            WaitingOnEditor();
            Waiting();
            Warnings();
            Ready();
            Otherwise();
            Common();
            History();
            Plain();
            Refusals();
            HeldAndApplyAllReady();
        }
        catch (Exception ex) { Check(false, $"ReviewHeadlineTests threw {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}"); }
        return fails;
    }

    static void Held()
    {
        var item = Make(Submission.Held);
        item.Hold = new SessionLedger.Hold("Didn't compile: line 3", null, Now, false);
        var h = For(item);
        Check(h.Text == "You're fixing this" && h.Tone == HeadlineTone.Fixing, $"held: You're fixing this, Fixing ({Show(h)})");
        Check(h.Lines.SequenceEqual(new[] { "Didn't compile: line 3", "Save it in App Designer. The agent gets your fix as a diff." }), $"held: the hold's reason, then what to do ({Show(h)})");
        Check(Links(h) == "fullPlan", $"held, not a program: changed by hand, nothing to put in the editor ({Links(h)})");

        var program = new AppRefiner.CodeAssist.ProgramKeys(new[] { (AppRefiner.Database.PSCLASSID.RECORD, "R"), (AppRefiner.Database.PSCLASSID.FIELD, "F"), (AppRefiner.Database.PSCLASSID.METHOD, "FieldChange") });
        item = new ReviewItem(new ChangedFile(ProgramPath, FileChange.Modified), ReviewCategory.Code) { Program = program, Readiness = Readiness.Ready, Submission = Submission.Held };
        h = For(item);
        Check(Links(h) == "fixItMyself,fullPlan" && h.Links[0].Text == "Put it in the editor", $"held, a program not in the editor yet: a link puts it there ({Links(h)})");
        item.Status = ReviewStatus.Applied;
        h = For(item);
        Check(h.Text == "You're fixing this" && h.Tone == HeadlineTone.Fixing && Links(h) == "openInAppDesigner,fullPlan", $"held, in the editor: still You're fixing this, and a link shows it ({Show(h)})");

        // A hold stamped on a file the agent changed since: the agent's again (keyed on Submission, never on Hold).
        var stamped = Make(Submission.ChangedSinceSubmit);
        stamped.Hold = new SessionLedger.Hold("x", null, Now, true);
        Check(For(stamped).Text == "The agent is still working on this", "a hold on a file that isn't Held doesn't make it You're fixing this");

        // The developer's own hold on a file that changed since they took it: not theirs to apply unseen, and theirs to decide.
        foreach (var s in new[] { Submission.NotSubmitted, Submission.ChangedSinceSubmit })
        {
            var changed = Make(s);
            changed.Hold = new SessionLedger.Hold("Didn't compile: line 3", null, Now, false, "hash");
            h = For(changed, new Ticket { Id = 4, Summary = "s" });
            Check(h.Text == "This changed since you took it over" && h.Tone == HeadlineTone.Working, $"held, changed since ({s}): says so, Working ({Show(h)})");
            Check(h.Lines.SequenceEqual(new[] { "Didn't compile: line 3", "It isn't applied as it is now: look at the diff. Fix It Myself takes it as it is now; the agent can't submit it while it's yours." }),
                $"held, changed since ({s}): the hold's reason, then what to do ({Show(h)})");
            Check(Links(h) == "fixItMyself,treatAsSubmitted,fullPlan" && h.Links[0].Text == "Fix It Myself", $"held, changed since ({s}): Fix It Myself and Treat as Submitted, ticket or not ({Links(h)})");
            Check(!changed.CanApply && RN.StatusKind(changed) == RN.Working && changed.StatusText == "Agent working…", $"held, changed since ({s}): listed as the agent working, not appliable");
        }
        var beingWritten = Make(Submission.NotSubmitted);
        beingWritten.Hold = new SessionLedger.Hold("x", null, Now, false, "hash");
        beingWritten.BeingWritten = true;
        Check(Links(For(beingWritten)) == "fixItMyself,fullPlan", "held, changed since, being written: no Treat as Submitted yet");
    }

    static void Returned()
    {
        var item = Make(Submission.Returned);
        item.ReturnedDetail = "Didn't compile: unknown method Foo";
        var h = For(item);
        Check(h.Text == "Sent back to the agent" && h.Tone == HeadlineTone.Working, $"returned: Sent back to the agent ({Show(h)})");
        Check(h.Lines.SequenceEqual(new[] { "Didn't compile: unknown method Foo", "The agent gets one try to fix it. If it fails again, it comes to you." }), $"returned: the detail, then what happens ({Show(h)})");
        Check(Links(h) == "fixItMyself,fullPlan" && h.Links[0].Text == "Fix It Myself", $"returned: Fix It Myself, then Full plan ({Links(h)})");
    }

    static void Working()
    {
        var item = Make(Submission.NotSubmitted);
        item.ProgressNote = ("Adding the validation", Now.AddMinutes(-7));
        var h = For(item);
        Check(h.Text == "The agent is still working on this" && h.Tone == HeadlineTone.Working, $"not submitted: The agent is still working on this ({Show(h)})");
        Check(h.Lines.SequenceEqual(new[] { "Adding the validation (updated 7 min ago)", "It can be applied once the agent submits it." }), $"not submitted: the progress note and how long ago ({Show(h)})");
        Check(Links(h) == "treatAsSubmitted,fullPlan" && h.Links[0].Text == "Treat as Submitted", $"not submitted, no ticket: Treat as Submitted ({Links(h)})");

        item.ProgressNote = ("Just started", Now.AddSeconds(-20));
        Check(For(item).Lines[0] == "Just started (updated just now)", $"a note from the last minute: just now ({For(item).Lines[0]})");
        item.ProgressNote = ("Long ago", Now.AddMinutes(-125));
        Check(For(item).Lines[0] == "Long ago (updated 2 h ago)", $"an old note: in hours ({For(item).Lines[0]})");
        item.ProgressNote = null;
        Check(For(item).Lines.SequenceEqual(new[] { "It can be applied once the agent submits it." }), "no progress note: only what it waits for");

        var changed = Make(Submission.ChangedSinceSubmit);
        var ticket = new Ticket { Id = 12, Summary = "Validation on save" };
        h = For(changed, ticket);
        Check(h.Text == "The agent is still working on this" && h.Tone == HeadlineTone.Working && Links(h) == "fullPlan",
            $"changed since submit, with its ticket: the same headline, no Treat as submitted ({Show(h)})");
        Check(h.Lines.SequenceEqual(new[] { "The agent changed it after submitting it. It can be applied once the agent submits it again." }), $"changed since submit: says so ({Show(h)})");

        var busy = Make(Submission.NotSubmitted);
        busy.BeingWritten = true;
        Check(Links(For(busy)) == "fullPlan", "a file the agent is writing right now can't be treated as submitted");
    }

    static void InEditor()
    {
        var item = Make(Submission.Submitted, status: ReviewStatus.Applied);
        var h = For(item);
        Check(h.Text == "In App Designer's editor, unsaved: save it there and AppRefiner reads it back" && h.Tone == HeadlineTone.Applied, $"in the editor ({Show(h)})");
        Check(EndsWithFullPlan(h) && !h.Links.Any(l => l.Action == "openInAppDesigner"), $"in the editor, nothing to show it in: Full plan only ({Links(h)})");
        var cls = new ReviewItem(new ChangedFile("records/FOO/view.sql", FileChange.Modified), ReviewCategory.Code)
        {
            TextDefinition = TextDefinition.FromPath("records/FOO/view.sql", out _), Status = ReviewStatus.Applied, Submission = Submission.Submitted, Readiness = Readiness.Ready,
        };
        h = For(cls);
        Check(Links(h) == "openInAppDesigner,fullPlan" && h.Links[0].Text == "Open in App Designer", $"in the editor, with its editor target: Open in App Designer ({Links(h)})");
    }

    static void WaitingOnEditor()
    {
        var item = Make(Submission.Submitted, Readiness.Waiting);
        item.WaitingOnEditor = true;
        item.Reason = ReviewItem.OpenEditorReason("R.F.FieldChange");
        var h = For(item);
        Check(h.Text == "R.F.FieldChange is open in App Designer" && h.Tone == HeadlineTone.Waiting, $"waiting on an open editor: the reason's first sentence ({Show(h)})");
        Check(h.Lines.SequenceEqual(new[] { "Close it there (save or discard your edits first), then check again." }), $"waiting on an open editor: the rest of the reason ({Show(h)})");
        Check(Links(h) == "checkAgain,fullPlan" && h.Links[0].Text == "Check again", $"waiting on an open editor: Check again ({Links(h)})");
    }

    static void Waiting()
    {
        var item = Managed(Submission.Submitted, Readiness.Waiting, p =>
        {
            p.Waiting.Add(new ManagedDependency("field", "ZZ_F", "Field ZZ_F doesn't exist yet.", FieldPath));
            p.Waiting.Add(new ManagedDependency("field", "ZZ_G", "Field ZZ_G doesn't exist yet."));
        });
        item.Reason = "Field ZZ_F doesn't exist yet. Field ZZ_G doesn't exist yet. Then check again.";
        var h = For(item, display: p => p == FieldPath ? "ZZ_F" : null);
        Check(h.Text == "Waiting on ZZ_F" && h.Tone == HeadlineTone.Waiting, $"waiting: on the first thing it waits for ({Show(h)})");
        var select = h.Links.FirstOrDefault(l => l.Action == "select");
        Check(select is { Argument: FieldPath, Text: "Select ZZ_F" } && EndsWithFullPlan(h), $"waiting on a change in the list: a link that selects it ({Links(h)}, {select})");
        Check(h.Lines.SequenceEqual(new[] { "Field ZZ_F doesn't exist yet.", "+1 more" }), $"waiting: the first dependency's message, and how many more ({Show(h)})");

        h = For(item);
        Check(h.Text == "Waiting on ZZ_F" && Links(h) == "fullPlan", $"waiting on something that isn't in the list: no select link ({Show(h)})");

        var code = Make(Submission.Submitted, Readiness.Waiting);
        code.Reason = "Record ZZ_R doesn't exist yet. Create it, then check again.";
        h = For(code);
        Check(h.Text == "Record ZZ_R doesn't exist yet" && h.Tone == HeadlineTone.Waiting && h.Lines.SequenceEqual(new[] { "Create it, then check again." }),
            $"waiting with nothing named: the reason's first sentence ({Show(h)})");

        var waits = Managed(Submission.Submitted, Readiness.Ready, p => p.Operations.Add("Create record ZZ_R"));
        waits.WaitsOnUnsubmitted = "records/ZZ_R/view.sql";
        h = For(waits, display: p => p == "records/ZZ_R/view.sql" ? "ZZ_R  view SQL" : null);
        Check(h.Text == "Waiting on ZZ_R  view SQL (the agent is still working on it)" && h.Tone == HeadlineTone.Waiting, $"ready but for an unsubmitted file: waiting on it ({Show(h)})");
        Check(h.Links.Any(l => l is { Action: "select", Argument: "records/ZZ_R/view.sql" }), $"waiting on an unsubmitted file: a link that selects it ({Links(h)})");
        h = For(waits);
        Check(h.Text == "Waiting on records/ZZ_R/view.sql (the agent is still working on it)" && Links(h) == "fullPlan", $"its path when it has no name in the list ({Show(h)})");
    }

    static void Warnings()
    {
        var item = Make(Submission.Submitted, Readiness.ReadyWithWarnings);
        item.Warnings.Add("2 syntax errors (AppRefiner's parser). App Designer won't save it until they're fixed.");
        var h = For(item);
        Check(h.Text == item.Warnings[0] && h.Tone == HeadlineTone.Warning && h.Lines.Count == 0 && Links(h) == "fullPlan", $"one warning: it is the headline ({Show(h)})");
        item.Warnings.Add("b");
        item.Warnings.Add("c");
        h = For(item);
        Check(h.Text == item.Warnings[0] && h.Lines.SequenceEqual(new[] { "+2 more" }), $"more warnings: +N more ({Show(h)})");
    }

    static void Ready()
    {
        var item = Managed(Submission.Submitted, Readiness.Ready, p =>
        {
            foreach (string op in new[] { "Create record ZZ_R", "Add field ZZ_F", "Add field ZZ_G", "Set the description", "Add it to the project" }) p.Operations.Add(op);
        });
        var h = For(item);
        Check(h.Text == "Apply will create record ZZ_R" && h.Tone == HeadlineTone.Ready, $"ready: Apply will, the first operation ({Show(h)})");
        Check(h.Lines.SequenceEqual(new[] { "• Add field ZZ_F", "• Add field ZZ_G", "• Set the description" }), $"ready with 5 operations: 3 lines, the ones after the headline's ({Show(h)})");
        Check(Links(h) == "fullPlan", $"ready: Full plan ({Links(h)})");

        var one = Managed(Submission.Submitted, Readiness.Ready, p => p.Operations.Add("SQL object ZZ_S: replace its text"));
        h = For(one);
        Check(h.Text == "Apply will SQL object ZZ_S: replace its text" && h.Lines.Count == 0, $"ready: an operation that starts with an acronym keeps its capitals ({Show(h)})");

        h = For(Make(Submission.Submitted));
        Check(h.Text == "Apply puts it into App Designer's editor, unsaved" && h.Tone == HeadlineTone.Ready && h.Lines.Count == 0, $"ready, an editor apply ({Show(h)})");
    }

    static void Otherwise()
    {
        var note = Make(Submission.NotSubmitted, Readiness.Review, c: ReviewCategory.Other, path: ".docs/plan.md");
        var h = For(note);
        Check(h.Text == "Read it, then mark it done" && h.Tone == HeadlineTone.Neutral && Links(h) == "fullPlan", $"a note, whatever its submission state: to read ({Show(h)})");

        var manual = Make(Submission.Submitted, Readiness.Manual);
        manual.Reason = "App Engine PeopleCode can't be applied automatically yet. Copy it into App Designer by hand, then mark it done.";
        h = For(manual);
        Check(h.Text == "App Engine PeopleCode can't be applied automatically yet" && h.Tone == HeadlineTone.Neutral &&
              h.Lines.SequenceEqual(new[] { "Copy it into App Designer by hand, then mark it done." }), $"by hand: its reason, the first sentence leading ({Show(h)})");

        var done = Make(Submission.Submitted, status: ReviewStatus.Done);
        h = For(done);
        Check(h.Tone == HeadlineTone.Neutral && h.Text.StartsWith("Marked done") && !h.Text.StartsWith("Apply"), $"marked done (an earlier version's): not a ready headline ({Show(h)})");
    }

    static void Common()
    {
        var item = Make(Submission.Submitted, change: FileChange.Added);
        var ticket = new Ticket { Id = 7, Summary = "New validation" };
        var h = For(item, ticket);
        Check(h.TypeTag == "Record PeopleCode" && h.Name == "R.F  FieldChange" && h.Badge == "new", $"the type tag, name and badge ({h.TypeTag}, {h.Name}, {h.Badge})");
        Check(h.Footer == "#7 “New validation”", $"the footer: the ticket ({h.Footer})");
        Check(For(item).Footer == null, "no ticket, no footer");
        Check(For(Make(Submission.Submitted, change: FileChange.Deleted)).Badge == "deleted" && For(Make(Submission.Submitted)).Badge == null, "badge: deleted, or none for a changed file");

        // Every state ends with Full plan.
        var states = new[]
        {
            Make(Submission.Held), Make(Submission.Returned), Make(Submission.NotSubmitted), Make(Submission.ChangedSinceSubmit),
            Make(Submission.Submitted, status: ReviewStatus.Applied), Make(Submission.Submitted, Readiness.Waiting), Make(Submission.Submitted, Readiness.ReadyWithWarnings),
            Make(Submission.Submitted), Make(Submission.Submitted, Readiness.Manual), Make(Submission.Submitted, Readiness.Review), Make(Submission.Submitted, status: ReviewStatus.Done),
        };
        Check(states.All(s => EndsWithFullPlan(For(s))), "every headline's links end with Full plan");
        Check(states.All(s => For(s).Text.Length > 0), "every state has a headline, with or without its details");

        // The headline's tone goes with the list's colour for the same change.
        var tones = new Dictionary<string, HeadlineTone>
        {
            [RN.Ready] = HeadlineTone.Ready, [RN.Warning] = HeadlineTone.Warning, [RN.Waiting] = HeadlineTone.Waiting, [RN.Working] = HeadlineTone.Working,
            [RN.Returned] = HeadlineTone.Working, [RN.Fixing] = HeadlineTone.Fixing, [RN.InEditor] = HeadlineTone.Applied, [RN.ToRead] = HeadlineTone.Neutral, [RN.Other] = HeadlineTone.Neutral,
        };
        var off = states.Where(s => tones[RN.StatusKind(s)] != For(s).Tone).Select(s => $"{RN.StatusKind(s)}: {For(s).Tone}").ToList();
        Check(off.Count == 0, $"each state's tone matches its row's kind of status ({string.Join(", ", off)})");
    }

    static void History()
    {
        var at = new DateTime(2026, 12, 13, 9, 5, 0, DateTimeKind.Utc);
        var entry = new SessionLedger.SettledEntry("app_packages/PKG/Old.pcode", "a", "b", TicketOutcome.Accepted, at, 3, null);
        var h = RH.ForHistory(entry, "App Classes", "PKG:Old", new Ticket { Id = 3, Summary = "Old gets a method" }, "deleted");
        Check(h.Text == $"Applied {at.ToLocalTime():HH:mm}" && h.Tone == HeadlineTone.Applied, $"history: Applied and the local time ({Show(h)})");
        Check(h.Lines.SequenceEqual(new[] { "as the agent wrote it" }) && h.Footer == "#3 “Old gets a method”" && h.Badge == "deleted" && h.TypeTag == "App Classes" && h.Name == "PKG:Old",
            $"history: as the agent wrote it, its ticket in the footer ({Show(h)}, {h.Footer})");
        Check(EndsWithFullPlan(h), "history: Full plan");

        var again = entry with { Outcome = TicketOutcome.AcceptedWithChanges, Earlier = new[] { entry, entry } };
        h = RH.ForHistory(again, "App Classes", "PKG:Old", null);
        Check(h.Lines.SequenceEqual(new[] { "saved with changes", "applied 3 times this session" }) && h.Footer == null && h.Badge == null, $"history: saved with changes, applied N times ({Show(h)})");
    }

    static void Plain()
    {
        var h = RH.Plain("3 changes selected. Mark Done settles them all; Apply puts the ready ones into App Designer. Select one to see its diff.");
        Check(h.Text == "3 changes selected" && h.Tone == HeadlineTone.Neutral && h.Links.Count == 0 && h.TypeTag == "" && h.Name == "" &&
              h.Lines.SequenceEqual(new[] { "Mark Done settles them all; Apply puts the ready ones into App Designer. Select one to see its diff." }),
            $"several selected: the sentence as a neutral headline, no links ({Show(h)})");
    }

    /// <summary>Apply's own check, for a file that was sent back: it says so (not "changed after submitting").</summary>
    static void Refusals()
    {
        string root = Path.Combine(Path.GetTempPath(), "ar-headline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string A = "app_packages/ZZ_P/A.pcode";
            var session = new CodeAssistSession(root, "ZZ_H", null!);
            session.Repository.Ensure();
            string full = AppRefiner.ProjectSync.SyncPaths.Absolute(root, A);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "class A\nend-class;\n");
            session.Repository.CommitBaseline("baseline");
            session.Ledger.Begin(session.Repository.BaselineId!);
            File.WriteAllText(full, "class A\n   method M();\nend-class;\n");
            string? refusal = SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A");
            Check(refusal == "ZZ_P:A can't be applied yet: the agent hasn't submitted it.", $"never submitted: says so ({refusal})");
            SubmissionGate.TreatAsSubmitted(session.Tickets, root, new[] { A }, TicketOrigin.Agent, "a method");
            Check(SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A") == null, "submitted: not refused");
            session.Tickets.Settle(A, TicketOutcome.Returned, "Didn't compile");
            Check(SubmissionGate.Evaluate(session, A) == Submission.Returned, $"sent back: Returned ({SubmissionGate.Evaluate(session, A)})");
            refusal = SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A");
            Check(refusal == "ZZ_P:A was sent back to the agent; it can be applied once the agent submits it again", $"sent back: the refusal says so ({refusal})");
            refusal = SubmissionGate.RefuseUnlessSubmitted(session, A);
            Check(refusal == A + " was sent back to the agent; it can be applied once the agent submits it again", $"sent back, no display name: its path ({refusal})");
        }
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

    /// <summary>A held change that is ready: applied on its own, never by Apply All Ready; the summary counts it once, as yours to fix.</summary>
    static void HeldAndApplyAllReady()
    {
        var held = Make(Submission.Held);
        var ready = Make(Submission.Submitted, path: "records/R/G.FieldChange.pcode");
        var working = Make(Submission.NotSubmitted, path: "records/R/H.FieldChange.pcode");
        var items = new[] { held, ready, working };
        Check(held.CanApply && RN.StatusKind(held) == RN.Fixing, "a held change that is ready can be applied, and is yours to fix");
        Check(RN.ApplyAllReady(items).SequenceEqual(new[] { ready }), "Apply All Ready takes the ready changes, not a held one that is ready");
        ready.Status = ReviewStatus.Applied;
        Check(RN.ApplyAllReady(items).Count == 0, "Apply All Ready leaves out what is already in the editor");
        ready.Status = ReviewStatus.Pending;
        string summary = RN.Summary(items.Select(RN.StatusKind));
        Check(summary == "3 changes · 1 ready to apply · 1 the agent is still working on · 1 yours to fix", $"the summary counts a held change once, as yours to fix ({summary})");
    }
}
