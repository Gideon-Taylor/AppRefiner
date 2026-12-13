using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync;

// Settled history: every settle through review is recorded in the session ledger with its before/after commits,
// ends the file's hold and counts, and a developer's fix of a held file goes back to the agent as a diff.
static class SessionHistoryTests
{
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    public static int Run()
    {
        fails = 0;
        Console.WriteLine("==== SessionHistoryTests");
        WithSession(SettleRecordsBeforeAfter);
        WithSession(ResettleKeepsFirstBefore);
        WithSession(NewFileBeforeIsEmpty);
        WithSession(DeletedFileAfterIsEmpty);
        WithSession(HeldFileSendsDiff);
        WithSession(HandOffHoldReleasedOnSettle);
        WithSession(HoldWithoutAgentTextSendsNoDiff);
        WithSession(DeveloperTakeoverSendsDiff);
        WithSession(SavedAsWrittenSendsNoDiff);
        WithSession(SettleClearsFailuresAndProgress);
        WithSession(RejectReleasesHold);
        WithSession(SiblingNotInHistory);
        WithSession(UnmovedBaselineRecordsNothing);
        WithSession(TicketIdRecorded);
        WithSession(MarkDoneAcceptRecordsHistory);
        WithSession(MarkDoneManyAcceptRecordsHistory);
        WithSession(RebaselineSettleRecordsHistory);
        WithSession(RebaselineWithoutSettleRecordsNothing);
        UnifiedDiffShape();
        return fails;
    }

    const string A = "a.md", B = "b.md";

    static void WithSession(Action<CodeAssistSession> test)
    {
        string root = Path.Combine(Path.GetTempPath(), "ar-history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var session = new CodeAssistSession(root, "ZZ_H", null!);
            session.Repository.Ensure();
            Write(session, A, "one\ntwo\n");
            Write(session, B, "bee\n");
            session.Repository.CommitBaseline("baseline");
            session.Ledger.Begin(session.Repository.BaselineId!);
            test(session);
        }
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

    static void Write(CodeAssistSession session, string path, string text)
    {
        string full = SyncPaths.Absolute(session.Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    static void Settle(CodeAssistSession session, params string[] paths) =>
        SessionHistory.CommitSettled(session, paths, _ => TicketOutcome.Accepted, "m");

    static void SettleRecordsBeforeAfter(CodeAssistSession session)
    {
        string start = session.Repository.BaselineId!;
        Write(session, A, "one\nTWO\n");
        Settle(session, A);
        var history = session.Ledger.History();
        var texts = history.Count == 1 ? SessionHistory.DiffTexts(session, history[0]) : ("?", "?");
        Check(history.Count == 1 && history[0].Path == A && history[0].BeforeCommit == start
              && history[0].AfterCommit == session.Repository.BaselineId && history[0].AfterCommit != start
              && history[0].Outcome == TicketOutcome.Accepted
              && texts == ("one\ntwo\n", "one\nTWO\n"),
            "settle records before/after");
        Check(session.Repository.Changes().Count == 0, "settle records before/after: the file is committed");
    }

    static void ResettleKeepsFirstBefore(CodeAssistSession session)
    {
        Write(session, A, "one\nTWO\n");
        Settle(session, A);
        Write(session, A, "one\nTWO\nthree\n");
        SessionHistory.CommitSettled(session, new[] { A }, _ => TicketOutcome.AcceptedWithChanges, "m2");
        var history = session.Ledger.History();
        var texts = history.Count == 1 ? SessionHistory.DiffTexts(session, history[0]) : ("?", "?");
        Check(history.Count == 1 && texts == ("one\ntwo\n", "one\nTWO\nthree\n")
              && history[0].Outcome == TicketOutcome.AcceptedWithChanges && history[0].Earlier?.Count == 1,
            "resettle keeps first before");
    }

    static void NewFileBeforeIsEmpty(CodeAssistSession session)
    {
        Write(session, "new.md", "fresh\n");
        Settle(session, "new.md");
        var history = session.Ledger.History();
        Check(history.Count == 1 && SessionHistory.DiffTexts(session, history[0]) == ("", "fresh\n")
              && SessionLedger.ChangeKind(session.Repository, history[0]) == FileChange.Added,
            "new file before is empty");
    }

    static void DeletedFileAfterIsEmpty(CodeAssistSession session)
    {
        File.Delete(SyncPaths.Absolute(session.Root, A));
        Settle(session, A);
        var history = session.Ledger.History();
        Check(history.Count == 1 && SessionHistory.DiffTexts(session, history[0]) == ("one\ntwo\n", "")
              && SessionLedger.ChangeKind(session.Repository, history[0]) == FileChange.Deleted,
            "deleted file after is empty");
    }

    static void HeldFileSendsDiff(CodeAssistSession session)
    {
        session.Ledger.SetHold(A, new SessionLedger.Hold("doesn't compile", "x = 1;", DateTime.UtcNow, HandedOffByAgent: false));
        Write(session, A, "x = 2;");
        session.TakeNotices();
        SessionHistory.CommitSettled(session, new[] { A }, _ => TicketOutcome.AcceptedWithChanges, "m");
        var notices = session.TakeNotices();
        Check(notices.Count == 1 && notices[0].Path == A
              && notices[0].Why.StartsWith("the developer fixed it in App Designer; their changes to your version:\n")
              && notices[0].Why.Contains("-x = 1;") && notices[0].Why.Contains("+x = 2;")
              && session.Ledger.HoldFor(A) == null,
            "held file sends diff");
    }

    static void HandOffHoldReleasedOnSettle(CodeAssistSession session)
    {
        // The agent handed the file over; the developer saved exactly the agent's text: the hold ends, nothing to diff.
        session.Ledger.SetHold(A, new SessionLedger.Hold("can't create the record", "same\n", DateTime.UtcNow, HandedOffByAgent: true));
        Write(session, A, "same\n");
        session.TakeNotices();
        Settle(session, A);
        Check(session.Ledger.HoldFor(A) == null && session.TakeNotices().Count == 0 && session.Ledger.History().Count == 1,
            "an agent hand-off hold is released on settle; a fix equal to the agent's text sends no diff");
    }

    static void HoldWithoutAgentTextSendsNoDiff(CodeAssistSession session)
    {
        session.Ledger.SetHold(A, new SessionLedger.Hold("doesn't compile", null, DateTime.UtcNow, HandedOffByAgent: false));
        Write(session, A, "fixed\n");
        session.TakeNotices();
        Settle(session, A);
        Check(session.Ledger.HoldFor(A) == null && session.TakeNotices().Count == 0, "a hold without the agent's text is released without a diff");
    }

    // Spec 7.2 end to end: a second failed Apply makes the file the developer's; their saved fix goes back as a diff.
    static void DeveloperTakeoverSendsDiff(CodeAssistSession session)
    {
        Write(session, A, "x = 1;\ny = 1;\n");
        session.Tickets.Create("s", new[] { (A, ReviewState.HashOf(session.Root, A)) });
        var failed = new ManagedApplyResult(false, "a.md doesn't compile") { Compile = new CompileError("Expecting ;", 0, 1), SubmittedText = "x = 1;\ny = 1;\n" };
        var first = FailureRouting.Handle(session, A, failed, false);
        var second = FailureRouting.Handle(session, A, failed, false);
        var hold = session.Ledger.HoldFor(A);
        Check(first.Route == FailureRoute.Agent && second.Route == FailureRoute.Developer
              && hold is { HandedOffByAgent: false, AgentText: "x = 1;\ny = 1;\n" },
            "developer takeover: the second failure holds the file with the agent's text");
        session.TakeNotices();
        // The developer fixed it in App Designer and saved; the read-back is on disk.
        Write(session, A, "x = 2;\ny = 1;\n");
        SessionHistory.CommitSettled(session, new[] { A }, _ => TicketOutcome.AcceptedWithChanges, "m");
        var notices = session.TakeNotices();
        Check(notices.Count == 1 && notices[0].Path == A
              && notices[0].Why == "the developer fixed it in App Designer; their changes to your version:\n-x = 1;\n+x = 2;"
              && session.Ledger.HoldFor(A) == null && session.Ledger.FailureCount(A) == 0 && session.Ledger.History().Count == 1,
            $"developer takeover: the saved fix goes back as a diff ({(notices.Count == 1 ? notices[0].Why.Replace("\n", "\\n") : notices.Count + " notices")})");
    }

    static void SavedAsWrittenSendsNoDiff(CodeAssistSession session)
    {
        // Read back as the agent's version (reformatted by App Designer), or kept as written: no fix to report.
        session.Ledger.SetHold(A, new SessionLedger.Hold("r", "x=1;\n", DateTime.UtcNow, HandedOffByAgent: false));
        Write(session, A, "x = 1;\n");
        session.TakeNotices();
        Settle(session, A);
        Check(session.TakeNotices().Count == 0 && session.Ledger.HoldFor(A) == null && session.Ledger.History().Count == 1,
            "a settle as the agent wrote it (Accepted) sends no diff, even when the text was reformatted");
    }

    static void SettleClearsFailuresAndProgress(CodeAssistSession session)
    {
        session.Ledger.RecordFailure(A);
        session.Ledger.SetProgress(new[] { A, B }, "working");
        session.Ledger.RecordFailure(B);
        Write(session, A, "changed\n");
        Settle(session, A);
        Check(session.Ledger.FailureCount(A) == 0 && session.Ledger.ProgressFor(A) == null, "settle clears failures and progress");
        Check(session.Ledger.FailureCount(B) == 1 && session.Ledger.ProgressFor(B) != null, "settle clears failures and progress: other files keep theirs");
    }

    static void RejectReleasesHold(CodeAssistSession session)
    {
        // What Reject does after putting the file back and declining its ticket.
        session.Ledger.SetHold(A, new SessionLedger.Hold("doesn't compile", "x = 1;", DateTime.UtcNow, HandedOffByAgent: false));
        session.Ledger.RecordFailure(A);
        session.Ledger.SetProgress(new[] { A }, "working");
        Write(session, A, "agent\n");
        session.Repository.Revert(A);
        session.TakeNotices();
        SessionHistory.Released(session, A);
        Check(session.Ledger.HoldFor(A) == null && session.Ledger.FailureCount(A) == 0 && session.Ledger.ProgressFor(A) == null
              && session.Ledger.History().Count == 0 && session.TakeNotices().Count == 0,
            "reject releases hold (and counts and progress), with no history and no diff");
    }

    static void SiblingNotInHistory(CodeAssistSession session)
    {
        // A save read back two files of a definition: the agent's (A) and one only App Designer changed (B).
        Check(SaveResync.HistoryOutcome(ResyncKind.AgentVersionSaved) == TicketOutcome.Accepted
              && SaveResync.HistoryOutcome(ResyncKind.SavedDifferently) == TicketOutcome.AcceptedWithChanges
              && SaveResync.HistoryOutcome(ResyncKind.ChangedInAppDesigner) == null,
            "save read-back outcomes: as written, with changes, and none for a file the agent never touched");
        var kinds = new Dictionary<string, ResyncKind> { [A] = ResyncKind.SavedDifferently, [B] = ResyncKind.ChangedInAppDesigner };
        Write(session, A, "saved\n");
        Write(session, B, "someone else's\n");
        session.Ledger.RecordFailure(B);
        SessionHistory.CommitSettled(session, new[] { A, B }, p => SaveResync.HistoryOutcome(kinds[p]), "m");
        var history = session.Ledger.History();
        Check(history.Count == 1 && history[0].Path == A && history[0].Outcome == TicketOutcome.AcceptedWithChanges,
            "ChangedInAppDesigner sibling not in history");
        Check(session.Repository.Changes().Count == 0 && session.Ledger.FailureCount(B) == 0,
            "ChangedInAppDesigner sibling: still committed, and its state cleared");
    }

    static void UnmovedBaselineRecordsNothing(CodeAssistSession session)
    {
        // The developer undid the agent's change before saving: the read-back is the baseline, nothing was applied.
        session.Ledger.SetHold(A, new SessionLedger.Hold("r", null, DateTime.UtcNow, false));
        Settle(session, A);
        Check(session.Ledger.History().Count == 0 && session.Ledger.HoldFor(A) == null,
            "a settle that left the file as the baseline had it records no history, and still ends the hold");
        // Another file moved the baseline in the same commit: still nothing for the unchanged one.
        Write(session, B, "bee 2\n");
        Settle(session, A, B);
        var history = session.Ledger.History();
        Check(history.Count == 1 && history[0].Path == B, "only the files a settle changed go into history");
    }

    static void TicketIdRecorded(CodeAssistSession session)
    {
        Write(session, A, "ticketed\n");
        var ticket = session.Tickets.Create("s", new[] { (A, ReviewState.HashOf(session.Root, A)) });
        Write(session, B, "no ticket\n");
        Settle(session, A, B);
        var history = session.Ledger.History();
        Check(history.Count == 2 && history.Single(e => e.Path == A).TicketId == ticket.Id && history.Single(e => e.Path == B).TicketId == null,
            "the open ticket's id is recorded (none for a file without one)");
    }

    static ReviewItem Note(string path, FileChange change = FileChange.Modified) => new(new ChangedFile(path, change), ReviewCategory.Other);

    static void MarkDoneAcceptRecordsHistory(CodeAssistSession session)
    {
        Write(session, A, "accepted\n");
        var ticket = session.Tickets.Create("s", new[] { (A, ReviewState.HashOf(session.Root, A)) });
        session.Ledger.SetHold(A, new SessionLedger.Hold("handed over", "accepted\n", DateTime.UtcNow, HandedOffByAgent: true));
        session.Ledger.RecordFailure(A);
        var item = Note(A);
        bool accept = ReviewResolver.ModeOf(session, item) == ResolveMode.Accept;
        var result = ReviewResolver.MarkDoneAsync(session, item).GetAwaiter().GetResult();
        var history = session.Ledger.History();
        Check(accept && result.Resolved && history.Count == 1 && history[0].Outcome == TicketOutcome.Accepted && history[0].TicketId == ticket.Id
              && SessionHistory.DiffTexts(session, history[0]) == ("one\ntwo\n", "accepted\n")
              && session.Ledger.HoldFor(A) == null && session.Ledger.FailureCount(A) == 0 && session.Tickets.OpenFor(A) == null,
            "mark done (kept as written) records history with its ticket, ends the hold and settles the ticket");
    }

    static void MarkDoneManyAcceptRecordsHistory(CodeAssistSession session)
    {
        Write(session, A, "accepted\n");
        Write(session, B, "accepted too\n");
        session.Ledger.SetHold(B, new SessionLedger.Hold("handed over", "accepted too\n", DateTime.UtcNow, HandedOffByAgent: true));
        var results = ReviewResolver.MarkDoneManyAsync(session, new[] { Note(A), Note(B) }).GetAwaiter().GetResult();
        var history = session.Ledger.History();
        Check(results.Count == 2 && results.All(r => r.Result.Resolved) && history.Count == 2
              && history.All(e => e.Outcome == TicketOutcome.Accepted && e.AfterCommit == session.Repository.BaselineId)
              && session.Ledger.HoldFor(B) == null,
            "mark done on several (kept as written) records each in history and ends their holds");
    }

    const string Page = "pages/ZZ_H_P/page.yaml";

    static string Synced(string rel, string text) => new System.Text.UTF8Encoding(false).GetString(new SyncFile(rel, text).ToBytes());

    static void PageBaseline(CodeAssistSession session)
    {
        Directory.CreateDirectory(Path.Combine(session.Root, SyncPaths.MetaDir));
        File.WriteAllText(SyncPaths.Absolute(session.Root, SyncPaths.ManifestFile), new SyncManifest().Serialize());
        Write(session, Page, Synced(Page, "page: ZZ_H_P\ncontrols: [old]\n"));
        session.Repository.CommitPaths(new[] { Page }, "baseline page");
    }

    static void RebaselineSettleRecordsHistory(CodeAssistSession session)
    {
        PageBaseline(session);
        string before = session.Repository.BaselineId!;
        const string Agent = "page: ZZ_H_P\ncontrols: [old, new]\n";
        Write(session, Page, Synced(Page, Agent));
        var ticket = session.Tickets.Create("full", new[] { (Page, ReviewState.HashOf(session.Root, Page)) });
        session.Ledger.SetHold(Page, new SessionLedger.Hold("a check after the save failed", null, DateTime.UtcNow, HandedOffByAgent: false));
        session.Ledger.RecordFailure(Page);
        session.Ledger.SetProgress(new[] { Page }, "working");
        var item = new ReviewItem(new ChangedFile(Page, FileChange.Modified), ReviewCategory.Definition);
        var result = ReviewResolver.Rebaseline(session, item, new PageChanges().ItemFor(Page)!, new[] { new SyncFile(Page, Agent) });
        var history = session.Ledger.History();
        Check(result.Resolved && result.Message.Contains("nothing left to apply") && history.Count == 1 && history[0].Path == Page
              && history[0].BeforeCommit == before && history[0].AfterCommit == session.Repository.BaselineId && history[0].AfterCommit != before
              && history[0].Outcome == TicketOutcome.Accepted && history[0].TicketId == ticket.Id
              && SessionHistory.DiffTexts(session, history[0]) == (Synced(Page, "page: ZZ_H_P\ncontrols: [old]\n"), Synced(Page, Agent)),
            $"rebaseline settle records history ({result.Message})");
        Check(session.Ledger.HoldFor(Page) == null && session.Ledger.FailureCount(Page) == 0 && session.Ledger.ProgressFor(Page) == null
              && session.Tickets.OpenFor(Page) == null,
            "rebaseline settle ends the hold, the count and the progress note");
    }

    static void RebaselineWithoutSettleRecordsNothing(CodeAssistSession session)
    {
        PageBaseline(session);
        Write(session, Page, Synced(Page, "page: ZZ_H_P\ncontrols: [old, a, b]\n"));
        session.Ledger.SetHold(Page, new SessionLedger.Hold("partly saved", null, DateTime.UtcNow, HandedOffByAgent: false));
        var item = new ReviewItem(new ChangedFile(Page, FileChange.Modified), ReviewCategory.Definition);
        var result = ReviewResolver.Rebaseline(session, item, new PageChanges().ItemFor(Page)!,
            new[] { new SyncFile(Page, "page: ZZ_H_P\ncontrols: [old, a]\n") });
        Check(result.Resolved && session.Ledger.History().Count == 0 && session.Ledger.HoldFor(Page) != null,
            "a rebaseline that leaves the item pending records no history and keeps its hold");
    }

    static void UnifiedDiffShape()
    {
        string diff = SessionHistory.UnifiedDiff("keep\nold\nend\n", "keep\nnew\nend\n");
        Check(diff == "-old\n+new", $"unified diff: changed lines only, - then + ({diff.Replace("\n", "\\n")})");
        Check(SessionHistory.UnifiedDiff("same\r\ntext\r\n", "same\ntext\n") == "", "unified diff: line endings alone are no difference");
        string before = string.Join("\n", Enumerable.Range(0, 150).Select(i => $"old {i}"));
        string after = string.Join("\n", Enumerable.Range(0, 150).Select(i => $"new {i}"));
        var lines = SessionHistory.UnifiedDiff(before, after).Split('\n');
        Check(lines.Length == 201 && lines[^1] == "… (100 more lines)" && lines.Take(200).All(l => l[0] is '-' or '+'),
            $"unified diff: at most 200 lines, then how many more ({lines.Length} lines, last '{lines[^1]}')");
        string wide = SessionHistory.UnifiedDiff("", string.Join("\n", Enumerable.Range(0, 50).Select(i => new string('w', 999))));
        var wideLines = wide.Split('\n');
        Check(wide.Length <= 8000 + 40 && wideLines.Length == 8 && wideLines[^1] == "… (43 more lines)",
            $"unified diff: at most about 8000 characters, then how many more lines ({wide.Length} chars, {wideLines.Length} lines)");
    }
}
