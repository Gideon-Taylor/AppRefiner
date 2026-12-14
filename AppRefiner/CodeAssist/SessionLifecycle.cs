namespace AppRefiner.CodeAssist
{
    /// <summary>What Start Session (or a zip import) does with the session ledger it finds.</summary>
    public enum SessionStartChoice
    {
        /// <summary>No session is active: begin one.</summary>
        New,
        /// <summary>Keep the active session and its history.</summary>
        Continue,
        /// <summary>End the active session, then begin a new one.</summary>
        StartFresh,
        /// <summary>Don't start.</summary>
        Cancel,
    }

    /// <summary>
    /// A code assist session lasts until End Session (spec §7.5): closing review or restarting AppRefiner keeps its
    /// ledger, and the next Start Session asks once whether to continue it or start fresh.
    /// </summary>
    public static class SessionLifecycle
    {
        /// <summary>
        /// New if the ledger isn't active; otherwise asks once: <paramref name="askContinue"/> returns true to continue,
        /// false to start fresh, null to cancel. Doesn't change the ledger: the caller ends it on StartFresh.
        /// A ledger that couldn't be read is Cancel, without asking: the caller says why first (<see cref="RefuseStart"/>).
        /// </summary>
        public static SessionStartChoice Decide(SessionLedger ledger, Func<bool?> askContinue)
        {
            if (ledger.IsReadOnly) return SessionStartChoice.Cancel;
            if (!ledger.IsActive) return SessionStartChoice.New;
            return askContinue() switch
            {
                true => SessionStartChoice.Continue,
                false => SessionStartChoice.StartFresh,
                null => SessionStartChoice.Cancel,
            };
        }

        /// <summary>
        /// A zip import under the choice <see cref="Decide"/> made: runs <paramref name="import"/> (writing the zip's files
        /// into the folder), and only once that succeeded begins the session, for a new one or a fresh start
        /// (<see cref="SessionLedger.Begin"/> replaces whatever the ledger held, at <paramref name="head"/>: the folder's
        /// commit, read before the import). An import that throws leaves the old session whole (its Applied history, holds
        /// and counts), as Start Session does with a sync that fails. Continue changes nothing; Cancel imports nothing
        /// (the default value comes back). Begin comes before the import's tickets are made: the caller makes those after this.
        /// </summary>
        public static T? ImportThenBegin<T>(SessionLedger ledger, SessionStartChoice choice, string? head, Func<T> import)
        {
            if (choice == SessionStartChoice.Cancel) return default;
            // Beginning on a ledger that couldn't be read isn't saved, and may be over a session still going: as Cancel.
            if (choice != SessionStartChoice.Continue && ledger.IsReadOnly)
            {
                Debug.Log($"CodeAssist: nothing imported: {SessionLedger.FileName} couldn't be read, so no session can begin");
                return default;
            }
            T result = import();
            if (choice == SessionStartChoice.Continue) return result;
            if (head != null) ledger.Begin(head);
            else Debug.Log("CodeAssist: the folder has no commit to begin the session at");
            return result;
        }

        private const string Reopen = "Close whatever has it open and reopen the session.";

        private static readonly string TicketsUnread =
            $"AppRefiner couldn't read {TicketStore.FileName} (it was locked or unreadable): submissions and history aren't saved this session. {Reopen}";

        private static readonly string LedgerUnread =
            $"AppRefiner couldn't read {SessionLedger.FileName} (it was locked or unreadable): the Applied list, holds and progress notes aren't saved this session. {Reopen}";

        /// <summary>
        /// What the session window and review's status line say when a state file couldn't be read as the session loaded
        /// (<see cref="TicketStore.IsReadOnly"/>, <see cref="SessionLedger.IsReadOnly"/>): the store works in memory and
        /// saves nothing, so what happens this session is gone when it closes. Null when both were read.
        /// </summary>
        public static string? ReadOnlyNotice(TicketStore tickets, SessionLedger ledger)
        {
            var notices = new List<string>(2);
            if (tickets.IsReadOnly) notices.Add(TicketsUnread);
            if (ledger.IsReadOnly) notices.Add(LedgerUnread);
            return notices.Count == 0 ? null : string.Join(" ", notices);
        }

        /// <summary>
        /// <see cref="ReadOnlyNotice"/> in a few words, to go before another message on the same line: which file
        /// couldn't be read. Null when both were read.
        /// </summary>
        public static string? ReadOnlyBrief(TicketStore tickets, SessionLedger ledger)
        {
            var files = new List<string>(2);
            if (tickets.IsReadOnly) files.Add(TicketStore.FileName);
            if (ledger.IsReadOnly) files.Add(SessionLedger.FileName);
            return files.Count == 0 ? null : $"Not saved this session ({string.Join(" and ", files)} couldn't be read).";
        }

        /// <summary>
        /// What a status line shows for <paramref name="text"/> while a state file is unread: the whole
        /// <paramref name="notice"/> when there's nothing else to say, else <paramref name="brief"/> before the message
        /// (one that carries either already is left as it is). So no later message takes the notice off the line.
        /// With no notice, <paramref name="text"/> itself.
        /// </summary>
        public static string WithNotice(string? notice, string? brief, string text)
        {
            if (notice == null) return text;
            if (text.Length == 0) return notice;
            if (text.StartsWith(notice, StringComparison.Ordinal) || (brief != null && text.StartsWith(brief, StringComparison.Ordinal))) return text;
            return $"{brief ?? notice} {text}";
        }

        /// <summary>
        /// Why End Session doesn't end this ledger, or null: one that couldn't be read (<see cref="SessionLedger.IsReadOnly"/>)
        /// holds a session nobody has seen; ending it would only clear the copy in memory and say the session was over.
        /// </summary>
        public static string? RefuseEnd(SessionLedger ledger) =>
            ledger.IsReadOnly ? $"{LedgerUnread} The session wasn't ended: closing the window keeps it as it is." : null;

        /// <summary>
        /// Why a session can't be started (or started fresh, or imported into) on this ledger, or null: read empty because
        /// its file was locked, it looks like no session at all, and beginning one wouldn't be saved.
        /// </summary>
        public static string? RefuseStart(SessionLedger ledger) =>
            ledger.IsReadOnly
                ? $"AppRefiner couldn't read {SessionLedger.FileName} (it was locked or unreadable), so it can't tell whether a session is still going, " +
                  "and a new one wouldn't be saved. Close whatever has it open, then try again."
                : null;

        /// <summary>End Session: ends the ledger, unless it couldn't be read (<see cref="RefuseEnd"/>, returned; nothing changes).</summary>
        public static string? End(SessionLedger ledger)
        {
            if (RefuseEnd(ledger) is { } refusal)
            {
                Debug.Log($"CodeAssist: End Session refused: {SessionLedger.FileName} couldn't be read when the session loaded");
                return refusal;
            }
            ledger.End();
            return null;
        }

        /// <summary>What End Session's confirmation says: ending clears the session's Applied history.</summary>
        public const string EndClearsApplied = "This also clears the list of what was applied in this session.";

        /// <summary>
        /// End Session's confirmation (both the session window's and review's button): with changes still unreviewed, those
        /// and the Applied list; with only an Applied list, that; null, nothing to lose, end without asking.
        /// </summary>
        public static string? EndConfirmText(int unreviewed, int applied)
        {
            if (unreviewed > 0)
                return $"{unreviewed} change(s) from the agent haven't been reviewed. They stay in the folder; the next session " +
                       $"for this project will ask what to do with them. {EndClearsApplied} End the session?";
            return applied > 0 ? "End this session? " + EndClearsApplied : null;
        }

        /// <summary>
        /// The question <see cref="Dialogs.SessionContinueDialog"/> asks. <paramref name="leftovers"/>: Start Session's
        /// form, which says how many changes wait for review (<paramref name="waiting"/>) and what runs next; false for
        /// a zip import, which says neither.
        /// </summary>
        public static string ContinueText(string projectName, DateTime? startedUtc, int waiting, bool leftovers)
        {
            string since = startedUtc is { } at ? $", started {at.ToLocalTime():yyyy-MM-dd HH:mm}" : "";
            string text = $"A code assist session for {projectName} is still going{since}.";
            if (leftovers && waiting > 0)
                text += $" {waiting} change(s) are waiting to review.";
            text += "\r\n\r\nContinue this session, or start fresh? Starting fresh clears the list of what was applied in this session.";
            if (leftovers)
                text += waiting > 0
                    ? " Either way, review opens on the waiting changes without a sync."
                    : " Either way, the project syncs from the database.";
            return text;
        }
    }
}
