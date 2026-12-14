using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;

// Apply is tied to the content review showed: each item carries the hash it was stamped with (ReviewPin), and Apply
// refuses a file that isn't that content any more, even when the agent has submitted the new content.
static class ReviewPinTests
{
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    public static int Run()
    {
        fails = 0;
        Console.WriteLine("==== ReviewPinTests");
        WithRoot(StampCarriesTheHash);
        WithRoot(ChangedAndResubmittedIsRefused);
        WithRoot(HeldFileChangedIsRefused);
        WithRoot(SecondRoundUsesTheConfirmedHash);
        WithRoot(ContentFilesArePinned);
        WithRoot(ContentFileSettledSinceIsNotCompared);
        return fails;
    }

    static void WithRoot(Action<string> test)
    {
        string root = Path.Combine(Path.GetTempPath(), "ar-pin-" + Guid.NewGuid().ToString("N"));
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

    static CodeAssistSession Session(string root) => new(root, "ZZ_G", null!);

    static void Write(string root, string path, string text)
    {
        string full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    static Ticket Submit(CodeAssistSession session, params string[] paths) =>
        session.Tickets.Create("s", paths.Select(p => (p, ReviewState.HashOf(session.Root, p))).ToList());

    static string P(string name) => $"app_packages/ZZ_P/{name}.pcode";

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

    const string Changed = "ZZ_P:A changed since you reviewed it: check it again before applying.";

    static void StampCarriesTheHash(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        var a = Item("A");
        var items = new List<ReviewItem> { a };
        Check(a.Reviewed.Sha256 == null, "a new item has no reviewed hash");
        ReviewPlanner.Restamp(session, items);
        Check(a.Reviewed.Sha256 == ReviewState.HashOf(root, A), "restamp: the item carries the file's hash, submitted or not");
        Submit(session, A);
        ReviewPlanner.Restamp(session, items);
        Write(root, A, "two");
        Submit(session, A);
        // Same submission state as before (Submitted), different content: the stamp still moves.
        string before = a.Reviewed.Sha256!;
        bool listChanged = ReviewPlanner.Restamp(session, items);
        Check(a.Submission == Submission.Submitted && a.Reviewed.Sha256 == ReviewState.HashOf(root, A) && a.Reviewed.Sha256 != before,
            "restamp: content resubmitted between two stamps moves the reviewed hash");
        // BF-4: the item's plan was made from the older content, so that is a change: review plans it again.
        Check(listChanged && a.PlanStale && !a.CanApply, "restamp: a moved hash makes the item's plan stale (a change: it's planned again before it can be applied)");
    }

    // The I-1 hole: the agent edits and resubmits while the confirmation is up. The file is "submitted" again, but it isn't what review showed.
    static void ChangedAndResubmittedIsRefused(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        var a = Item("A");
        var items = new List<ReviewItem> { a };
        Submit(session, A);
        ReviewPlanner.Restamp(session, items);
        Check(SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A", a.Reviewed) == null, "unchanged since the stamp: applies");

        Write(root, A, "two");
        string? edited = SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A", a.Reviewed);
        Check(edited == "ZZ_P:A: the agent changed it after submitting it; it can be applied once the agent submits it again",
            $"changed, not resubmitted: the not-submitted refusal, as before ({edited})");

        Submit(session, A); // a new ticket holds the new content
        Check(SubmissionGate.Evaluate(session, A) == Submission.Submitted && SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A") == null,
            "changed and resubmitted: the submission check alone lets it through");
        string? refusal = SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A", a.Reviewed);
        Check(refusal == Changed, $"changed and resubmitted since the stamp: refused ({refusal})");
        string? byPath = SubmissionGate.RefuseUnlessSubmitted(session, A, null, a.Reviewed);
        Check(byPath == A + " changed since you reviewed it: check it again before applying.", $"the refusal names the path when there's no display name ({byPath})");
        Check(SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A", ReviewPin.None) == Changed, "no reviewed hash at all: refused");

        ReviewPlanner.Restamp(session, items); // review shows the new content
        Check(SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A", a.Reviewed) == null, "stamped again (review shows the new content): applies");

        Write(root, A, "one");
        Submit(session, A);
        Check(SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A", a.Reviewed) == Changed, "back to an earlier content review isn't showing now: refused");
    }

    static void HeldFileChangedIsRefused(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        var a = Item("A");
        var items = new List<ReviewItem> { a };
        session.Ledger.SetHold(A, new SessionLedger.Hold("compile error", null, DateTime.UtcNow, false));
        ReviewPlanner.Restamp(session, items);
        Check(a.Submission == Submission.Held && SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A", a.Reviewed) == null, "held, unchanged since the stamp: applies");
        Write(root, A, "two");
        Check(SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A", a.Reviewed) != null, "held, changed since the stamp: refused");
    }

    // One Apply, two rounds: round 2 plans again (new items, new stamps), but compares with what was confirmed.
    static void SecondRoundUsesTheConfirmedHash(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        Write(root, B, "one");
        var items = new List<ReviewItem> { Item("A"), Item("B", "A") };
        Submit(session, A, B);
        ReviewPlanner.Restamp(session, items);
        var confirmed = ReviewPins.Capture(items); // the confirmation dialog: A now, then B

        Check(SubmissionGate.RefuseUnlessSubmitted(session, A, "ZZ_P:A", confirmed.For(items[0])) == null, "round 1: A is what was confirmed, applies");

        // While round 1 runs, the agent edits B and submits it again.
        Write(root, B, "two");
        Submit(session, B);
        // Round 2 plans again: new items, stamped with the content as it is now.
        var replanned = new List<ReviewItem> { Item("B") };
        ReviewPlanner.Restamp(session, replanned);
        var b = replanned[0];
        Check(b.CanApply && SubmissionGate.RefuseUnlessSubmitted(session, B, "ZZ_P:B", b.Reviewed) == null,
            "round 2: the re-planned item's own stamp would let the new content through");
        string? refusal = SubmissionGate.RefuseUnlessSubmitted(session, B, "ZZ_P:B", confirmed.For(b));
        Check(refusal == "ZZ_P:B changed since you reviewed it: check it again before applying.", $"round 2: compared with the confirmed hash, refused ({refusal})");

        // Unchanged, round 2 applies.
        Write(root, B, "one");
        Submit(session, B);
        Check(SubmissionGate.RefuseUnlessSubmitted(session, B, "ZZ_P:B", confirmed.For(b)) == null, "round 2: a file that is what was confirmed applies");

        var late = Item("C");
        Check(confirmed.For(late).Sha256 == null, "a change that wasn't listed at the confirmation has no confirmed hash (so it's refused)");
    }

    // A new view's record.yaml saves its view.sql too: view.sql is pinned when record.yaml is stamped.
    static void ContentFilesArePinned(string root)
    {
        const string Rec = "records/ZZ_VW/record.yaml", Sql = "records/ZZ_VW/view.sql", Other = "records/ZZ_VW/other.sql";
        var session = Session(root);
        Write(root, Rec, "record: ZZ_VW\ntype: view\n");
        Write(root, Sql, "SELECT OPRID FROM PSOPRDEFN");
        Write(root, Other, "synced");
        var plan = new ManagedPlan(new RecordDefinitionChanges(), "ZZ_VW", ManagedAction.Create) { Program = "x" };
        plan.ContentFiles.Add(Sql);
        plan.ContentFiles.Add(Other); // not a change (yet): what was synced
        var rec = new ReviewItem(new ChangedFile(Rec, FileChange.Added), ReviewCategory.Definition) { Managed = plan, Readiness = Readiness.Ready, Status = ReviewStatus.Pending };
        var items = new List<ReviewItem> { rec };
        var changed = new HashSet<string>(new[] { Rec, Sql }, StringComparer.OrdinalIgnoreCase);
        Submit(session, Rec, Sql);
        ReviewPlanner.Restamp(session, items);
        Check(rec.Reviewed.ContentHash(Sql) == ReviewState.HashOf(root, Sql) && rec.Reviewed.ContentHash(Other.ToUpperInvariant().Replace('/', '\\')) == ReviewState.HashOf(root, Other),
            "stamp: the plan's content files are pinned with it (changed or not; paths compare ignoring case and slashes)");
        Check(SubmissionGate.RefuseUnlessContentSubmitted(session, "Record ZZ_VW", plan.ContentFiles, changed.Contains, rec.Reviewed) == null, "content files unchanged since the stamp: applies");

        Write(root, Sql, "SELECT OPRID FROM PSOPRDEFN WHERE 1 = 0");
        Submit(session, Sql);
        Check(SubmissionGate.RefuseUnlessContentSubmitted(session, "Record ZZ_VW", plan.ContentFiles, changed.Contains) == null,
            "view.sql changed and resubmitted: the submission check alone lets it through");
        string? refusal = SubmissionGate.RefuseUnlessContentSubmitted(session, "Record ZZ_VW", plan.ContentFiles, changed.Contains, rec.Reviewed);
        Check(refusal == $"Record ZZ_VW changed since you reviewed it ({Sql}): check it again before applying.", $"view.sql changed and resubmitted since the stamp: refused ({refusal})");
        Check(SubmissionGate.RefuseUnlessSubmitted(session, Rec, "Record ZZ_VW", rec.Reviewed) == null, "record.yaml itself is unchanged: its own check passes");

        ReviewPlanner.Restamp(session, items);
        Check(SubmissionGate.RefuseUnlessContentSubmitted(session, "Record ZZ_VW", plan.ContentFiles, changed.Contains, rec.Reviewed) == null, "stamped again: applies");

        // A content file that wasn't a change at the stamp becomes one (and is submitted): not what review showed either.
        Write(root, Other, "the agent's");
        Submit(session, Other);
        changed.Add(Other);
        Check(SubmissionGate.RefuseUnlessContentSubmitted(session, "Record ZZ_VW", plan.ContentFiles, changed.Contains, rec.Reviewed)
              == $"Record ZZ_VW changed since you reviewed it ({Other}): check it again before applying.", "a content file that became a change since the stamp: refused");

        // A content file the stamp never saw (the plan at Apply names one more): refused when it is a change.
        Check(SubmissionGate.RefuseUnlessContentSubmitted(session, "Record ZZ_VW", new[] { Sql }, changed.Contains, ReviewPin.None) != null,
            "a changed content file with no pinned hash: refused");

        // The confirmation's pins also know every other listed change, for a content file the plan only names later.
        var sqlItem = new ReviewItem(new ChangedFile(Sql, FileChange.Added), ReviewCategory.Code) { Readiness = Readiness.Ready, Status = ReviewStatus.Pending };
        var bare = new ReviewItem(new ChangedFile(Rec, FileChange.Added), ReviewCategory.Definition)
            { Managed = new ManagedPlan(new RecordDefinitionChanges(), "ZZ_VW", ManagedAction.Create) { Program = "x" }, Readiness = Readiness.Ready, Status = ReviewStatus.Pending };
        var listed = new List<ReviewItem> { bare, sqlItem };
        ReviewPlanner.Restamp(session, listed);
        var pins = ReviewPins.Capture(listed);
        Check(bare.Reviewed.ContentHash(Sql) == null && pins.For(bare).ContentHash(Sql) == ReviewState.HashOf(root, Sql),
            "confirmation: a content file the plan didn't name yet is pinned as the listed change it is");
    }

    // Round 1 applied fields/X.yaml and read it back (rewritten, no longer a change): round 2's page isn't refused over it.
    static void ContentFileSettledSinceIsNotCompared(string root)
    {
        const string Page = "pages/ZZ_PG/page.yaml", Field = "fields/ZZ_F.yaml";
        var session = Session(root);
        Write(root, Page, "page: ZZ_PG\n");
        Write(root, Field, "field: ZZ_F\n");
        var plan = new ManagedPlan(new RecordDefinitionChanges(), "ZZ_PG", ManagedAction.Create) { Program = "x" };
        plan.ContentFiles.Add(Field);
        var page = new ReviewItem(new ChangedFile(Page, FileChange.Added), ReviewCategory.Definition) { Managed = plan, Readiness = Readiness.Ready, Status = ReviewStatus.Pending };
        Submit(session, Page, Field);
        ReviewPlanner.Restamp(session, new List<ReviewItem> { page });
        Write(root, Field, "field: ZZ_F\nlength: 10\n"); // the read-back's version, now the baseline
        Check(SubmissionGate.RefuseUnlessContentSubmitted(session, "Page ZZ_PG", plan.ContentFiles, _ => false, page.Reviewed) == null,
            "a content file that isn't a change any more (applied and read back) is what the database has: not compared");
    }
}
