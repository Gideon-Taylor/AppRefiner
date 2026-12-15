namespace AppRefiner.CodeAssist
{
    /// <summary>Where a changed file stands with the agent: review applies only what it submitted (or the developer took over).</summary>
    public enum Submission
    {
        /// <summary>No open ticket holds the file as it is now: the agent is still working on it.</summary>
        NotSubmitted,
        /// <summary>An open ticket holds the file, and the file is what was submitted.</summary>
        Submitted,
        /// <summary>An open ticket holds the file, but it changed since (the ticket stays open: the agent may submit again).</summary>
        ChangedSinceSubmit,
        /// <summary>Sent back to the agent, and not touched since.</summary>
        Returned,
        /// <summary>
        /// The developer is fixing it (a hold in the session ledger), and the file is the content the hold vouches for: for
        /// a file the developer took over, the content it had then (<see cref="SessionLedger.Hold.Sha256"/>), whatever the
        /// tickets say; for one the agent handed off (developerFix), what its open ticket holds. A held file written since
        /// isn't Held: it is whatever the tickets make it, until the developer takes it again or treats it as submitted.
        /// Applied on its own, never by Apply All Ready.
        /// </summary>
        Held,
    }

    /// <summary>
    /// Whether a changed file is one the agent submitted (submit_changes): the ticket's content hash must match the file.
    /// Reads the tickets, the session ledger and the file; never the database or App Designer. Any thread.
    /// </summary>
    public static class SubmissionGate
    {
        public static Submission Evaluate(CodeAssistSession session, string path) => Evaluate(session, path, out _);

        /// <summary>
        /// <see cref="Evaluate(CodeAssistSession, string)"/>, with the content hash the answer was worked out from
        /// (<paramref name="hash"/>; null while the agent is writing the file): what review pins an Apply to (<see cref="ReviewPin"/>).
        /// </summary>
        public static Submission Evaluate(CodeAssistSession session, string path, out string? hash)
        {
            var hold = session.Ledger.HoldFor(path);
            hash = null;
            // The agent is writing it: whatever was submitted (or held), this isn't it (yet).
            try { hash = ReviewState.HashOf(session.Root, path); }
            catch (AgentFileBusyException) { return Submission.NotSubmitted; }
            // The developer's own hold: theirs to apply as the content they took. Written since (the agent can't submit a
            // held file, so nothing vouches for an edit), it falls to what the tickets say.
            if (hold is { HandedOffByAgent: false } && hold.Sha256 == hash) return Submission.Held;
            if (session.Tickets.OpenFor(path) is { } open)
            {
                var entry = open.Files.FirstOrDefault(f => f.Outcome == null && TicketStore.SamePath(f.Path, path));
                // No hash: a ticket from before hashes were recorded, which can't vouch for the content.
                // Handed off by the agent: held only as the content its ticket vouches for. Edited since, it's the agent's again.
                return entry?.Sha256 == null || entry.Sha256 != hash ? Submission.ChangedSinceSubmit
                    : hold != null ? Submission.Held : Submission.Submitted;
            }
            // A hand-off with no open ticket has nothing to vouch for the content.
            if (hold is { HandedOffByAgent: true }) return Submission.ChangedSinceSubmit;
            if (session.Tickets.LatestFor(path) is { } latest && latest.File.Outcome == TicketOutcome.Returned && latest.File.Sha256 == hash)
                return Submission.Returned;
            return Submission.NotSubmitted;
        }

        /// <summary>
        /// Opens a ticket for files that didn't come through submit_changes (a zip import, or the developer's Treat as
        /// Submitted), holding each as it is now so review can apply it. A file still being written is left out: what it
        /// will be isn't what anyone vouched for. Null, and no ticket, when no file could be hashed (all busy, or none given).
        /// Non-agent tickets are created reported: never pushed to the agent in results, though list_tickets still shows them.
        /// </summary>
        public static Ticket? TreatAsSubmitted(TicketStore tickets, string root, IReadOnlyList<string> paths, TicketOrigin origin, string summary)
        {
            var files = new List<(string Path, string Sha256)>();
            foreach (string path in paths)
            {
                try { files.Add((path, ReviewState.HashOf(root, path))); }
                catch (AgentFileBusyException) { Debug.Log($"CodeAssist: {path} left out of \"{summary}\": it's being written"); }
            }
            return files.Count == 0 ? null : tickets.Create(summary, files, origin);
        }

        /// <summary>
        /// The files a zip import tickets: those it imported, and those already in the folder from an earlier import that are
        /// still a change (<see cref="ImportPlan.AlreadyTherePending"/>) and that no open ticket holds as they are now (that
        /// import may have failed partway, skipped a busy file, or run before imports were ticketed). One applied and saved
        /// since is in the baseline: a ticket for it would never be settled. Conflicts weren't imported: none.
        /// Deliberately, a re-import (the developer's choice) submits again a file whose latest entry was Returned or
        /// Declined at the same content: importing the zip again says the developer wants the agent's version.
        /// </summary>
        public static List<string> ImportPathsToTicket(ImportPlan plan, TicketStore tickets, string root)
        {
            var paths = plan.ToImport.Select(f => f.Path).ToList();
            foreach (string path in plan.AlreadyTherePending)
            {
                string hash;
                try { hash = ReviewState.HashOf(root, path); }
                catch (AgentFileBusyException) { paths.Add(path); continue; } // TreatAsSubmitted leaves it out
                var entry = tickets.OpenFor(path)?.Files.FirstOrDefault(f => f.Outcome == null && TicketStore.SamePath(f.Path, path));
                if (entry?.Sha256 != hash) paths.Add(path);
            }
            return paths;
        }

        /// <summary>Submitted as it is now, or the developer's to apply.</summary>
        public static bool Allows(Submission submission) => submission is Submission.Submitted or Submission.Held;

        /// <summary>
        /// The check Apply makes again just before it applies (review's own stamp may be a moment old): null when the file
        /// is still what the agent submitted (or is held), else why it isn't applied. <paramref name="display"/>: the
        /// definition's name for the message, else the path.
        /// </summary>
        public static string? RefuseUnlessSubmitted(CodeAssistSession session, string path, string? display = null)
        {
            var submission = Evaluate(session, path);
            if (Allows(submission)) return null;
            Debug.Log($"CodeAssist: {path} not applied: {submission} at Apply");
            string name = display ?? path;
            // Sent back and untouched since: the agent hasn't changed it, it has yet to.
            if (submission == Submission.Returned)
                return $"{name} was sent back to the agent; it can be applied once the agent submits it again";
            if (submission == Submission.NotSubmitted)
            {
                if (IsBusy(session.Root, path)) return $"{name} can't be applied yet: the agent is still writing it.";
                // Nothing the agent submitted (or nothing a hash vouches for): not "changed after submitting".
                if (session.Tickets.LatestFor(path) is not { File.Sha256: not null })
                    return $"{name} can't be applied yet: the agent hasn't submitted it.";
            }
            return $"{name}: the agent changed it after submitting it; it can be applied once the agent submits it again";
        }

        /// <summary>
        /// <see cref="RefuseUnlessSubmitted(CodeAssistSession, string, string?)"/>, and the file must still be the content
        /// review showed (<paramref name="reviewed"/>: the hash the item was stamped with, or the one captured when the
        /// developer confirmed the Apply). A file the agent changed and submitted again since is submitted, but nobody has
        /// looked at that content: it isn't applied until review shows it. This is the check every Apply makes.
        /// </summary>
        public static string? RefuseUnlessSubmitted(CodeAssistSession session, string path, string? display, ReviewPin reviewed)
        {
            if (RefuseUnlessSubmitted(session, path, display) is { } refusal) return refusal;
            string name = display ?? path;
            string hash;
            try { hash = ReviewState.HashOf(session.Root, path); }
            catch (AgentFileBusyException) { return $"{name} can't be applied yet: the agent is still writing it."; }
            if (reviewed.Sha256 == hash) return null;
            Debug.Log($"CodeAssist: {path} not applied: it isn't the content review showed any more");
            return ChangedSinceReview(name);
        }

        /// <summary>Why a change that is submitted (or held) still isn't applied: its content isn't what review showed.</summary>
        public static string ChangedSinceReview(string name) => $"{name} changed since you reviewed it: check it again before applying.";

        private static bool IsBusy(string root, string path)
        {
            try { ReviewState.HashOf(root, path); return false; }
            catch (AgentFileBusyException) { return true; }
        }

        /// <summary>
        /// <see cref="RefuseUnlessSubmitted"/> for the other files whose content a plan saves
        /// (<see cref="Managed.ManagedPlan.ContentFiles"/>): the first that is a change (<paramref name="isChanged"/>) and isn't
        /// submitted as it is now (or held) refuses the Apply. One that isn't a change is what was synced: nothing of the agent's.
        /// <paramref name="display"/>: the definition being applied, for the message.
        /// </summary>
        public static string? RefuseUnlessContentSubmitted(CodeAssistSession session, string display, IEnumerable<string> contentFiles, Func<string, bool> isChanged) =>
            RefuseUnlessContent(session, display, contentFiles, isChanged, null);

        /// <summary>
        /// <see cref="RefuseUnlessContentSubmitted(CodeAssistSession, string, IEnumerable{string}, Func{string, bool})"/>, and each
        /// of those files that is a change must still be the content review showed (<paramref name="reviewed"/>: pinned with
        /// the definition's own hash). One with no pinned hash wasn't shown as part of this change: refused. One that isn't a
        /// change (any more: an earlier round applied it and read it back) is what the database has, and isn't compared.
        /// </summary>
        public static string? RefuseUnlessContentSubmitted(CodeAssistSession session, string display, IEnumerable<string> contentFiles, Func<string, bool> isChanged, ReviewPin reviewed) =>
            RefuseUnlessContent(session, display, contentFiles, isChanged, reviewed);

        private static string? RefuseUnlessContent(CodeAssistSession session, string display, IEnumerable<string> contentFiles, Func<string, bool> isChanged, ReviewPin? reviewed)
        {
            foreach (string file in contentFiles)
            {
                if (!isChanged(file)) continue;
                var submission = Evaluate(session, file, out string? hash);
                if (!Allows(submission))
                {
                    Debug.Log($"CodeAssist: {display} not applied: it saves {file}, which is {submission} at Apply");
                    return $"{display} can't be applied yet: it saves {file}, which the agent hasn't submitted (or changed after submitting).";
                }
                if (reviewed == null) continue;
                if (hash != null && reviewed.ContentHash(file) == hash) continue;
                Debug.Log($"CodeAssist: {display} not applied: it saves {file}, which isn't the content review showed any more");
                return $"{display} changed since you reviewed it ({file}): check it again before applying.";
            }
            return null;
        }

        /// <summary><see cref="RefuseUnlessContentSubmitted(CodeAssistSession, string, IEnumerable{string}, Func{string, bool})"/> against the session's current changes.</summary>
        public static string? RefuseUnlessContentSubmitted(CodeAssistSession session, string display, IReadOnlyCollection<string> contentFiles, ReviewPin reviewed)
        {
            if (contentFiles.Count == 0) return null;
            var changed = new HashSet<string>(session.Repository.Changes().Select(c => TicketStore.NormalizePath(c.Path)), StringComparer.OrdinalIgnoreCase);
            return RefuseUnlessContentSubmitted(session, display, contentFiles, f => changed.Contains(TicketStore.NormalizePath(f)), reviewed);
        }
    }

    /// <summary>
    /// The content review showed of a change: the file's hash when the item was last stamped
    /// (<see cref="ReviewPlanner.ReadStamps"/>), and the hashes of the other files its Apply saves
    /// (<see cref="Managed.ManagedPlan.ContentFiles"/>), read at the same time. Apply compares the files with it
    /// (<see cref="SubmissionGate.RefuseUnlessSubmitted(CodeAssistSession, string, string?, ReviewPin)"/>): being submitted
    /// isn't enough, it must be the content the developer could see. Immutable.
    /// </summary>
    public sealed class ReviewPin
    {
        private static readonly IReadOnlyDictionary<string, string> NoContent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Nothing was shown (a new item, or one whose file was being written): any Apply against it is refused.</summary>
        public static readonly ReviewPin None = new(null, null);

        /// <param name="content">Content files' hashes by path; copied.</param>
        public ReviewPin(string? sha256, IEnumerable<KeyValuePair<string, string>>? content)
        {
            Sha256 = sha256;
            if (content == null) { Content = NoContent; return; }
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, hash) in content) map[TicketStore.NormalizePath(path)] = hash;
            Content = map.Count == 0 ? NoContent : map;
        }

        /// <summary>The file's own hash (<see cref="ReviewState.HashOf"/>); null when it couldn't be read.</summary>
        public string? Sha256 { get; }

        /// <summary>The pinned hashes of other files, by normalized path (compared ignoring case).</summary>
        public IReadOnlyDictionary<string, string> Content { get; }

        /// <summary>The pinned hash of another file this change's Apply saves; null when it wasn't pinned.</summary>
        public string? ContentHash(string path) => Content.TryGetValue(TicketStore.NormalizePath(path), out string? hash) ? hash : null;

        public bool SameAs(ReviewPin other) =>
            Sha256 == other.Sha256 && Content.Count == other.Content.Count &&
            Content.All(e => other.Content.TryGetValue(e.Key, out string? hash) && hash == e.Value);

        /// <summary>Reads the pin for a file whose own hash is <paramref name="sha256"/>: hashes each content file now (one being written is left out).</summary>
        public static ReviewPin Read(string root, string? sha256, IEnumerable<string>? contentFiles)
        {
            if (contentFiles == null) return sha256 == null ? None : new ReviewPin(sha256, null);
            var content = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in contentFiles)
            {
                try { content[TicketStore.NormalizePath(file)] = ReviewState.HashOf(root, file); }
                catch (AgentFileBusyException) { Debug.Log($"CodeAssist: {file} not pinned: it's being written"); }
                catch (IOException ex) { Debug.Log($"CodeAssist: {file} not pinned: {ex.Message}"); }
            }
            return new ReviewPin(sha256, content);
        }
    }

    /// <summary>
    /// What review showed of every listed change at one moment: taken when an Apply starts (before its confirmation), and
    /// used for all of that Apply's rounds. A later round plans again and its items are stamped with the files as they are
    /// then; the Apply still compares with what the developer confirmed. Immutable.
    /// </summary>
    public sealed class ReviewPins
    {
        private readonly Dictionary<string, ReviewPin> byPath = new(StringComparer.OrdinalIgnoreCase);

        private ReviewPins() { }

        /// <summary>
        /// Captures the items' stamps (no file is read). Each change's pin also knows every other listed change's hash, for
        /// a content file its plan only names once what it waits on is applied (its own content pins win).
        /// </summary>
        public static ReviewPins Capture(IEnumerable<ReviewItem> items)
        {
            var list = items.ToList();
            var own = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in list)
                if (item.Reviewed.Sha256 is { } hash) own[TicketStore.NormalizePath(item.Path)] = hash;
            var pins = new ReviewPins();
            foreach (var item in list)
                pins.byPath[TicketStore.NormalizePath(item.Path)] = new ReviewPin(item.Reviewed.Sha256, own.Concat(item.Reviewed.Content));
            return pins;
        }

        /// <summary>The pin captured for the change at this item's path; <see cref="ReviewPin.None"/> for one that wasn't listed then.</summary>
        public ReviewPin For(ReviewItem item) => For(item.Path);

        public ReviewPin For(string path) => byPath.TryGetValue(TicketStore.NormalizePath(path), out var pin) ? pin : ReviewPin.None;

        /// <summary>Whether the change at <paramref name="path"/> was listed when these were captured.</summary>
        public bool Has(string path) => byPath.ContainsKey(TicketStore.NormalizePath(path));
    }
}
