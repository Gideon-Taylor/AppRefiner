using AppRefiner.CodeAssist;
using AppRefiner.Dialogs;

// A code assist session lasts until End Session: Start Session (and zip import) asks to continue it or start fresh.
static class SessionLifecycleTests
{
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    public static int Run()
    {
        fails = 0;
        Console.WriteLine("==== SessionLifecycleTests");
        WithRoot(InactiveIsNew);
        WithRoot(EndedIsNew);
        WithRoot(ActiveContinue);
        WithRoot(ActiveStartFresh);
        WithRoot(ActiveCancel);
        WithRoot(EndClearsHistory);
        WithRoot(BeginReplacesActive);
        WithRoot(ImportBeginsOnlyAfterItSucceeds);
        WithRoot(UnreadStoresAreSaid);
        WithRoot(UnreadLedgerIsNotEnded);
        WithRoot(UnreadLedgerIsNotStartedOver);
        EndConfirmation();
        Wording();
        OnSta(DialogLayout);
        return fails;
    }

    static void WithRoot(Action<string> test)
    {
        string root = Path.Combine(Path.GetTempPath(), "ar-lifecycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { test(root); }
        catch (Exception ex) { Check(false, $"{test.Method.Name} threw {ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    static void OnSta(Action test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) Check(false, $"{test.Method.Name} threw {failure.GetType().Name}: {failure.Message}\n{failure.StackTrace}");
    }

    static void InactiveIsNew(string root)
    {
        int asked = 0;
        var choice = SessionLifecycle.Decide(new SessionLedger(root), () => { asked++; return true; });
        Check(choice == SessionStartChoice.New && asked == 0, $"inactive -> New, without asking ({choice}, asked {asked})");
    }

    static void EndedIsNew(string root)
    {
        var ledger = new SessionLedger(root);
        ledger.Begin("abc");
        ledger.End();
        int asked = 0;
        var choice = SessionLifecycle.Decide(new SessionLedger(root), () => { asked++; return true; });
        Check(choice == SessionStartChoice.New && asked == 0, $"ended -> New, without asking ({choice}, asked {asked})");
    }

    static SessionLedger Active(string root)
    {
        var ledger = new SessionLedger(root);
        ledger.Begin("abc");
        ledger.RecordSettled("a.pcode", "c1", "c2", TicketOutcome.Accepted, 1);
        return new SessionLedger(root); // as the command reads it: from disk
    }

    static void ActiveContinue(string root)
    {
        var ledger = Active(root);
        int asked = 0;
        var choice = SessionLifecycle.Decide(ledger, () => { asked++; return true; });
        Check(choice == SessionStartChoice.Continue && asked == 1, $"active + continue -> Continue, asked once ({choice}, asked {asked})");
        Check(ledger.IsActive && ledger.StartCommit == "abc" && ledger.History().Count == 1, "active + continue: the ledger is kept");
    }

    static void ActiveStartFresh(string root)
    {
        var ledger = Active(root);
        int asked = 0;
        var choice = SessionLifecycle.Decide(ledger, () => { asked++; return false; });
        Check(choice == SessionStartChoice.StartFresh && asked == 1, $"active + start fresh -> StartFresh, asked once ({choice}, asked {asked})");
        var reloaded = new SessionLedger(root);
        Check(ledger.IsActive && ledger.History().Count == 1 && reloaded.IsActive && reloaded.History().Count == 1,
            "active + start fresh: the ledger is unchanged until the caller ends it");
    }

    static void ActiveCancel(string root)
    {
        var ledger = Active(root);
        var choice = SessionLifecycle.Decide(ledger, () => null);
        Check(choice == SessionStartChoice.Cancel && ledger.IsActive && ledger.History().Count == 1,
            $"active + cancel -> Cancel, the ledger kept ({choice})");
    }

    static void EndClearsHistory(string root)
    {
        var ledger = Active(root);
        ledger.End();
        var reloaded = new SessionLedger(root);
        Check(!ledger.IsActive && ledger.History().Count == 0 && !reloaded.IsActive && reloaded.History().Count == 0,
            "End clears history (and stays cleared after a reload)");
        ledger.Begin("def");
        Check(ledger.IsActive && ledger.StartCommit == "def" && ledger.History().Count == 0, "Begin after End starts empty at the new commit");
    }

    const string TicketsNotice = "AppRefiner couldn't read .apprefiner/tickets.json (it was locked or unreadable): submissions and history aren't saved this session. " +
                                 "Close whatever has it open and reopen the session.";
    const string LedgerNotice = "AppRefiner couldn't read .apprefiner/session.json (it was locked or unreadable): the Applied list, holds and progress notes aren't saved this session. " +
                                "Close whatever has it open and reopen the session.";

    static string StateFile(string root, string name) => Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>A ledger loaded while session.json (an active session with one applied change) was locked.</summary>
    static SessionLedger UnreadLedger(string root)
    {
        Active(root);
        using (new FileStream(StateFile(root, SessionLedger.FileName), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            return new SessionLedger(root);
    }

    // BF-4 item 2: a store that couldn't be read works in memory and saves nothing; the developer is told.
    static void UnreadStoresAreSaid(string root)
    {
        var tickets = new TicketStore(root);
        tickets.Create("s", new List<(string, string)> { ("a.pcode", "h") });
        var ledger = Active(root);
        Check(SessionLifecycle.ReadOnlyNotice(tickets, ledger) == null, "both stores read: nothing to say");

        TicketStore unreadTickets;
        using (new FileStream(StateFile(root, TicketStore.FileName), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            unreadTickets = new TicketStore(root);
        string? notice = SessionLifecycle.ReadOnlyNotice(unreadTickets, ledger);
        Check(unreadTickets.IsReadOnly && notice == TicketsNotice, $"tickets.json locked at load: the notice names it ({notice})");

        var unreadLedger = UnreadLedger(root);
        notice = SessionLifecycle.ReadOnlyNotice(tickets, unreadLedger);
        Check(unreadLedger.IsReadOnly && notice == LedgerNotice, $"session.json locked at load: the notice names it ({notice})");
        Check(SessionLifecycle.ReadOnlyNotice(unreadTickets, unreadLedger) == TicketsNotice + " " + LedgerNotice, "both locked: both are named");

        // Fix round 1: the notice stays when the status line says something else.
        string? brief = SessionLifecycle.ReadOnlyBrief(unreadTickets, ledger);
        Check(SessionLifecycle.ReadOnlyBrief(tickets, ledger) == null && brief == "Not saved this session (.apprefiner/tickets.json couldn't be read).",
            $"the brief form names the file ({brief})");
        Check(SessionLifecycle.ReadOnlyBrief(unreadTickets, unreadLedger) == "Not saved this session (.apprefiner/tickets.json and .apprefiner/session.json couldn't be read).",
            "the brief form names both files");
        Check(SessionLifecycle.WithNotice(null, null, "Applied: Field ZZ_F.") == "Applied: Field ZZ_F." && SessionLifecycle.WithNotice(null, null, "") == "",
            "no notice: a message is shown as it is");
        Check(SessionLifecycle.WithNotice(TicketsNotice, brief, "") == TicketsNotice, "with nothing else to say, the status line is the whole notice");
        Check(SessionLifecycle.WithNotice(TicketsNotice, brief, "Applied: Field ZZ_F.") == brief + " Applied: Field ZZ_F.", "another message comes after the brief notice, not instead of it");
        Check(SessionLifecycle.WithNotice(TicketsNotice, brief, brief + " Applied: Field ZZ_F.") == brief + " Applied: Field ZZ_F." &&
              SessionLifecycle.WithNotice(TicketsNotice, brief, TicketsNotice + " The session wasn't ended.") == TicketsNotice + " The session wasn't ended.",
            "a message that already carries the notice isn't given it twice");
    }

    static void UnreadLedgerIsNotEnded(string root)
    {
        var unread = UnreadLedger(root);
        unread.Begin("in memory"); // what the session did meanwhile, in memory only
        string? refusal = SessionLifecycle.RefuseEnd(unread);
        Check(refusal != null && refusal.StartsWith(LedgerNotice, StringComparison.Ordinal) && refusal.Contains("wasn't ended"), $"End Session on an unread ledger: refused with the notice ({refusal})");
        string? ended = SessionLifecycle.End(unread);
        var reloaded = new SessionLedger(root);
        Check(ended == refusal && unread.IsActive && unread.StartCommit == "in memory", "End on an unread ledger does nothing to it");
        Check(reloaded.IsActive && reloaded.StartCommit == "abc" && reloaded.History().Count == 1, "End on an unread ledger: session.json still has the session and its Applied list");

        var readable = Active(root);
        Check(SessionLifecycle.RefuseEnd(readable) == null && SessionLifecycle.End(readable) == null && !readable.IsActive && !new SessionLedger(root).IsActive,
            "End on a ledger that was read: ends it, as before");
    }

    static void UnreadLedgerIsNotStartedOver(string root)
    {
        var unread = UnreadLedger(root);
        int asked = 0;
        var choice = SessionLifecycle.Decide(unread, () => { asked++; return false; });
        // Read empty, it looks like no session at all: New would begin over one that is still going.
        Check(choice == SessionStartChoice.Cancel && asked == 0, $"Start Session on an unread ledger: Cancel, without asking ({choice}, asked {asked})");
        string? refusal = SessionLifecycle.RefuseStart(unread);
        Check(refusal != null && refusal.Contains(".apprefiner/session.json") && refusal.Contains("(it was locked or unreadable)") && SessionLifecycle.RefuseStart(Active(root)) == null,
            $"Start Session on an unread ledger: says why ({refusal})");

        bool imported = false;
        foreach (var fresh in new[] { SessionStartChoice.New, SessionStartChoice.StartFresh })
            SessionLifecycle.ImportThenBegin(unread, fresh, "head", () => { imported = true; return 1; });
        var reloaded = new SessionLedger(root);
        Check(!imported && !unread.IsActive && reloaded.StartCommit == "abc" && reloaded.History().Count == 1,
            "an import that would begin a session on an unread ledger imports nothing and begins nothing");
    }

    // Final fix M-1: a zip import that fails (a file locked, the zip unreadable) must not have cleared the old session first.
    static void ImportBeginsOnlyAfterItSucceeds(string root)
    {
        var ledger = Active(root);
        bool threw = false;
        bool activeDuringImport = false;
        try
        {
            SessionLifecycle.ImportThenBegin<int>(ledger, SessionStartChoice.StartFresh, "head", () =>
            {
                activeDuringImport = ledger.StartCommit == "abc" && ledger.History().Count == 1;
                throw new IOException("the file is locked");
            });
        }
        catch (IOException) { threw = true; }
        var reloaded = new SessionLedger(root);
        Check(threw && activeDuringImport && ledger.StartCommit == "abc" && ledger.History().Count == 1 && reloaded.StartCommit == "abc" && reloaded.History().Count == 1,
            $"start fresh, the import fails: the old session is kept whole (threw {threw}, start {ledger.StartCommit}, history {ledger.History().Count})");

        int imported = SessionLifecycle.ImportThenBegin(ledger, SessionStartChoice.StartFresh, "head", () => 3);
        Check(imported == 3 && ledger.IsActive && ledger.StartCommit == "head" && ledger.History().Count == 0 && new SessionLedger(root).StartCommit == "head",
            "start fresh, the import succeeds: the session begins at the folder's HEAD, the old one cleared");

        ledger.RecordSettled("a.pcode", null, "c1", TicketOutcome.Accepted, 1);
        SessionLifecycle.ImportThenBegin(ledger, SessionStartChoice.Continue, "other", () => 1);
        Check(ledger.StartCommit == "head" && ledger.History().Count == 1, "continue: the import leaves the session as it is");

        ledger.End();
        SessionLifecycle.ImportThenBegin(ledger, SessionStartChoice.New, "new", () => 1);
        Check(ledger.IsActive && ledger.StartCommit == "new", "no session going: the import begins one");
        ledger.End();
        SessionLifecycle.ImportThenBegin(ledger, SessionStartChoice.New, null, () => 1);
        Check(!ledger.IsActive, "no commit to begin at: nothing begins (and nothing throws)");
        bool ran = false;
        SessionLifecycle.ImportThenBegin(ledger, SessionStartChoice.Cancel, "x", () => ran = true);
        Check(!ran && !ledger.IsActive, "cancelled: nothing is imported and nothing begins");
    }

    // Start fresh doesn't End first: Begin after the baseline replaces the state, so a cancelled sync keeps the old session.
    static void BeginReplacesActive(string root)
    {
        var ledger = Active(root);
        ledger.SetProgress(new[] { "b.pcode" }, "working");
        ledger.RecordFailure("b.pcode");
        ledger.SetHold("b.pcode", new SessionLedger.Hold("compile error", null, DateTime.UtcNow, false));
        ledger.Begin("fresh");
        var reloaded = new SessionLedger(root);
        Check(ledger.IsActive && ledger.StartCommit == "fresh" && ledger.History().Count == 0 && ledger.ProgressFor("b.pcode") == null
              && ledger.FailureCount("b.pcode") == 0 && ledger.HoldFor("b.pcode") == null
              && reloaded.StartCommit == "fresh" && reloaded.History().Count == 0,
            "Begin over an active session replaces it: new start commit, no history, notes, failures or holds (also after a reload)");
    }

    static void EndConfirmation()
    {
        string? applied = SessionLifecycle.EndConfirmText(unreviewed: 0, applied: 2);
        Check(applied == "End this session? This also clears the list of what was applied in this session.",
            $"End Session with only applied history asks: {applied}");
        string? open = SessionLifecycle.EndConfirmText(unreviewed: 3, applied: 0);
        Check(open != null && open.Contains("3 change(s)") && open.Contains("haven't been reviewed") && open.Contains(SessionLifecycle.EndClearsApplied),
            $"End Session with unreviewed changes names them and says it clears the applied list: {open}");
        Check(SessionLifecycle.EndConfirmText(0, 0) == null, "End Session with nothing unreviewed and nothing applied doesn't ask");
    }

    static void Wording()
    {
        var started = new DateTime(2026, 12, 13, 9, 30, 0, DateTimeKind.Utc);
        string withLeftovers = SessionLifecycle.ContinueText("MY_PROJECT", started, waiting: 3, leftovers: true);
        Check(withLeftovers.Contains("3 change(s)") && withLeftovers.Contains("waiting to review") && withLeftovers.Contains("MY_PROJECT"),
            $"the question says how many changes wait for review: {withLeftovers}");
        Check(withLeftovers.Contains("without a sync"), "with leftovers: either way review opens without a sync");
        string none = SessionLifecycle.ContinueText("MY_PROJECT", started, waiting: 0, leftovers: true);
        Check(!none.Contains("waiting to review") && none.Contains("syncs"), $"no leftovers: no count, and it syncs: {none}");
        string import = SessionLifecycle.ContinueText("MY_PROJECT", started, waiting: 0, leftovers: false);
        Check(!import.Contains("waiting to review") && !import.Contains("sync"), $"import: no leftover or sync wording: {import}");
        Check(new[] { withLeftovers, none, import }.All(t => t.Contains("clears the list of what was applied")),
            "every form says Start fresh clears the list of what was applied");
    }

    static void Build(Form form)
    {
        typeof(Control).GetMethod("CreateControl", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, new[] { typeof(bool) })!
            .Invoke(form, new object[] { true });
        form.PerformLayout();
        Application.DoEvents();
    }

    static IEnumerable<Control> All(Control c) => c.Controls.Cast<Control>().SelectMany(x => All(x).Prepend(x));

    static Rectangle InForm(Form form, Control c) => form.RectangleToClient(c.RectangleToScreen(c.ClientRectangle));

    static void DialogLayout()
    {
        var started = new DateTime(2026, 12, 13, 9, 30, 0, DateTimeKind.Utc);
        foreach (var (name, text) in new[]
                 {
                     ("short", SessionLifecycle.ContinueText("P", started, 0, leftovers: false)),
                     ("with leftovers", SessionLifecycle.ContinueText("A_RATHER_LONG_PROJECT_NAME_FOR_WRAPPING", started, 42, leftovers: true)),
                 })
        {
            using var dialog = new SessionContinueDialog("Start Code Assist Session", text);
            Build(dialog);
            var client = new Rectangle(Point.Empty, dialog.ClientSize);
            var buttons = All(dialog).OfType<Button>().ToList();
            Check(buttons.Select(b => b.Text.Replace("&", "")).OrderBy(t => t).SequenceEqual(new[] { "Cancel", "Continue this session", "Start fresh" }),
                $"{name}: Continue this session, Start fresh and Cancel ({string.Join(", ", buttons.Select(b => b.Text))})");
            Check(buttons.All(b => client.Contains(InForm(dialog, b))),
                $"{name}: every button inside the dialog ({string.Join(", ", buttons.Select(b => $"{b.Text} {InForm(dialog, b)}"))} in {client})");
            Check(buttons.All(b => TextRenderer.MeasureText(b.Text.Replace("&", ""), b.Font).Width + 8 <= b.ClientSize.Width),
                $"{name}: every button's text fits it ({string.Join(", ", buttons.Select(b => $"{b.Text} {TextRenderer.MeasureText(b.Text, b.Font).Width}/{b.ClientSize.Width}"))})");
            var rects = buttons.Select(b => InForm(dialog, b)).ToList();
            bool overlap = rects.SelectMany((r, i) => rects.Skip(i + 1).Select(o => r.IntersectsWith(o))).Any(x => x);
            Check(!overlap, $"{name}: buttons don't overlap");
            var label = All(dialog).OfType<Label>().First(l => l.Text == text);
            var labelRect = InForm(dialog, label);
            int buttonsTop = rects.Min(r => r.Top);
            Check(client.Contains(labelRect) && labelRect.Bottom <= buttonsTop && label.PreferredHeight <= label.Height + 1,
                $"{name}: the message is whole and above the buttons ({labelRect}, preferred height {label.PreferredHeight}, buttons at {buttonsTop})");
            Check(dialog.AcceptButton is Button { Text: var a } && a.Replace("&", "") == "Continue this session"
                  && dialog.CancelButton is Button { Text: var c } && c.Replace("&", "") == "Cancel",
                $"{name}: Enter continues, Escape cancels");
            Check(dialog.FormBorderStyle == FormBorderStyle.None, $"{name}: borderless like the other dialogs");
        }
    }
}
