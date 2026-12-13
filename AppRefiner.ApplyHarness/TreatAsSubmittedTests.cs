using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Connector;
using AppRefiner.ProjectSync;
using System.Reflection;

// Files that arrive by zip import, or that the developer treats as submitted, get a ticket so review can apply them.
static class TreatAsSubmittedTests
{
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    public static int Run()
    {
        fails = 0;
        Console.WriteLine("==== TreatAsSubmittedTests");
        WithRoot(MakesFilesSubmitted);
        WithRoot(ImportOrigin);
        WithRoot(BusyFileSkipped);
        PlanFailedIsRefused();
        return fails;
    }

    static void WithRoot(Action<string> test)
    {
        string root = Path.Combine(Path.GetTempPath(), "ar-treat-" + Guid.NewGuid().ToString("N"));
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

    static void MakesFilesSubmitted(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        Write(root, B, "two");
        var ticket = SubmissionGate.TreatAsSubmitted(session.Tickets, root, new[] { A, B }, TicketOrigin.Developer,
            "Treated as submitted by the developer");
        Check(SubmissionGate.Evaluate(session, A) == Submission.Submitted
              && SubmissionGate.Evaluate(session, B) == Submission.Submitted
              && ticket.Origin == TicketOrigin.Developer && ticket.Files.Count == 2,
            "treat as submitted makes files Submitted, with ticket origin Developer");
    }

    static void ImportOrigin(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        SubmissionGate.TreatAsSubmitted(session.Tickets, root, new[] { A }, TicketOrigin.Import, "Imported from x.zip");
        Check(session.Tickets.LatestFor(A) is { } latest && latest.Ticket.Origin == TicketOrigin.Import
              && latest.Ticket.Summary == "Imported from x.zip",
            "import origin: LatestFor gives a ticket with origin Import");
    }

    static void BusyFileSkipped(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        Write(root, B, "two");
        Ticket ticket;
        using (new FileStream(SyncPaths.Absolute(root, B), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            ticket = SubmissionGate.TreatAsSubmitted(session.Tickets, root, new[] { A, B }, TicketOrigin.Developer, "s");
        Check(ticket.Files.Count == 1 && ticket.Files[0].Path.Replace('\\', '/') == A
              && SubmissionGate.Evaluate(session, B) == Submission.NotSubmitted,
            "busy file skipped: a held-open file isn't in the ticket");
    }

    // The planner's catch-all turns any other planning failure into an Other item with no program and no plan, which no
    // check looks at: submit_changes refuses it (PlanFailed), but not a legitimate Other item such as a .docs/ note.
    static void PlanFailedIsRefused()
    {
        var rule = typeof(ConnectorTools).GetMethod("PlanFailedItem", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (rule == null) { Check(false, "ConnectorTools.PlanFailedItem exists"); return; }
        var note = new ReviewItem(new ChangedFile(".docs/notes.md", FileChange.Modified), ReviewCategory.Other)
            { Reason = "Definition files are for reference: make this change in App Designer, then mark it done." };
        var failed = new ReviewItem(new ChangedFile("b.pcode", FileChange.Modified), ReviewCategory.Other)
            { PlanFailed = true, PlanError = "boom", Reason = "Couldn't check this change: boom" };
        Check((rule.Invoke(null, new object[] { new[] { note, failed } }) as ReviewItem)?.Path == "b.pcode"
              && rule.Invoke(null, new object[] { new[] { note } }) == null,
            "a file the planner couldn't check (PlanFailed) is the one submit_changes refuses; a .docs/ note isn't");

        var why = typeof(ConnectorTools).GetMethod("CouldNotCheck", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        var refusal = why?.Invoke(null, new object[] { failed }) as System.Text.Json.Nodes.JsonObject;
        Check(refusal?["submitted"]?.GetValue<bool>() == false
              && refusal?["why"]?.ToString() == "AppRefiner couldn't check b.pcode (boom); fix it or submit it again.",
            "the refusal names the file and the reason: " + refusal?["why"]);
    }
}
