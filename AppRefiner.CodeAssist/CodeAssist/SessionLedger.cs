using AppRefiner.ProjectSync;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AppRefiner.CodeAssist
{
    /// <summary>
    /// A code assist session's own state, kept until End Session (across AppRefiner and App Designer restarts):
    /// the commit it started from, the agent's progress notes, failed-Apply counts, files the developer has taken
    /// over (holds), and what review settled this session (the Applied history). Paths compare as
    /// <see cref="TicketStore.SamePath"/> does. Saved on every change (to a file beside it, then swapped in); a file that
    /// can't be read is never saved over (<see cref="IsReadOnly"/>). Thread-safe.
    /// </summary>
    public sealed class SessionLedger
    {
        public const string FileName = SyncPaths.MetaDir + "/session.json";

        /// <summary>
        /// A file the developer is fixing: why, the agent's text if it handed the file over, and since when.
        /// <see cref="Sha256"/>: the file's content hash (<see cref="ReviewState.HashOf"/>) when the hold was made or last
        /// taken. A developer's hold vouches for that content only: a file written since isn't theirs to apply unseen
        /// (<see cref="SubmissionGate.Evaluate(CodeAssistSession, string)"/>). <see cref="SetHold"/> fills it in when it's
        /// left null; empty when the file couldn't be read then (it matches nothing). A session.json from before holds had
        /// a hash gets one when it loads: the hold counts as matching the file as it is then.
        /// </summary>
        public sealed record Hold(string Reason, string? AgentText, DateTime SinceUtc, bool HandedOffByAgent, string? Sha256 = null);

        /// <summary>
        /// A file this session settled through review. <see cref="BeforeCommit"/> is the commit holding the file as it was
        /// before the agent's first change this session (null: no such commit, the file is new); a later settle keeps it, so
        /// the diff stays cumulative. <see cref="Earlier"/> holds the previous settles of the path, most recent first.
        /// </summary>
        public sealed record SettledEntry(string Path, string? BeforeCommit, string AfterCommit, TicketOutcome Outcome, DateTime AtUtc,
            int? TicketId, IReadOnlyList<SettledEntry>? Earlier);

        private sealed record ProgressNote(string Note, DateTime AtUtc);

        private sealed class State
        {
            public string? StartCommit { get; set; }
            public DateTime? StartedUtc { get; set; }
            public bool Ended { get; set; }
            public Dictionary<string, ProgressNote> Progress { get; set; } = NewMap<ProgressNote>();
            public Dictionary<string, int> Failures { get; set; } = NewMap<int>();
            public Dictionary<string, Hold> Holds { get; set; } = NewMap<Hold>();
            public List<SettledEntry> History { get; set; } = new();
        }

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() },
        };

        private readonly string root;
        private readonly object sync = new();
        private State state;

        public SessionLedger(string root)
        {
            this.root = root;
            state = Load(root, out bool readOnly);
            IsReadOnly = readOnly;
            StampOldHolds();
        }

        /// <summary>
        /// Holds from before they kept a content hash: each takes the file's hash as it is now, the first time it loads
        /// (saved, so a later load doesn't stamp it again with whatever the file is by then).
        /// </summary>
        private void StampOldHolds()
        {
            lock (sync)
            {
                var old = state.Holds.Where(h => h.Value.Sha256 == null).Select(h => h.Key).ToList();
                if (old.Count == 0) return;
                foreach (string key in old) state.Holds[key] = state.Holds[key] with { Sha256 = HashNow(key) };
                Debug.Log($"CodeAssist: {old.Count} hold(s) from before holds kept a content hash now hold the file as it is: {string.Join(", ", old)}");
                SaveLocked();
            }
        }

        /// <summary>The file's content hash now; empty (it matches no content) when the file can't be read: the agent is writing it.</summary>
        private string HashNow(string path)
        {
            try { return ReviewState.HashOf(root, path); }
            catch (Exception ex) when (ex is AgentFileBusyException or IOException or UnauthorizedAccessException)
            {
                Debug.Log($"CodeAssist: the hold on {path} has no content hash: {ex.Message}");
                return string.Empty;
            }
        }

        /// <summary>
        /// session.json exists but couldn't be read when this ledger loaded (locked, or it doesn't parse and couldn't be
        /// moved aside): the ledger works in memory, starting empty, and never saves over the file (its history and holds).
        /// The next load reads it again.
        /// </summary>
        public bool IsReadOnly { get; }

        /// <summary>Raised (any thread) after every change is saved, for the windows.</summary>
        public event Action? Changed;

        // ---- Lifecycle

        public string? StartCommit { get { lock (sync) return state.StartCommit; } }

        public DateTime? StartedUtc { get { lock (sync) return state.StartedUtc; } }

        /// <summary>A session has begun and not been ended.</summary>
        public bool IsActive { get { lock (sync) return state.StartCommit != null && !state.Ended; } }

        /// <summary>Starts a session from this commit, clearing anything left from an earlier one.</summary>
        public void Begin(string startCommit) => Update(() =>
        {
            state = new State { StartCommit = startCommit, StartedUtc = DateTime.UtcNow };
            return true;
        });

        /// <summary>Ends the session: clears its state (not the files or git history).</summary>
        public void End() => Update(() =>
        {
            state = new State { Ended = true };
            return true;
        });

        // ---- Progress notes

        public void SetProgress(IEnumerable<string> paths, string note)
        {
            var list = paths.ToList();
            Update(() =>
            {
                var now = DateTime.UtcNow;
                foreach (var path in list) state.Progress[Key(path)] = new ProgressNote(note, now);
                return list.Count > 0;
            });
        }

        public (string Note, DateTime AtUtc)? ProgressFor(string path)
        {
            lock (sync) return state.Progress.TryGetValue(Key(path), out var p) ? (p.Note, p.AtUtc) : null;
        }

        public void ClearProgress(string path) => Update(() => state.Progress.Remove(Key(path)));

        // ---- Failed-Apply counts

        public int FailureCount(string path)
        {
            lock (sync) return state.Failures.TryGetValue(Key(path), out int n) ? n : 0;
        }

        /// <summary>Counts one more failed Apply for the file; returns the new count.</summary>
        public int RecordFailure(string path)
        {
            int count = 0;
            Update(() =>
            {
                string key = Key(path);
                count = (state.Failures.TryGetValue(key, out int n) ? n : 0) + 1;
                state.Failures[key] = count;
                return true;
            });
            return count;
        }

        public void ClearFailures(string path) => Update(() => state.Failures.Remove(Key(path)));

        // ---- Developer holds

        /// <summary>Holds the file. A hold given without a content hash takes the file's as it is now (<see cref="Hold.Sha256"/>).</summary>
        public void SetHold(string path, Hold hold)
        {
            if (hold.Sha256 == null) hold = hold with { Sha256 = HashNow(path) };
            Update(() =>
            {
                state.Holds[Key(path)] = hold;
                return true;
            });
        }

        public Hold? HoldFor(string path)
        {
            lock (sync) return state.Holds.TryGetValue(Key(path), out var hold) ? hold : null;
        }

        /// <summary>Ends the file's hold; returns it, or null if it had none.</summary>
        public Hold? ReleaseHold(string path)
        {
            Hold? released = null;
            Update(() => state.Holds.Remove(Key(path), out released));
            return released;
        }

        // ---- Settled history

        /// <summary>
        /// Records that review settled the file. Settled again (it had become a change again), the entry keeps its first
        /// <see cref="SettledEntry.BeforeCommit"/>, takes the new commit, outcome and ticket, and keeps the previous settle in
        /// <see cref="SettledEntry.Earlier"/>; it stays where it was in <see cref="History"/>.
        /// </summary>
        public void RecordSettled(string path, string? beforeCommit, string afterCommit, TicketOutcome outcome, int? ticketId) => Update(() =>
        {
            string key = Key(path);
            int index = state.History.FindIndex(e => TicketStore.SamePath(e.Path, key));
            if (index < 0)
            {
                state.History.Add(new SettledEntry(key, beforeCommit, afterCommit, outcome, DateTime.UtcNow, ticketId, null));
                return true;
            }
            var previous = state.History[index];
            var earlier = new List<SettledEntry> { previous with { Earlier = null } };
            if (previous.Earlier != null) earlier.AddRange(previous.Earlier);
            state.History[index] = new SettledEntry(previous.Path, previous.BeforeCommit, afterCommit, outcome, DateTime.UtcNow, ticketId, earlier);
            return true;
        });

        /// <summary>What this session settled, ordered by first settle.</summary>
        public IReadOnlyList<SettledEntry> History()
        {
            lock (sync) return state.History.ToList();
        }

        /// <summary>Whether the settled file was new, changed or deleted, from its content at the entry's before and after commits.</summary>
        public static FileChange ChangeKind(SessionRepository repo, SettledEntry e)
        {
            bool before = e.BeforeCommit != null && repo.ContentAt(e.BeforeCommit, e.Path) != null;
            bool after = repo.ContentAt(e.AfterCommit, e.Path) != null;
            if (!before && after) return FileChange.Added;
            if (before && !after) return FileChange.Deleted;
            return FileChange.Modified;
        }

        /// <summary>
        /// Drops holds and failure counts for files that aren't changes any more. History stays, and so do progress notes:
        /// the agent reports progress on files it is only starting on (submitting and settling clear those).
        /// </summary>
        public void Prune(IEnumerable<string> changedPaths)
        {
            var keep = new HashSet<string>(changedPaths.Select(Key), StringComparer.OrdinalIgnoreCase);
            Update(() => RemoveExcept(state.Failures, keep) | RemoveExcept(state.Holds, keep));
        }

        // ---- Plumbing

        private static string Key(string path) => TicketStore.NormalizePath(path);

        private static Dictionary<string, T> NewMap<T>() => new(StringComparer.OrdinalIgnoreCase);

        private static bool RemoveExcept<T>(Dictionary<string, T> map, HashSet<string> keep)
        {
            var gone = map.Keys.Where(k => !keep.Contains(k)).ToList();
            foreach (var key in gone) map.Remove(key);
            return gone.Count > 0;
        }

        /// <summary>
        /// Applies a change under the lock; when it reports that something changed, saves and then raises
        /// <see cref="Changed"/> outside the lock. A no-op (clearing what isn't there) neither saves nor raises.
        /// </summary>
        private void Update(Func<bool> change)
        {
            lock (sync)
            {
                if (!change()) return;
                SaveLocked();
            }
            RaiseChanged();
        }

        private void RaiseChanged()
        {
            try { Changed?.Invoke(); }
            catch (Exception ex) { Debug.LogException(ex, "CodeAssist: a session ledger Changed handler failed"); }
        }

        /// <summary>
        /// Reads the saved state. A file that doesn't parse is moved aside to <c>session.json.corrupt</c> (replacing an
        /// older one) so the next save can't destroy it, and the session starts empty. A file that can't be read (locked)
        /// after a few tries: empty too, but <paramref name="readOnly"/>, so nothing is saved over the history and holds it has.
        /// </summary>
        private static State Load(string root, out bool readOnly)
        {
            readOnly = false;
            string path = SyncPaths.Absolute(root, FileName);
            string? text = StateFiles.Read(path, out bool unreadable);
            if (unreadable)
            {
                readOnly = true;
                Debug.Log($"CodeAssist: {FileName} can't be read now: the session's state isn't saved until it's loaded again (nothing is written over it)");
                return new State();
            }
            if (text == null) return new State();
            try
            {
                var loaded = JsonSerializer.Deserialize<State>(text, JsonOptions) ?? new State();
                // The serializer builds ordinal dictionaries; keys compare ignoring case.
                loaded.Progress = new Dictionary<string, ProgressNote>(loaded.Progress ?? new(), StringComparer.OrdinalIgnoreCase);
                loaded.Failures = new Dictionary<string, int>(loaded.Failures ?? new(), StringComparer.OrdinalIgnoreCase);
                loaded.Holds = new Dictionary<string, Hold>(loaded.Holds ?? new(), StringComparer.OrdinalIgnoreCase);
                loaded.History ??= new();
                return loaded;
            }
            catch (Exception ex)
            {
                // Not moved aside: saving would destroy the only copy.
                if (!StateFiles.MoveAside(path, ex.Message)) readOnly = true;
                return new State();
            }
        }

        private bool saveSkippedLogged;

        private void SaveLocked()
        {
            if (IsReadOnly)
            {
                // The file couldn't be read when this ledger loaded: what it holds isn't in memory, so it isn't replaced.
                if (!saveSkippedLogged) Debug.Log($"CodeAssist: {FileName} not saved: it couldn't be read when the session loaded (kept as it is)");
                saveSkippedLogged = true;
                return;
            }
            try
            {
                // Written beside it, then swapped in: a crash mid-write leaves the old file whole.
                StateFiles.WriteAtomic(SyncPaths.Absolute(root, FileName), JsonSerializer.Serialize(state, JsonOptions));
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: couldn't write {FileName}: {ex.Message}");
            }
        }
    }
}
