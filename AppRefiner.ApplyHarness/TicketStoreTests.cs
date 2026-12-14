using AppRefiner.CodeAssist;
using AppRefiner.ProjectSync;
using System.Diagnostics;

// Tickets record each submitted file's hash and origin; a Returned file is reported to the agent on its own.
static class TicketStoreTests
{
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    public static int Run()
    {
        fails = 0;
        Console.WriteLine("==== TicketStoreTests");
        WithRoot(CreateStoresHashAndOrigin);
        WithRoot(ResubmitSupersedes);
        WithRoot(ReturnedReportedPerFile);
        WithRoot(ReturnedCountsTowardClosing);
        WithRoot(OldTicketsLoad);
        WithRoot(NonAgentNotReported);
        WithRoot(ReturnedWakesWaiter);
        WithRoot(ClosingMarksReturnedReported);
        WithRoot(MarkFilesReportedMarksReturned);
        WithRoot(MarkReportedMarksReturned);
        WithRoot(TakeReturnedForTakesOnce);
        WithRoot(CorruptFileMovedAsideIdsNotReused);
        WithRoot(TruncatedFileKeepsIdsAboveTheLedgers);
        WithRoot(MissingFileStartsAboveTheLedgers);
        WithRoot(LockedFileIsNotOverwritten);
        WithRoot(SaveIsAtomic);
        return fails;
    }

    static void WithRoot(Action<string> test)
    {
        string root = Path.Combine(Path.GetTempPath(), "ar-tickets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { test(root); }
        catch (Exception ex) { Check(false, $"{test.Method.Name} threw {ex.GetType().Name}: {ex.Message}"); }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    static void CreateStoresHashAndOrigin(string root)
    {
        var store = new TicketStore(root);
        store.Create("s", new[] { ("a.pcode", "h1") }, TicketOrigin.Import);
        var latest = store.LatestFor("a.pcode");
        Check(latest is { } l && l.File.Sha256 == "h1" && l.Ticket.Origin == TicketOrigin.Import, "create stores hash and origin");
    }

    static void ResubmitSupersedes(string root)
    {
        var store = new TicketStore(root);
        var first = store.Create("one", new[] { ("a.pcode", "h1") });
        var second = store.Create("two", new[] { ("a.pcode", "h2") });
        Check(first.Files[0].Outcome == TicketOutcome.Superseded
              && store.LatestFor("a.pcode")?.File.Sha256 == "h2"
              && store.OpenFor("a.pcode")?.Id == second.Id,
            "resubmit supersedes");
    }

    static void ReturnedReportedPerFile(string root)
    {
        var store = new TicketStore(root);
        var ticket = store.Create("s", new[] { ("a.pcode", "ha"), ("b.pcode", "hb") });
        store.Settle("a.pcode", TicketOutcome.Returned, "err");
        var taken = store.TakeReturnedUnreported();
        var again = store.TakeReturnedUnreported();
        Check(store.Get(ticket.Id)!.IsOpen
              && taken.Count == 1 && taken[0].TicketId == ticket.Id && taken[0].File.Path == "a.pcode" && taken[0].File.Detail == "err"
              && again.Count == 0,
            "returned reported per file while ticket open");
    }

    static void ReturnedCountsTowardClosing(string root)
    {
        var store = new TicketStore(root);
        var ticket = store.Create("s", new[] { ("a.pcode", "ha"), ("b.pcode", "hb") });
        store.Settle("a.pcode", TicketOutcome.Returned, "err");
        store.Settle("b.pcode", TicketOutcome.Accepted, "saved");
        Check(!store.Get(ticket.Id)!.IsOpen, "returned counts toward closing");
    }

    static string TicketsFile(string root)
    {
        string path = SyncPaths.Absolute(root, TicketStore.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    // A tickets.json that doesn't parse is kept (moved aside), and ids it mentions aren't handed out again.
    static void CorruptFileMovedAsideIdsNotReused(string root)
    {
        string file = TicketsFile(root);
        File.WriteAllText(file + ".corrupt", "older garbage");
        // Cut off mid-write, as an in-place save that crashed left it.
        const string garbage = "{\n  \"NextId\": 9,\n  \"Tickets\": [\n    {\n      \"Id\": 7,\n      \"Summary\": \"cut o";
        File.WriteAllText(file, garbage);
        var store = new TicketStore(root);
        Check(!store.IsReadOnly && store.List().Open.Count == 0, "corrupt tickets.json: loads empty, and can be saved");
        Check(File.Exists(file + ".corrupt") && File.ReadAllText(file + ".corrupt") == garbage && !File.Exists(file),
            "corrupt tickets.json: moved aside to tickets.json.corrupt (replacing an older one)");
        var ticket = store.Create("s", new[] { ("a.pcode", "h") });
        Check(ticket.Id == 9, $"corrupt tickets.json: ids carry on above what the file had (NextId 9; got {ticket.Id})");
        Check(File.ReadAllText(file + ".corrupt") == garbage && new TicketStore(root).Get(9) != null, "corrupt tickets.json: the next save doesn't touch the corrupt copy");
    }

    // Nothing of NextId survived: ids seen in the file, and the ticket ids the session's history refers to, aren't reused.
    static void TruncatedFileKeepsIdsAboveTheLedgers(string root)
    {
        string file = TicketsFile(root);
        File.WriteAllText(file, "{\n  \"Tickets\": [\n    {\n      \"Id\": 4,\n      \"Summary\": \"x\" },\n    {\n      \"Id\": 5,\n   ");
        var first = new TicketStore(root).Create("s", new[] { ("a.pcode", "h") });
        Check(first.Id == 6, $"truncated tickets.json: the next id is above every id seen in it ({first.Id})");

        File.WriteAllText(file, "not json");
        var ledger = new SessionLedger(root);
        ledger.Begin("abc");
        ledger.RecordSettled("a.pcode", null, "c1", TicketOutcome.Accepted, 12);
        ledger.RecordSettled("b.pcode", null, "c1", TicketOutcome.Accepted, 3);
        ledger.RecordSettled("a.pcode", "c1", "c2", TicketOutcome.Accepted, 14); // 12 moves into Earlier
        var second = new TicketStore(root).Create("s", new[] { ("a.pcode", "h") });
        Check(second.Id == 15, $"unreadable tickets.json: the next id is above every ticket id the session's history refers to ({second.Id})");
    }

    static void MissingFileStartsAboveTheLedgers(string root)
    {
        Check(new TicketStore(root).Create("s", new[] { ("a.pcode", "h") }).Id == 1, "no tickets.json, no history: ids start at 1");
        File.Delete(TicketsFile(root));
        var ledger = new SessionLedger(root);
        ledger.Begin("abc");
        ledger.RecordSettled("a.pcode", null, "c1", TicketOutcome.Accepted, 8);
        Check(new TicketStore(root).Create("s", new[] { ("a.pcode", "h") }).Id == 9, "tickets.json gone, history refers to ticket 8: ids start at 9");
    }

    // A file that can't be read right now (locked) isn't a file that is empty: nothing is saved over it.
    static void LockedFileIsNotOverwritten(string root)
    {
        string file = TicketsFile(root);
        new TicketStore(root).Create("kept", new[] { ("a.pcode", "h") });
        string before = File.ReadAllText(file);
        TicketStore store;
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            store = new TicketStore(root);
        Check(store.IsReadOnly, "locked tickets.json: the store is read-only for this load");
        var ticket = store.Create("new", new[] { ("b.pcode", "h") }); // the lock is gone: a save would go through
        store.Settle("b.pcode", TicketOutcome.Declined, "no");
        Check(File.ReadAllText(file) == before && !File.Exists(file + ".corrupt") && !File.Exists(file + ".tmp"),
            "locked tickets.json: nothing is saved over it, and it isn't moved aside");
        Check(ticket.Id >= 1 && store.Get(ticket.Id) != null, "locked tickets.json: the store still works in memory");
        var reloaded = new TicketStore(root);
        Check(!reloaded.IsReadOnly && reloaded.OpenFor("a.pcode")?.Summary == "kept", "locked tickets.json: the next load has the tickets it had");

        // Briefly locked (another AppRefiner saving it): read on a retry, nothing lost.
        var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var release = Task.Run(async () => { await Task.Delay(150); held.Dispose(); });
        var patient = new TicketStore(root);
        release.Wait();
        Check(!patient.IsReadOnly && patient.OpenFor("a.pcode")?.Summary == "kept", "briefly locked tickets.json: read on a retry");
    }

    // Saved to a file beside it, then swapped in: nobody ever sees half a file, and a crash mid-write leaves the old one whole.
    static void SaveIsAtomic(string root)
    {
        string file = TicketsFile(root);
        var store = new TicketStore(root);
        store.Create("one", new[] { ("a.pcode", "h") });
        string old = File.ReadAllText(file);
        // The file is never written in place: a reader that has it open (and would let a writer in) reads the whole old
        // content, whatever is saved meanwhile. That save can't be swapped in while the reader is there; the next one is.
        using (var reader = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            store.Create("two", new[] { ("b.pcode", "h") });
            using var text = new StreamReader(reader);
            Check(text.ReadToEnd() == old, "atomic save: a reader that had tickets.json open still reads the whole old file");
        }
        Check(File.ReadAllText(file) == old, "atomic save: a save that couldn't be swapped in left the old file whole");
        store.Create("two and a half", new[] { ("b2.pcode", "h") });
        var reloaded = new TicketStore(root);
        Check(reloaded.OpenFor("b.pcode")?.Summary == "two" && reloaded.OpenFor("b2.pcode") != null, "atomic save: the next save is in place, with what the blocked one had");
        Check(!File.Exists(file + ".tmp"), "atomic save: no temporary file is left");
        // A temporary file left by a crash mid-write is no obstacle, and is never read as the tickets.
        File.WriteAllText(file + ".tmp", "{ half a fi");
        store.Create("three", new[] { ("c.pcode", "h") });
        Check(new TicketStore(root).OpenFor("c.pcode")?.Summary == "three" && !File.Exists(file + ".tmp"), "atomic save: a leftover temporary file is replaced");
    }

    static void OldTicketsLoad(string root)
    {
        string path = SyncPaths.Absolute(root, TicketStore.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
            {
              "NextId": 2,
              "Tickets": [
                {
                  "Id": 1,
                  "Summary": "old",
                  "SubmittedUtc": "2026-12-01T10:00:00Z",
                  "ClosedUtc": null,
                  "Files": [ { "Path": "a.pcode" } ],
                  "Request": null,
                  "Reported": false
                }
              ]
            }
            """);
        var store = new TicketStore(root);
        var latest = store.LatestFor("a.pcode");
        Check(latest is { } l && l.File.Sha256 == null && l.Ticket.Origin == TicketOrigin.Agent,
            "old tickets.json loads, no hash -> not submitted");
    }

    static void NonAgentNotReported(string root)
    {
        var store = new TicketStore(root);
        var imported = store.Create("Imported from x.zip", new[] { ("a.pcode", "ha") }, TicketOrigin.Import);
        var treated = store.Create("Treated as submitted", new[] { ("b.pcode", "hb") }, TicketOrigin.Developer);
        store.Settle("a.pcode", TicketOutcome.Returned, "err");
        store.Settle("b.pcode", TicketOutcome.Accepted, "saved");
        var closed = store.TakeClosedUnreported();
        var returned = store.TakeReturnedUnreported();
        Check(imported.Reported && treated.Reported && imported.Files.All(f => f.Reported) && treated.Files.All(f => f.Reported)
              && closed.Count == 0 && returned.Count == 0,
            "non-agent ticket not reported");
    }

    static void ReturnedWakesWaiter(string root)
    {
        var store = new TicketStore(root);
        var ticket = store.Create("s", new[] { ("a.pcode", "ha"), ("b.pcode", "hb") });
        var clock = Stopwatch.StartNew();
        var wait = store.WaitAsync(ticket.Id, TimeSpan.FromSeconds(5), CancellationToken.None);
        Task.Delay(100).ContinueWith(_ => store.Settle("a.pcode", TicketOutcome.Returned, "err"));
        var answered = wait.GetAwaiter().GetResult();
        Check(clock.Elapsed < TimeSpan.FromSeconds(1) && answered.IsOpen && answered.AnyReturned && answered.IsAnswered,
            $"returned wakes the waiter ({clock.ElapsedMilliseconds} ms)");
    }

    static void ClosingMarksReturnedReported(string root)
    {
        var store = new TicketStore(root);
        store.Create("s", new[] { ("a.pcode", "ha"), ("b.pcode", "hb") });
        store.Settle("a.pcode", TicketOutcome.Returned, "err");
        store.Settle("b.pcode", TicketOutcome.Accepted, "saved");
        var closed = store.TakeClosedUnreported();
        Check(closed.Count == 1 && store.TakeReturnedUnreported().Count == 0, "closing marks returned files reported");
    }

    static void MarkFilesReportedMarksReturned(string root)
    {
        var store = new TicketStore(root);
        var ticket = store.Create("s", new[] { ("a.pcode", "ha"), ("b.pcode", "hb") });
        var other = store.Create("t", new[] { ("c.pcode", "hc"), ("d.pcode", "hd") });
        store.Settle("a.pcode", TicketOutcome.Returned, "err");
        store.Settle("c.pcode", TicketOutcome.Returned, "err2");
        store.MarkFilesReported(ticket.Id);
        var left = store.TakeReturnedUnreported();
        Check(ticket.IsOpen && !ticket.Reported && left.Count == 1 && left[0].TicketId == other.Id && left[0].File.Path == "c.pcode",
            "MarkFilesReported marks that ticket's returned files reported (the ticket stays open and unreported; other tickets' aren't touched)");
        Check(new TicketStore(root).TakeReturnedUnreported().Count == 0, "MarkFilesReported is saved");
    }

    static void MarkReportedMarksReturned(string root)
    {
        var store = new TicketStore(root);
        var ticket = store.Create("s", new[] { ("a.pcode", "ha"), ("b.pcode", "hb") });
        store.Settle("a.pcode", TicketOutcome.Returned, "err");
        store.MarkReported(ticket.Id);
        Check(!ticket.Reported && store.TakeReturnedUnreported().Count == 1, "MarkReported leaves an open ticket (and its returned files) alone");
        var closing = store.Create("t", new[] { ("c.pcode", "hc") });
        store.Settle("c.pcode", TicketOutcome.Returned, "err");
        store.MarkReported(closing.Id);
        Check(closing.Reported && store.TakeClosedUnreported().Count == 0 && store.TakeReturnedUnreported().Count == 0,
            "MarkReported on a closed ticket marks its returned files reported too");
    }

    static void TakeReturnedForTakesOnce(string root)
    {
        var store = new TicketStore(root);
        var ticket = store.Create("s", new[] { ("a.pcode", "ha"), ("b.pcode", "hb") });
        var other = store.Create("t", new[] { ("c.pcode", "hc"), ("d.pcode", "hd") });
        store.Settle("a.pcode", TicketOutcome.Returned, "err");
        store.Settle("c.pcode", TicketOutcome.Returned, "err2");
        var mine = store.TakeReturnedFor(ticket.Id);
        var again = store.TakeReturnedFor(ticket.Id);
        var rest = store.TakeReturnedUnreported();
        Check(mine.Count == 1 && mine[0].Path == "a.pcode" && again.Count == 0 && rest.Count == 1 && rest[0].TicketId == other.Id,
            "TakeReturnedFor takes one ticket's returned files, once");
        store.Settle("d.pcode", TicketOutcome.Returned, "err3");
        Check(store.TakeReturnedUnreported().Count == 1 && store.TakeReturnedFor(other.Id).Count == 0,
            "a return another call already took isn't taken again for its ticket");
    }
}
