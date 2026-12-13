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
        WithRoot(NothingHashedNoTicket);
        WithRoot(ImportTicketsAlreadyThere);
        WithRoot(AlreadyThereAtCurrentBaselineNotTicketed);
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
              && ticket?.Origin == TicketOrigin.Developer && ticket != null && ticket.Files.Count == 2,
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
        Ticket? ticket;
        using (new FileStream(SyncPaths.Absolute(root, B), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            ticket = SubmissionGate.TreatAsSubmitted(session.Tickets, root, new[] { A, B }, TicketOrigin.Developer, "s");
        Check(ticket != null && ticket.Files.Count == 1 && ticket.Files[0].Path.Replace('\\', '/') == A
              && SubmissionGate.Evaluate(session, B) == Submission.NotSubmitted,
            "busy file skipped: a held-open file isn't in the ticket");
    }

    static void NothingHashedNoTicket(string root)
    {
        var session = Session(root);
        Write(root, A, "one");
        Ticket? busy;
        using (new FileStream(SyncPaths.Absolute(root, A), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            busy = SubmissionGate.TreatAsSubmitted(session.Tickets, root, new[] { A }, TicketOrigin.Developer, "s");
        var none = SubmissionGate.TreatAsSubmitted(session.Tickets, root, Array.Empty<string>(), TicketOrigin.Import, "s");
        Check(busy == null && none == null && session.Tickets.LatestFor(A) == null,
            "no file could be hashed (all busy, or none given): no ticket is created");
    }

    // Already in the folder from an earlier import: ticketed unless an open ticket already holds it as it is now.
    // Imported ones always are; conflicts never.
    static void ImportTicketsAlreadyThere(string root)
    {
        const string C = "app_packages/ZZ_P/C.pcode", D = "app_packages/ZZ_P/D.pcode", E = "app_packages/ZZ_P/E.pcode";
        var session = Session(root);
        Write(root, A, "imported");
        Write(root, B, "already, no ticket");
        Write(root, C, "already, ticketed");
        Write(root, D, "already, ticket for older content");
        Write(root, E, "conflict");
        session.Tickets.Create("earlier", new[] { (C, ReviewState.HashOf(root, C)), (D, "stale") }, TicketOrigin.Import);
        var plan = new ImportPlan { ZipPath = "x.zip", Marker = new ExportMarker(), Prefix = "" };
        plan.Files.Add(new ImportedFile(A, FileChange.Modified, null));
        plan.Files.Add(new ImportedFile(E, FileChange.Modified, "changed in the folder since the export (an unreviewed change)"));
        plan.AlreadyThereFiles.AddRange(new[] { B, C, D });
        plan.AlreadyTherePending.AddRange(new[] { B, C, D });
        var paths = SubmissionGate.ImportPathsToTicket(plan, session.Tickets, root);
        Check(paths.OrderBy(p => p).SequenceEqual(new[] { A, B, D }),
            "import tickets imported files and AlreadyThere files without a matching open ticket, not matched ones or conflicts: "
            + string.Join(", ", paths));
        Check(plan.AlreadyThere == 3, "AlreadyThere counts the AlreadyThere files");
    }

    // An earlier import of the zip, then one of its files applied and saved identically (the baseline moved to it): the
    // file still equals the zip (AlreadyThere) but is no longer a change, so a ticket for it would never be settled.
    static void AlreadyThereAtCurrentBaselineNotTicketed(string root)
    {
        var repo = new SessionRepository(root);
        repo.Ensure();
        Write(root, A, "v1");
        Write(root, B, "v1");
        repo.CommitBaseline("baseline");
        string exported = repo.BaselineId!;
        // The zip the agent sent back: both files changed.
        string zipPath = Path.Combine(root, "..", Path.GetFileName(root) + ".zip");
        using (var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            foreach (var (path, text) in new[] { (A, "v2"), (B, "v2") })
                using (var w = new StreamWriter(zip.CreateEntry(path).Open())) w.Write(text);
            using (var w = new StreamWriter(zip.CreateEntry(SessionTransfer.MarkerFile).Open()))
                w.Write(System.Text.Json.JsonSerializer.Serialize(new ExportMarker { Project = "P", Database = "DB", Oprid = "OP", Baseline = exported }));
        }
        try
        {
            // Imported before: both are v2 here. B was applied and saved since: the baseline has it.
            Write(root, A, "v2");
            Write(root, B, "v2");
            repo.CommitPaths(new[] { B }, "B saved in App Designer");
            var plan = SessionTransfer.Plan(root, zipPath, "P", "DB", "OP");
            var paths = SubmissionGate.ImportPathsToTicket(plan, new TicketStore(root), root);
            Check(plan.AlreadyThere == 2 && paths.SequenceEqual(new[] { A }),
                "AlreadyThere, equal to the current baseline: not ticketed (still pending: ticketed): " + string.Join(", ", paths));
        }
        finally { File.Delete(zipPath); }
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
