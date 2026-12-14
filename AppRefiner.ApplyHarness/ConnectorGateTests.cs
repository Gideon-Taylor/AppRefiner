using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Connector;
using AppRefiner.ProjectSync;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;

// The agent's side of submit gating: report_progress, submit_changes (held files, hand-off to the developer with
// developerFix, hashes, returned files) and returnedFiles on every result. No App Designer, no database.
static class ConnectorGateTests
{
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    const string Doc = ".docs/x.md";
    const string Doc2 = ".docs/y.md";
    const string Bad = "app_packages/ZZ_P/Bad.pcode";
    const string BadText = "class Bad\n   method Run(;;;\nend-class\n";
    const string GoodText = "class Bad\n   method Run();\nend-class;\n\nmethod Run\nend-method;\n";

    public static int Run()
    {
        fails = 0;
        Console.WriteLine("==== ConnectorGateTests");
        var wait = SubmitWait;
        try
        {
            SubmitWait = TimeSpan.FromMilliseconds(200);
            WithSession(ReportProgressRecords);
            WithSession(ReportProgressRefusesLongNote);
            WithSession(SubmitClearsProgressAndStoresHash);
            WithSession(HeldByDeveloperRefuses);
            WithSession(ErrorsPointAtDeveloperFix);
            WithSession(DeveloperFixHoldsAndReturns);
            WithSession(DeveloperFixHoldsOnlyFailingFiles);
            WithSession(DeveloperFixIgnoredWhenNothingFails);
            WithSession(ResubmitReleasesHandOff);
            WithSession(ReturnedFilesRideOnNextCall);
            WithSession(ReturnedWakesSubmit);
            WithSession(ListTicketsMarksReturnedReported);
            WithSession(BusyFileRefused);
            WithSession(HandOffHoldsOnlyTheHandedContent);
            WithSession(FormatSqlSaysToSubmitAgain);
            WithSession(LayoutPageSaysToSubmitAgain);
            WithSession(HeldFileIsNotToldToSubmitAgain);
            WithSession(SubmitResultSaysOnlySubmittedFilesApply);
            WithSession(ProgressReminderShownOncePerFile);
            WithSession(ProgressReminderSkipsNotedAndSubmitted);
            WithSession(ProgressReminderListsAtMostTen);
            ProgressReminderTools();
            BeingWrittenIsRefused();
            Protocol();
        }
        finally { SubmitWait = wait; }
        return fails;
    }

    // ---- internals, by reflection (the harness has no InternalsVisibleTo)

    static readonly PropertyInfo SubmitWaitProperty =
        typeof(ConnectorTools).GetProperty("SubmitWait", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

    static TimeSpan SubmitWait
    {
        get => (TimeSpan)SubmitWaitProperty.GetValue(null)!;
        set => SubmitWaitProperty.SetValue(null, value);
    }

    static JsonObject News(CodeAssistSession session)
    {
        var result = new JsonObject();
        typeof(ConnectorDispatcher).GetMethod("AttachSessionNews", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(null, new object[] { session, result });
        return result;
    }

    // ---- fixture

    static void WithSession(Action<CodeAssistSession, ConnectorTools> test)
    {
        string root = Path.Combine(Path.GetTempPath(), "ar-cgate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var session = new CodeAssistSession(root, "ZZ_CG", null!);
            session.Repository.Ensure();
            Write(root, "readme.txt", "baseline");
            session.Repository.CommitBaseline("baseline");
            Write(root, Doc, "notes");
            test(session, new ConnectorTools());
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

    static void Write(string root, string path, string text)
    {
        string full = SyncPaths.Absolute(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    static JsonObject Submit(ConnectorTools tools, CodeAssistSession session, string? developerFix, params string[] files) =>
        tools.SubmitChangesAsync(session, files, "what and why", developerFix, CancellationToken.None).GetAwaiter().GetResult();

    static bool Has(JsonNode? array, string value) => array is JsonArray a && a.Any(n => n?.ToString() == value);

    // ---- report_progress

    static void ReportProgressRecords(CodeAssistSession session, ConnectorTools tools)
    {
        var result = tools.ReportProgressAsync(session, new[] { "a.md", Path.Combine(session.Root, "b.md") }, "  doing a  ", CancellationToken.None)
            .GetAwaiter().GetResult();
        Check(session.Ledger.ProgressFor("a.md")?.Note == "doing a" && session.Ledger.ProgressFor("b.md")?.Note == "doing a"
              && result["recorded"]?.GetValue<int>() == 2,
            "report_progress records the note (trimmed, paths made relative)");
    }

    static void ReportProgressRefusesLongNote(CodeAssistSession session, ConnectorTools tools)
    {
        string? kind = null;
        try { tools.ReportProgressAsync(session, new[] { "a.md" }, new string('x', 201), CancellationToken.None).GetAwaiter().GetResult(); }
        catch (ConnectorRefusal refusal) { kind = refusal.Kind; }
        Check(kind == ConnectorProtocol.ErrorInvalid && session.Ledger.ProgressFor("a.md") == null, "report_progress refuses a long note");
        tools.ReportProgressAsync(session, new[] { "a.md" }, new string('x', 200), CancellationToken.None).GetAwaiter().GetResult();
        Check(session.Ledger.ProgressFor("a.md") != null, "report_progress takes a 200 character note");
    }

    // ---- submit_changes

    static void SubmitClearsProgressAndStoresHash(CodeAssistSession session, ConnectorTools tools)
    {
        session.Ledger.SetProgress(new[] { Doc }, "writing notes");
        var result = Submit(tools, session, null, Doc);
        var latest = session.Tickets.LatestFor(Doc);
        Check(result["submitted"]?.GetValue<bool>() == true && latest is { } l && l.File.Sha256 == ReviewState.HashOf(session.Root, Doc)
              && l.Ticket.Origin == TicketOrigin.Agent && session.Ledger.ProgressFor(Doc) == null,
            "submit clears progress and stores hash");
        Check(result["state"]?.ToString() == "waiting for the developer" && (result["note"]?.ToString() ?? "").Contains("hasn't answered"),
            "submit: unanswered after the wait, the ticket is waiting for the developer");
        Check(SubmissionGate.Evaluate(session, Doc) == Submission.Submitted, "submit: the file counts as submitted");
    }

    static void HeldByDeveloperRefuses(CodeAssistSession session, ConnectorTools tools)
    {
        session.Ledger.SetHold(Doc, new SessionLedger.Hold("x", null, DateTime.UtcNow, false));
        var result = Submit(tools, session, null, Doc);
        Check(result["submitted"]?.GetValue<bool>() == false
              && (result["why"]?.ToString() ?? "").Contains($"The developer is fixing {Doc} in App Designer")
              && session.Tickets.LatestFor(Doc) == null,
            "held by developer refuses submit: " + result["why"]);
    }

    static void ErrorsPointAtDeveloperFix(CodeAssistSession session, ConnectorTools tools)
    {
        Write(session.Root, Bad, BadText);
        var result = Submit(tools, session, null, Bad);
        Check(result["submitted"]?.GetValue<bool>() == false && (result["why"]?.ToString() ?? "").Contains("submit it again with developerFix")
              && session.Tickets.LatestFor(Bad) == null && session.Ledger.HoldFor(Bad) == null,
            "errors without developerFix refuse, and the refusal says developerFix: " + result["why"]);
        string? kind = null;
        try { Submit(tools, session, new string('x', 1001), Bad); }
        catch (ConnectorRefusal refusal) { kind = refusal.Kind; }
        Check(kind == ConnectorProtocol.ErrorInvalid, "developerFix over 1000 characters is refused");
    }

    static void DeveloperFixHoldsAndReturns(CodeAssistSession session, ConnectorTools tools)
    {
        Write(session.Root, Bad, BadText);
        SubmitWait = TimeSpan.FromSeconds(20);
        var clock = Stopwatch.StartNew();
        JsonObject result;
        try { result = Submit(tools, session, " I tried x and y ", Bad); }
        finally { SubmitWait = TimeSpan.FromMilliseconds(200); }
        var hold = session.Ledger.HoldFor(Bad);
        Check(result["submitted"]?.GetValue<bool>() == true && Has(result["handedToDeveloper"], Bad)
              && hold is { HandedOffByAgent: true, Reason: "I tried x and y" } && hold.AgentText == BadText
              && clock.Elapsed < TimeSpan.FromSeconds(10),
            $"developerFix holds and returns immediately ({clock.ElapsedMilliseconds} ms)");
        Check(session.Tickets.OpenFor(Bad) is { Origin: TicketOrigin.Agent } ticket
              && ticket.Files[0].Sha256 == ReviewState.HashOf(session.Root, Bad)
              && SubmissionGate.Evaluate(session, Bad) == Submission.Held,
            "developerFix: a ticket holds the file's hash, and the file is held");
    }

    static void DeveloperFixHoldsOnlyFailingFiles(CodeAssistSession session, ConnectorTools tools)
    {
        Write(session.Root, Bad, BadText);
        var result = Submit(tools, session, "can't fix it", Bad, Doc);
        Check(result["submitted"]?.GetValue<bool>() == true && Has(result["handedToDeveloper"], Bad) && !Has(result["handedToDeveloper"], Doc)
              && session.Ledger.HoldFor(Bad) != null && session.Ledger.HoldFor(Doc) == null
              && SubmissionGate.Evaluate(session, Doc) == Submission.Submitted,
            "developerFix holds only the files that fail a check; the others are submitted");
    }

    static void DeveloperFixIgnoredWhenNothingFails(CodeAssistSession session, ConnectorTools tools)
    {
        var result = Submit(tools, session, "can't fix it", Doc);
        Check(result["submitted"]?.GetValue<bool>() == true && result["handedToDeveloper"] == null && session.Ledger.HoldFor(Doc) == null
              && (result["note"]?.ToString() ?? "").Contains("developerFix was ignored"),
            "developerFix with no failing file is ignored, and the note says so: " + result["note"]);
    }

    static void ResubmitReleasesHandOff(CodeAssistSession session, ConnectorTools tools)
    {
        Write(session.Root, Bad, BadText);
        Submit(tools, session, "can't fix it", Bad);
        Write(session.Root, Bad, GoodText);
        var result = Submit(tools, session, null, Bad);
        Check(result["submitted"]?.GetValue<bool>() == true && session.Ledger.HoldFor(Bad) == null
              && SubmissionGate.Evaluate(session, Bad) == Submission.Submitted,
            "resubmitting a handed-off file without developerFix releases the hold: " + (result["why"] ?? result["note"]));
    }

    // ---- returned files

    static void ReturnedFilesRideOnNextCall(CodeAssistSession session, ConnectorTools tools)
    {
        Write(session.Root, Doc2, "more");
        var submitted = Submit(tools, session, null, Doc, Doc2);
        session.Tickets.Settle(Doc, TicketOutcome.Returned, "boom");
        var first = News(session);
        var returned = first["returnedFiles"] as JsonArray;
        Check(returned is { Count: 1 } && returned[0]!["error"]?.ToString() == "boom" && returned[0]!["path"]?.ToString() == Doc
              && returned[0]!["ticket"]?.GetValue<int>() == submitted["ticket"]?.GetValue<int>(),
            "returnedFiles rides on the next call");
        Check(first["changedByAppRefiner"] is JsonArray && first["ticketsClosed"] is JsonArray { Count: 0 },
            "session news still carries changedByAppRefiner and ticketsClosed");
        Check(News(session)["returnedFiles"] == null, "returnedFiles: reported once, then omitted");
    }

    static void ReturnedWakesSubmit(CodeAssistSession session, ConnectorTools tools)
    {
        Write(session.Root, Doc2, "more");
        SubmitWait = TimeSpan.FromSeconds(20);
        var clock = Stopwatch.StartNew();
        JsonObject result;
        try
        {
            Task.Run(async () =>
            {
                while (session.Tickets.OpenFor(Doc) == null) await Task.Delay(20);
                await Task.Delay(100);
                session.Tickets.Settle(Doc, TicketOutcome.Returned, "boom");
            });
            result = Submit(tools, session, null, Doc, Doc2);
        }
        finally { SubmitWait = TimeSpan.FromMilliseconds(200); }
        string note = result["note"]?.ToString() ?? "";
        string state = result["state"]?.ToString() ?? "";
        Check(clock.Elapsed < TimeSpan.FromSeconds(10) && !note.Contains("hasn't answered") && !note.Contains("Don't change these files")
              && note.Contains(Doc) && note.Contains("boom") && note.Contains("submit") && state != "waiting for the developer" && state.Contains("sent back"),
            $"a returned file wakes submit_changes: the note says which came back and to fix and submit it again ({state}: {note})");
        var returned = result["returnedFiles"] as JsonArray;
        Check(returned is { Count: 1 } && returned[0]!["error"]?.ToString() == "boom" && returned[0]!["path"]?.ToString() == Doc,
            "a returned file wakes submit_changes: its own result carries returnedFiles");
        var news = News(session);
        Check(news["returnedFiles"] == null, "a return submit_changes reported itself isn't reported again");
        // The rest of the session news must not drop what the tool put in its result.
        var own = new JsonObject { ["returnedFiles"] = new JsonArray(new JsonObject { ["path"] = "kept" }) };
        session.Tickets.Settle(Doc2, TicketOutcome.Returned, "bang");
        var extra = session.Tickets.Create("again", new[] { (Doc, "h"), (Doc2, "h2") });
        session.Tickets.Settle(Doc, TicketOutcome.Returned, "later");
        typeof(ConnectorDispatcher).GetMethod("AttachSessionNews", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(null, new object[] { session, own });
        Check(own["returnedFiles"] is JsonArray { Count: 2 } merged && merged[0]!["path"]?.ToString() == "kept" && merged[1]!["error"]?.ToString() == "later"
              && merged[1]!["ticket"]?.GetValue<int>() == extra.Id,
            "session news adds to returnedFiles a tool already reported (a closed ticket's returns go in ticketsClosed)");
    }

    static void ListTicketsMarksReturnedReported(CodeAssistSession session, ConnectorTools tools)
    {
        Write(session.Root, Doc2, "more");
        Submit(tools, session, null, Doc, Doc2);
        session.Tickets.Settle(Doc, TicketOutcome.Returned, "boom");
        var list = tools.ListTicketsAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        string state = (list["open"] as JsonArray)?[0]?["state"]?.ToString() ?? "";
        Check(News(session)["returnedFiles"] == null && state.Contains("sent back"), $"list_tickets marks returned files reported ({state})");
    }

    static void BusyFileRefused(CodeAssistSession session, ConnectorTools tools)
    {
        JsonObject result;
        using (new FileStream(SyncPaths.Absolute(session.Root, Doc), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            result = Submit(tools, session, null, Doc);
        Check(result["submitted"]?.GetValue<bool>() == false
              && (result["why"]?.ToString() ?? "").Contains($"{Doc} changed (or is still being written) while AppRefiner checked it")
              && session.Tickets.LatestFor(Doc) == null,
            "submit_changes refuses a busy file: " + result["why"]);
    }

    // The planner turns a file that's busy while it plans into an item with BeingWritten and no program or plan, which
    // no check looks at. No file is read during planning without a database, so the lock can't be timed to land there:
    // this proves the rule submit_changes applies to the planner's items (any BeingWritten item names the refused path),
    // not the wiring after Plan. BusyFileRefused covers a file locked for the whole call (refused at the first hash).
    // format_sql rewrites the agent's file: a submitted one isn't what was submitted any more, and the result says so.
    static void FormatSqlSaysToSubmitAgain(CodeAssistSession session, ConnectorTools tools)
    {
        const string Sql = "sql/ZZ_Q.sql", Other = "sql/ZZ_OTHER.sql";
        Write(session.Root, Sql, "select a from b where c = 1");
        Write(session.Root, Other, "select x from y where z = 1");
        var ticket = session.Tickets.Create("s", new[] { (Sql, ReviewState.HashOf(session.Root, Sql)) });
        var result = tools.FormatSqlAsync(session, new[] { Sql, Other }, CancellationToken.None).GetAwaiter().GetResult();
        var files = (JsonArray)result["files"]!;
        string expected = $"{Sql} was submitted (ticket {ticket.Id}); it changed, so submit it again (submit_changes) when you're done.";
        Check(files[0]?["result"]?.ToString() == "formatted" && SubmissionGate.Evaluate(session, Sql) == Submission.ChangedSinceSubmit,
            "format_sql: a submitted file it rewrites isn't submitted any more");
        Check(files[0]?["submitAgain"]?.ToString() == expected, $"format_sql: the file's result says to submit it again ({files[0]?["submitAgain"]})");
        Check((result["note"]?.ToString() ?? "").Contains(expected), $"format_sql: the note says so too ({result["note"]})");
        Check(files[1]?["result"]?.ToString() == "formatted" && files[1]?["submitAgain"] == null, "format_sql: a file that wasn't submitted has nothing to submit again");

        // Already formatted: nothing is rewritten, so it stays submitted and nothing is said.
        var again = session.Tickets.Create("s", new[] { (Sql, ReviewState.HashOf(session.Root, Sql)) });
        result = tools.FormatSqlAsync(session, new[] { Sql }, CancellationToken.None).GetAwaiter().GetResult();
        files = (JsonArray)result["files"]!;
        Check(files[0]?["result"]?.ToString() == "already formatted" && files[0]?["submitAgain"] == null && !(result["note"]?.ToString() ?? "").Contains("submit it again")
              && SubmissionGate.Evaluate(session, Sql) == Submission.Submitted && again.IsOpen,
            "format_sql: an already formatted file stays submitted, and nothing is said");
    }

    // BF-4 item 3: submit_changes refuses a file the developer is fixing, so a tool that rewrites one mustn't say "submit it again".
    static void HeldFileIsNotToldToSubmitAgain(CodeAssistSession session, ConnectorTools tools)
    {
        const string Sql = "sql/ZZ_HELD.sql", Page = "pages/ZZ_H_PG/page.yaml", Handed = "sql/ZZ_HANDED.sql";
        Write(session.Root, Sql, "select a from b where c = 1");
        Write(session.Root, Page, "page: ZZ_H_PG\ncontrols:\n- push_button: ZZ_X_WRK.ZZ_X_BTN\n  label: Say Hello\n");
        Write(session.Root, Handed, "select a from b where c = 2");
        var ticket = session.Tickets.Create("s", new[] { (Sql, ReviewState.HashOf(session.Root, Sql)), (Page, ReviewState.HashOf(session.Root, Page)), (Handed, ReviewState.HashOf(session.Root, Handed)) });
        session.Ledger.SetHold(Sql, new SessionLedger.Hold("compile error", null, DateTime.UtcNow, false));
        session.Ledger.SetHold(Page, new SessionLedger.Hold("taken over by the developer", null, DateTime.UtcNow, false));
        session.Ledger.SetHold(Handed, new SessionLedger.Hold("couldn't fix it", "tried twice", DateTime.UtcNow, true));
        string Held(string path) => $"{path} was submitted (ticket {ticket.Id}) and has changed, but the developer is fixing it in App Designer: " +
                                    "don't submit it again (submit_changes refuses it) and don't edit it. You'll get their fix when they save.";

        var result = tools.FormatSqlAsync(session, new[] { Sql, Handed }, CancellationToken.None).GetAwaiter().GetResult();
        var files = (JsonArray)result["files"]!;
        string? note = files[0]?["submitAgain"]?.ToString();
        Check(files[0]?["result"]?.ToString() == "formatted" && note == Held(Sql), $"format_sql on a file the developer is fixing: says they're fixing it ({note})");
        Check(note != null && !note.Contains("submit it again (submit_changes) when you're done") && (result["note"]?.ToString() ?? "").Contains(Held(Sql)),
            $"format_sql on a file the developer is fixing: nothing tells the agent to submit it again ({result["note"]})");
        var refused = Submit(tools, session, null, Sql);
        Check(refused["submitted"]?.GetValue<bool>() == false && (refused["why"]?.ToString() ?? "").StartsWith("The developer is fixing " + Sql),
            "…and submit_changes does refuse it, as the note says");
        // Handed off by the agent (developerFix): submit_changes takes that file again, so the note still says to.
        Check(files[1]?["submitAgain"]?.ToString() == $"{Handed} was submitted (ticket {ticket.Id}); it changed, so submit it again (submit_changes) when you're done.",
            $"format_sql on a file the agent handed off: still says to submit it again ({files[1]?["submitAgain"]})");

        result = tools.LayoutPageAsync(session, Page, CancellationToken.None).GetAwaiter().GetResult();
        Check(result["submitAgain"]?.ToString() == Held(Page) && (result["result"]?.ToString() ?? "").EndsWith(Held(Page)),
            $"layout_page on a file the developer is fixing: says they're fixing it ({result["submitAgain"]})");
    }

    static void LayoutPageSaysToSubmitAgain(CodeAssistSession session, ConnectorTools tools)
    {
        const string Page = "pages/ZZ_X_PG/page.yaml";
        Write(session.Root, Page, "page: ZZ_X_PG\ncontrols:\n- edit_box: ZZ_X_WRK.ZZ_X_GREETING\n- push_button: ZZ_X_WRK.ZZ_X_BTN\n  label: Say Hello\n");
        var ticket = session.Tickets.Create("s", new[] { (Page, ReviewState.HashOf(session.Root, Page)) });
        var result = tools.LayoutPageAsync(session, Page, CancellationToken.None).GetAwaiter().GetResult();
        string expected = $"{Page} was submitted (ticket {ticket.Id}); it changed, so submit it again (submit_changes) when you're done.";
        Check(SubmissionGate.Evaluate(session, Page) == Submission.ChangedSinceSubmit && result["submitAgain"]?.ToString() == expected
              && (result["result"]?.ToString() ?? "").EndsWith(expected),
            $"layout_page: a submitted file it rewrites says to submit it again ({result["submitAgain"]}; {result["result"]})");
        // Laid out already: nothing written, nothing said.
        session.Tickets.Create("s", new[] { (Page, ReviewState.HashOf(session.Root, Page)) });
        result = tools.LayoutPageAsync(session, Page, CancellationToken.None).GetAwaiter().GetResult();
        Check(result["submitAgain"] == null && SubmissionGate.Evaluate(session, Page) == Submission.Submitted, "layout_page: nothing rewritten, nothing to submit again");
        // Not submitted: nothing to say.
        const string Page2 = "pages/ZZ_Y_PG/page.yaml";
        Write(session.Root, Page2, "page: ZZ_Y_PG\ncontrols:\n- push_button: ZZ_X_WRK.ZZ_X_BTN\n  label: Say Hello\n");
        result = tools.LayoutPageAsync(session, Page2, CancellationToken.None).GetAwaiter().GetResult();
        Check(result["submitAgain"] == null && (result["result"]?.ToString() ?? "").Contains("rewritten in place"), "layout_page: a file that wasn't submitted has nothing to submit again");
    }

    static void SubmitResultSaysOnlySubmittedFilesApply(CodeAssistSession session, ConnectorTools tools)
    {
        var result = Submit(tools, session, null, Doc);
        string applies = result["applies"]?.ToString() ?? "";
        Check(applies.Contains("Only submitted files can be applied") && applies.Contains("submit it again"),
            $"submit_changes: the result says only submitted files can be applied, as submitted ({applies})");
        Write(session.Root, Bad, BadText);
        var handed = Submit(tools, session, "can't fix it", Bad);
        Check((handed["applies"]?.ToString() ?? "").Contains("Only submitted files can be applied"), "submit_changes: a hand-off's result says it too");
    }

    // ---- progressReminder: changed files with no progress note and no submission, once per file

    static string? Reminder(CodeAssistSession session)
    {
        var result = new JsonObject();
        typeof(ConnectorDispatcher).GetMethod("AttachProgressReminder", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(null, new object[] { session, result });
        return result["progressReminder"]?.ToString();
    }

    static void ProgressReminderShownOncePerFile(CodeAssistSession session, ConnectorTools tools)
    {
        Write(session.Root, "fields/ZZ_A.yaml", "a");
        Write(session.Root, "fields/ZZ_B.yaml", "b");
        Write(session.Root, "fields/ZZ_B.yaml.tmp", "temp");
        Write(session.Root, ".refs/fields/ZZ_R.yaml", "ref");
        Write(session.Root, ".apprefiner/scratch.txt", "bookkeeping");
        Write(session.Root, "AGENTS.md", "guide");
        string first = Reminder(session) ?? "";
        Check(first.StartsWith("2 changed files have no progress note") && first.Contains("fields/ZZ_A.yaml") && first.Contains("fields/ZZ_B.yaml")
              && first.Contains("call report_progress") && first.Contains("AGENTS.md)"),
            $"progressReminder: names the changed files with no note ({first})");
        // The paths, in "(a, b): call report_progress...".
        int open = first.IndexOf('('), close = first.IndexOf("): ", StringComparison.Ordinal);
        var listed = open < 0 || close < open ? new List<string>() : first[(open + 1)..close].Split(", ").ToList();
        Check(listed.Count == 2 && listed.Contains("fields/ZZ_A.yaml") && listed.Contains("fields/ZZ_B.yaml"),
            $"progressReminder: leaves out .docs/, .refs/, temp files and AppRefiner's own files ({string.Join(" | ", listed)})");
        Check(Reminder(session) == null, "progressReminder: not repeated for the same files");
        Write(session.Root, "fields/ZZ_A.yaml", "a, changed again");
        Check(Reminder(session) == null, "progressReminder: not repeated when a file it named changes again");
        Write(session.Root, "fields/ZZ_C.yaml", "c");
        string next = Reminder(session) ?? "";
        Check(next.StartsWith("1 changed file has no progress note") && next.Contains("fields/ZZ_C.yaml") && !next.Contains("ZZ_A"),
            $"progressReminder: shown again for a new file, naming only it ({next})");
    }

    static void ProgressReminderSkipsNotedAndSubmitted(CodeAssistSession session, ConnectorTools tools)
    {
        Write(session.Root, "fields/ZZ_N.yaml", "n");
        tools.ReportProgressAsync(session, new[] { "fields/ZZ_N.yaml" }, "adding ZZ_N", CancellationToken.None).GetAwaiter().GetResult();
        Write(session.Root, "fields/ZZ_S.yaml", "s");
        session.Tickets.Create("s", new[] { ("fields/ZZ_S.yaml", ReviewState.HashOf(session.Root, "fields/ZZ_S.yaml")) });
        Check(Reminder(session) == null, "progressReminder: absent when the file has a progress note or is submitted");
        // Changed since it was submitted: not submitted as it is now, and it has no note.
        Write(session.Root, "fields/ZZ_S.yaml", "s, changed since");
        string changed = Reminder(session) ?? "";
        Check(changed.StartsWith("1 changed file") && changed.Contains("fields/ZZ_S.yaml"), $"progressReminder: a file changed since it was submitted counts ({changed})");
    }

    static void ProgressReminderListsAtMostTen(CodeAssistSession session, ConnectorTools tools)
    {
        for (int i = 0; i < 12; i++) Write(session.Root, $"fields/ZZ_F{i:00}.yaml", "f");
        string text = Reminder(session) ?? "";
        int listed = Enumerable.Range(0, 12).Count(i => text.Contains($"fields/ZZ_F{i:00}.yaml"));
        Check(text.StartsWith("12 changed files have no progress note") && listed == 10 && text.Contains("and 2 more"),
            $"progressReminder: lists at most 10 paths ({listed} listed: {text})");
        Check(Reminder(session) == null, "progressReminder: the files it counted but didn't list aren't reminded of again");
    }

    static void ProgressReminderTools()
    {
        var tools = (IReadOnlyCollection<string>)typeof(ConnectorDispatcher)
            .GetField("ProgressReminderTools", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!;
        Check(tools.Count == 3 && tools.Contains(ConnectorProtocol.Status) && tools.Contains(ConnectorProtocol.CheckFiles)
              && tools.Contains(ConnectorProtocol.SubmitChanges) && !tools.Contains(ConnectorProtocol.ReportProgress),
            $"progressReminder: on status, check_files and submit_changes only ({string.Join(", ", tools)})");
    }

    static void BeingWrittenIsRefused()
    {
        var rule = typeof(ConnectorTools).GetMethod("BeingWrittenPath", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        var fine = new ReviewItem(new ChangedFile("a.pcode", FileChange.Modified), ReviewCategory.Code);
        var busy = new ReviewItem(new ChangedFile("b.pcode", FileChange.Modified), ReviewCategory.Other) { BeingWritten = true };
        Check((string?)rule.Invoke(null, new object[] { new[] { fine, busy } }) == "b.pcode"
              && rule.Invoke(null, new object[] { new[] { fine } }) == null,
            "a file the planner found busy (BeingWritten) is the one submit_changes refuses; none, none");
    }

    static void HandOffHoldsOnlyTheHandedContent(CodeAssistSession session, ConnectorTools tools)
    {
        Write(session.Root, Bad, BadText);
        var handedOff = Submit(tools, session, "can't fix it", Bad);
        Check(SubmissionGate.Evaluate(session, Bad) == Submission.Held && SubmissionGate.Allows(SubmissionGate.Evaluate(session, Bad)),
            "hand-off: held as handed off");
        Check((handedOff["note"]?.ToString() ?? "").Contains("submit it again without developerFix"), "hand-off: the note says how to take the file back");
        Write(session.Root, Bad, BadText + "/* more */\n");
        Check(SubmissionGate.Evaluate(session, Bad) == Submission.ChangedSinceSubmit && session.Ledger.HoldFor(Bad) != null,
            "hand-off: edited after the hand-off, the file isn't appliable (ChangedSinceSubmit) though the hold stands");
        Write(session.Root, Bad, BadText);
        Check(SubmissionGate.Evaluate(session, Bad) == Submission.Held, "hand-off: back to the handed-off content, held again");
        session.Tickets.Settle(Bad, TicketOutcome.Declined, "no");
        Check(SubmissionGate.Evaluate(session, Bad) == Submission.ChangedSinceSubmit, "hand-off: with no open ticket, nothing vouches for the content");
        // The developer took it over: theirs as the content it was then.
        session.Ledger.SetHold(Bad, new SessionLedger.Hold("x", null, DateTime.UtcNow, false));
        Check(SubmissionGate.Evaluate(session, Bad) == Submission.Held, "a hold the developer took is Held as the content it was taken with");
        Write(session.Root, Bad, "anything");
        Check(SubmissionGate.Evaluate(session, Bad) != Submission.Held && !SubmissionGate.Allows(SubmissionGate.Evaluate(session, Bad)),
            "a hold the developer took doesn't vouch for content written since");
        var refused = Submit(tools, session, "still can't", Bad);
        Check(refused["submitted"]?.GetValue<bool>() == false && (refused["why"]?.ToString() ?? "").Contains("The developer is fixing"),
            "a file the developer took over is refused even with developerFix");
    }

    // ---- protocol

    static void Protocol()
    {
        Check(ConnectorProtocol.ReportProgress == "report_progress" && ConnectorProtocol.Tools.Contains(ConnectorProtocol.ReportProgress),
            "protocol: report_progress is a tool");
        var known = (Dictionary<string, string[]>)typeof(ConnectorDispatcher)
            .GetField("KnownArgs", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        Check(known.TryGetValue("report_progress", out var progress) && progress.SequenceEqual(new[] { "files", "note" })
              && known["submit_changes"].Contains("developerFix"),
            "dispatcher: report_progress takes files and note, submit_changes takes developerFix");
        Check(ConnectorProtocol.Tools.All(known.ContainsKey), "dispatcher: every tool has its arguments listed");
    }
}
