using AppRefiner.CodeAssist;
using AppRefiner.ProjectSync;
using System.Text;

// The session ledger: lifecycle, progress notes, failure counts, developer holds and settled history.
static class SessionLedgerTests
{
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    public static int Run()
    {
        fails = 0;
        Console.WriteLine("==== SessionLedgerTests");
        WithRoot(BeginEndLifecycle);
        WithRoot(SurvivesReload);
        WithRoot(ResettleKeepsFirstBefore);
        WithRoot(EarlierHistoryKept);
        WithRoot(FailureCount);
        WithRoot(PathsCaseInsensitive);
        WithRoot(PruneKeepsHistory);
        WithRoot(ChangedRaised);
        WithRoot(NoOpsDontSave);
        WithRoot(CorruptFileMovedAside);
        WithRoot(LockedFileIsNotOverwritten);
        WithRoot(RepositoryReads);
        WithRoot(ChangeKinds);
        return fails;
    }

    static void WithRoot(Action<string> test)
    {
        string root = Path.Combine(Path.GetTempPath(), "ar-ledger-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { test(root); }
        catch (Exception ex) { Check(false, $"{test.Method.Name} threw {ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            try
            {
                // git object files are read-only
                foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(root, true);
            }
            catch { }
        }
    }

    static SessionLedger.Hold SampleHold() => new("compile error", "please fix", DateTime.UtcNow, false);

    static void BeginEndLifecycle(string root)
    {
        var ledger = new SessionLedger(root);
        bool idle = !ledger.IsActive && ledger.StartCommit == null;
        ledger.Begin("abc");
        bool begun = ledger.IsActive && ledger.StartCommit == "abc" && ledger.StartedUtc != null;
        ledger.SetProgress(new[] { "a.pcode" }, "working");
        ledger.RecordFailure("a.pcode");
        ledger.SetHold("a.pcode", SampleHold());
        ledger.RecordSettled("a.pcode", "c1", "c2", TicketOutcome.Accepted, 1);
        ledger.End();
        bool ended = !ledger.IsActive && ledger.ProgressFor("a.pcode") == null && ledger.History().Count == 0
                     && ledger.HoldFor("a.pcode") == null && ledger.FailureCount("a.pcode") == 0;
        ledger.Begin("def");
        bool again = ledger.IsActive && ledger.StartCommit == "def";
        Check(idle && begun && ended && again && new SessionLedger(root).IsActive, "begin/end lifecycle");
    }

    static void SurvivesReload(string root)
    {
        var ledger = new SessionLedger(root);
        ledger.Begin("abc");
        ledger.SetProgress(new[] { "a.pcode" }, "halfway");
        ledger.SetHold("b.pcode", new SessionLedger.Hold("reason", "agent text", DateTime.UtcNow, true));
        ledger.RecordFailure("c.pcode");
        ledger.RecordSettled("d.pcode", null, "c2", TicketOutcome.AcceptedWithChanges, 7);

        var reloaded = new SessionLedger(root);
        var hold = reloaded.HoldFor("b.pcode");
        var history = reloaded.History();
        Check(reloaded.IsActive && reloaded.StartCommit == "abc"
              && reloaded.ProgressFor("a.pcode")?.Note == "halfway"
              && hold is { Reason: "reason", AgentText: "agent text", HandedOffByAgent: true }
              && reloaded.FailureCount("c.pcode") == 1
              && history.Count == 1 && history[0] is { Path: "d.pcode", BeforeCommit: null, AfterCommit: "c2", Outcome: TicketOutcome.AcceptedWithChanges, TicketId: 7 },
            "survives reload");
    }

    static void ResettleKeepsFirstBefore(string root)
    {
        var ledger = new SessionLedger(root);
        ledger.Begin("s");
        ledger.RecordSettled("a", "c1", "c2", TicketOutcome.Accepted, 1);
        ledger.RecordSettled("a", "c3", "c4", TicketOutcome.AcceptedWithChanges, 2);
        var history = ledger.History();
        Check(history.Count == 1 && history[0].BeforeCommit == "c1" && history[0].AfterCommit == "c4"
              && history[0].Outcome == TicketOutcome.AcceptedWithChanges && history[0].TicketId == 2,
            "resettle keeps first before");
    }

    static void EarlierHistoryKept(string root)
    {
        var ledger = new SessionLedger(root);
        ledger.Begin("s");
        ledger.RecordSettled("a", "c1", "c2", TicketOutcome.Accepted, 1);
        ledger.RecordSettled("b", "c1", "c2", TicketOutcome.Accepted, 1);
        ledger.RecordSettled("a", "c3", "c4", TicketOutcome.AcceptedWithChanges, 2);
        ledger.RecordSettled("A", "c5", "c6", TicketOutcome.Accepted, 3);
        var history = new SessionLedger(root).History();
        var a = history[0];
        var earlier = a.Earlier ?? Array.Empty<SessionLedger.SettledEntry>();
        Check(history.Count == 2 && a.Path == "a" && history[1].Path == "b"
              && a.AfterCommit == "c6" && a.BeforeCommit == "c1" && a.TicketId == 3
              && earlier.Count == 2
              && earlier[0] is { AfterCommit: "c4", TicketId: 2, Outcome: TicketOutcome.AcceptedWithChanges }
              && earlier[1] is { AfterCommit: "c2", TicketId: 1, Outcome: TicketOutcome.Accepted }
              && earlier.All(e => e.Earlier == null || e.Earlier.Count == 0),
            "earlier history kept on resettle (most recent first, ordered by first settle)");
    }

    static void FailureCount(string root)
    {
        var ledger = new SessionLedger(root);
        int first = ledger.RecordFailure("a.pcode");
        int second = ledger.RecordFailure("a.pcode");
        ledger.ClearFailures("a.pcode");
        Check(first == 1 && second == 2 && ledger.FailureCount("a.pcode") == 0, "failure count");
    }

    static void PathsCaseInsensitive(string root)
    {
        var ledger = new SessionLedger(root);
        ledger.SetProgress(new[] { @"Dir\A.pcode" }, "n");
        ledger.RecordFailure("dir/a.PCODE");
        ledger.SetHold(@"DIR\a.pcode", SampleHold());
        bool seen = ledger.ProgressFor("dir/a.pcode") != null && ledger.FailureCount(@"Dir\A.pcode") == 1 && ledger.HoldFor("dir/A.pcode") != null;
        var released = ledger.ReleaseHold("dir/a.pcode");
        ledger.ClearProgress("DIR/A.PCODE");
        Check(seen && released != null && ledger.HoldFor(@"Dir\A.pcode") == null && ledger.ProgressFor("dir/a.pcode") == null,
            "paths are case-insensitive and slash-normalised");
    }

    static void PruneKeepsHistory(string root)
    {
        var ledger = new SessionLedger(root);
        ledger.Begin("s");
        foreach (var p in new[] { "keep.pcode", "gone.pcode" })
        {
            ledger.SetProgress(new[] { p }, "n");
            ledger.RecordFailure(p);
            ledger.SetHold(p, SampleHold());
            ledger.RecordSettled(p, "c1", "c2", TicketOutcome.Accepted, 1);
        }
        ledger.Prune(new[] { "KEEP.pcode" });
        var reloaded = new SessionLedger(root);
        Check(reloaded.HoldFor("gone.pcode") == null && reloaded.ProgressFor("gone.pcode") != null && reloaded.FailureCount("gone.pcode") == 0
              && reloaded.HoldFor("keep.pcode") != null && reloaded.ProgressFor("keep.pcode") != null && reloaded.FailureCount("keep.pcode") == 1
              && reloaded.History().Count == 2,
            "prune drops holds and failure counts, but not progress notes or history");
    }

    static void ChangedRaised(string root)
    {
        var ledger = new SessionLedger(root);
        int raised = 0;
        ledger.Changed += () => raised++;
        ledger.Begin("s");
        ledger.SetProgress(new[] { "a" }, "n");
        ledger.RecordFailure("a");
        ledger.SetHold("a", SampleHold());
        ledger.RecordSettled("a", null, "c", TicketOutcome.Accepted, null);
        ledger.End();
        Check(raised == 6, $"Changed raised after every save ({raised})");
    }

    static void NoOpsDontSave(string root)
    {
        var ledger = new SessionLedger(root);
        ledger.Begin("s");
        string file = SyncPaths.Absolute(root, SessionLedger.FileName);
        var stamp = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, stamp);
        int raised = 0;
        ledger.Changed += () => raised++;
        ledger.ClearProgress("absent");
        ledger.ClearFailures("absent");
        var released = ledger.ReleaseHold("absent");
        ledger.SetProgress(Array.Empty<string>(), "n");
        ledger.Prune(Array.Empty<string>());   // nothing to drop
        bool quiet = raised == 0 && released == null && File.GetLastWriteTimeUtc(file) == stamp;
        ledger.SetProgress(new[] { "a" }, "n");
        bool oneRaise = raised == 1 && File.GetLastWriteTimeUtc(file) != stamp;
        ledger.ClearProgress("a");
        Check(quiet && oneRaise && raised == 2, $"no-op changes neither save nor raise Changed; real ones do ({raised})");
    }

    static void CorruptFileMovedAside(string root)
    {
        string file = SyncPaths.Absolute(root, SessionLedger.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file + ".corrupt", "older garbage");
        const string garbage = "{ not json at all";
        File.WriteAllText(file, garbage);
        var ledger = new SessionLedger(root);
        bool empty = !ledger.IsActive && ledger.StartCommit == null && ledger.History().Count == 0;
        bool aside = File.Exists(file + ".corrupt") && File.ReadAllText(file + ".corrupt") == garbage && !File.Exists(file);
        ledger.Begin("s");   // the next save mustn't touch the corrupt copy
        Check(empty && aside && File.ReadAllText(file + ".corrupt") == garbage && new SessionLedger(root).StartCommit == "s"
              && !File.Exists(file + ".tmp"),
            "corrupt session.json loads empty and is kept as session.json.corrupt");
    }

    // A session.json that can't be read right now (locked) isn't an empty session: its history and holds aren't saved over.
    static void LockedFileIsNotOverwritten(string root)
    {
        string file = SyncPaths.Absolute(root, SessionLedger.FileName);
        var first = new SessionLedger(root);
        first.Begin("abc");
        first.RecordSettled("a.pcode", null, "c1", TicketOutcome.Accepted, 1);
        first.SetHold("b.pcode", SampleHold());
        string before = File.ReadAllText(file);
        SessionLedger ledger;
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            ledger = new SessionLedger(root);
        Check(ledger.IsReadOnly && !ledger.IsActive, "locked session.json: the ledger is read-only for this load (and empty)");
        ledger.Begin("other"); // the lock is gone: a save would go through
        ledger.RecordFailure("c.pcode");
        ledger.End();
        Check(File.ReadAllText(file) == before && !File.Exists(file + ".corrupt") && !File.Exists(file + ".tmp"),
            "locked session.json: nothing is saved over it, and it isn't moved aside");
        var reloaded = new SessionLedger(root);
        Check(!reloaded.IsReadOnly && reloaded.StartCommit == "abc" && reloaded.History().Count == 1 && reloaded.HoldFor("b.pcode") != null,
            "locked session.json: the next load has the history and holds it had");

        var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var release = Task.Run(async () => { await Task.Delay(150); held.Dispose(); });
        var patient = new SessionLedger(root);
        release.Wait();
        Check(!patient.IsReadOnly && patient.StartCommit == "abc", "briefly locked session.json: read on a retry");
    }

    static void RepositoryReads(string root)
    {
        var repo = new SessionRepository(root);
        repo.Ensure();
        byte[] bytes = Encoding.UTF8.GetBytes("hello\r\nworld");
        File.WriteAllBytes(Path.Combine(root, "x.txt"), bytes);
        repo.CommitBaseline("baseline");
        string? head = repo.BaselineId;
        Check(head != null && repo.ContentAt(head, "x.txt") is { } got && got.SequenceEqual(bytes)
              && repo.ContentAt(head, "missing.txt") == null,
            "repository reads: ContentAt");
    }

    static void ChangeKinds(string root)
    {
        var repo = new SessionRepository(root);
        repo.Ensure();
        File.WriteAllText(Path.Combine(root, "keep.txt"), "k");
        repo.CommitBaseline("start");
        string c0 = repo.BaselineId!;
        File.WriteAllText(Path.Combine(root, "changed.txt"), "one");
        File.WriteAllText(Path.Combine(root, "deleted.txt"), "d");
        repo.CommitBaseline("before");
        string c1 = repo.BaselineId!;
        File.WriteAllText(Path.Combine(root, "changed.txt"), "two");
        File.Delete(Path.Combine(root, "deleted.txt"));
        File.WriteAllText(Path.Combine(root, "new.txt"), "n");
        repo.CommitBaseline("after");
        string c2 = repo.BaselineId!;

        var ledger = new SessionLedger(root);
        ledger.RecordSettled("new.txt", c1, c2, TicketOutcome.Accepted, 1);
        ledger.RecordSettled("changed.txt", c1, c2, TicketOutcome.Accepted, 1);
        ledger.RecordSettled("deleted.txt", c1, c2, TicketOutcome.Accepted, 1);
        ledger.RecordSettled("keep.txt", null, c2, TicketOutcome.Accepted, 1);   // no before commit: new
        var kinds = ledger.History().ToDictionary(e => e.Path, e => SessionLedger.ChangeKind(repo, e));
        Check(kinds["new.txt"] == FileChange.Added && kinds["changed.txt"] == FileChange.Modified && kinds["deleted.txt"] == FileChange.Deleted
              && kinds["keep.txt"] == FileChange.Added && c0 != c1,
            "ChangeKind new/changed/deleted");
    }
}
