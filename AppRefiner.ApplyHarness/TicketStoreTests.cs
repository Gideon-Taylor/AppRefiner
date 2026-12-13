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
}
