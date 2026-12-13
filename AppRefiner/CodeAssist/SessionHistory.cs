using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
using System.Text;

namespace AppRefiner.CodeAssist
{
    /// <summary>
    /// What happens to the session's own state (<see cref="SessionLedger"/>) when review settles a file: the settle goes
    /// into the session's history with the commits before and after it, so review can keep showing the change with its
    /// diff; the file's hold, failed-Apply count and progress note end; and when the developer fixed a file the agent's
    /// text was kept for (a hold with <see cref="SessionLedger.Hold.AgentText"/>), the agent gets the developer's changes
    /// to its version as a diff. Baseline moves that aren't review settling the agent's work (a sync, a re-read of other
    /// people's saves, fetched references) don't come through here. Any thread; callers hold <c>session.ResyncLock</c>
    /// where they move the baseline.
    /// </summary>
    public static class SessionHistory
    {
        /// <summary>How a developer's fix of a held file is announced to the agent; the diff follows.</summary>
        public const string DeveloperFixNotice = "the developer fixed it in App Designer; their changes to your version:\n";

        /// <summary>The most diff lines a notice carries.</summary>
        public const int MaxDiffLines = 200;

        /// <summary>The most characters of diff a notice carries (it rides on every kind of tool result).</summary>
        public const int MaxDiffChars = 8000;

        /// <summary>
        /// Commits <paramref name="paths"/> as they are on disk as the new baseline (<see cref="SessionRepository.CommitPaths"/>)
        /// and records each as settled (<see cref="Settled"/>) with the outcome <paramref name="outcomeOf"/> gives it; null
        /// is a file that isn't the agent's work (only App Designer changed it): committed, not in the history. Call it
        /// before the files' tickets are settled: the history entry takes the open ticket's id. Returns whether the
        /// baseline moved.
        /// </summary>
        public static bool CommitSettled(CodeAssistSession session, IReadOnlyList<string> paths, Func<string, TicketOutcome?> outcomeOf, string message)
        {
            string? before = session.Repository.BaselineId;
            bool moved = session.Repository.CommitPaths(paths, message);
            foreach (string path in paths) Settled(session, path, before, outcomeOf(path));
            return moved;
        }

        /// <summary>
        /// The baseline now holds the settled version of <paramref name="path"/>; <paramref name="beforeCommit"/> is the
        /// baseline as it was before that. Records the settle in the history (a non-null <paramref name="outcome"/>, and
        /// only when the settle changed the file's baseline: a change undone before the save applied nothing), ends the
        /// file's hold, count and progress note (<see cref="Released"/>), and sends the agent the developer's fix as a diff
        /// when the file was saved with changes (<see cref="TicketOutcome.AcceptedWithChanges"/>; not for the agent's own
        /// version reformatted, or kept as written) and its hold kept the agent's text. Call it before the file's ticket is settled.
        /// </summary>
        public static void Settled(CodeAssistSession session, string path, string? beforeCommit, TicketOutcome? outcome)
        {
            var repository = session.Repository;
            string? afterCommit = repository.BaselineId;
            byte[]? saved = afterCommit == null ? null : repository.ContentAt(afterCommit, path);
            if (outcome is { } settledAs && afterCommit != null && afterCommit != beforeCommit)
            {
                byte[]? was = beforeCommit == null ? null : repository.ContentAt(beforeCommit, path);
                if (!Same(was, saved))
                    session.Ledger.RecordSettled(path, beforeCommit, afterCommit, settledAs, session.Tickets.OpenFor(path)?.Id);
            }

            var hold = Release(session, path);
            if (outcome != TicketOutcome.AcceptedWithChanges || hold?.AgentText is not { } agentText) return;
            string diff = UnifiedDiff(agentText, saved == null ? string.Empty : ReviewPlanner.Decode(saved));
            if (diff.Length > 0) session.Notice(new[] { new FileNotice(path, DeveloperFixNotice + diff) });
        }

        /// <summary>
        /// The file left review (settled, or rejected): its hold (the developer's or the agent's hand-off), failed-Apply
        /// count and progress note end. Records no history and tells the agent nothing.
        /// </summary>
        public static void Released(CodeAssistSession session, string path) => Release(session, path);

        private static SessionLedger.Hold? Release(CodeAssistSession session, string path)
        {
            var hold = session.Ledger.ReleaseHold(path);
            session.Ledger.ClearFailures(path);
            session.Ledger.ClearProgress(path);
            return hold;
        }

        private static bool Same(byte[]? a, byte[]? b) => a == null ? b == null : b != null && a.AsSpan().SequenceEqual(b);

        /// <summary>
        /// The lines that differ, removed ones as "-line" and added ones as "+line", in file order (no context lines, no
        /// headers; line endings alone are no difference). Empty when nothing differs. At most <see cref="MaxDiffLines"/>
        /// lines and <see cref="MaxDiffChars"/> characters (whole lines; a first line longer than that is cut), then
        /// "… (N more lines)".
        /// </summary>
        public static string UnifiedDiff(string before, string after)
        {
            var changed = new InlineDiffBuilder(new Differ()).BuildDiffModel(before, after).Lines
                .Where(l => l.Type is ChangeType.Inserted or ChangeType.Deleted)
                .Select(l => (l.Type == ChangeType.Inserted ? "+" : "-") + l.Text)
                .ToList();
            var text = new StringBuilder();
            int shown = 0;
            foreach (string line in changed.Take(MaxDiffLines))
            {
                int length = text.Length + (shown > 0 ? 1 : 0) + line.Length;
                if (length > MaxDiffChars && shown > 0) break;
                if (shown > 0) text.Append('\n');
                text.Append(length > MaxDiffChars ? line[..MaxDiffChars] + "…" : line);
                shown++;
            }
            if (changed.Count > shown) text.Append($"\n… ({changed.Count - shown} more lines)");
            return text.ToString();
        }

        /// <summary>
        /// The two sides of a settled file's diff: its text before the agent's first change this session and its text as
        /// last settled. A side the file doesn't exist on (new, or deleted) is empty.
        /// </summary>
        public static (string Before, string After) DiffTexts(CodeAssistSession session, SessionLedger.SettledEntry entry)
        {
            string TextAt(string? commit) =>
                commit != null && session.Repository.ContentAt(commit, entry.Path) is { } bytes ? ReviewPlanner.Decode(bytes) : string.Empty;
            return (TextAt(entry.BeforeCommit), TextAt(entry.AfterCommit));
        }
    }
}
