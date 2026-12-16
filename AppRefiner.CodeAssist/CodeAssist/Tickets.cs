using AppRefiner.ProjectSync;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AppRefiner.CodeAssist
{
    /// <summary>What the developer did with one submitted file.</summary>
    public enum TicketOutcome
    {
        /// <summary>Saved in App Designer as the agent wrote it, or marked done.</summary>
        Accepted,
        /// <summary>Saved in App Designer, but not as the agent wrote it (edited, or the change undone).</summary>
        AcceptedWithChanges,
        /// <summary>Rejected in review, with the developer's reason if they gave one.</summary>
        Declined,
        /// <summary>The agent submitted the file again in a later ticket.</summary>
        Superseded,
        /// <summary>Sent back to the agent to fix (an Apply failed), with what went wrong.</summary>
        Returned,
    }

    /// <summary>Who opened a ticket.</summary>
    public enum TicketOrigin
    {
        /// <summary>The agent, with submit_changes.</summary>
        Agent = 0,
        /// <summary>The developer imported the files (a zip).</summary>
        Import,
        /// <summary>The developer treated the files as submitted.</summary>
        Developer,
    }

    public sealed class TicketFile
    {
        public string Path { get; set; } = string.Empty;

        /// <summary>The file's content hash when it was submitted (<see cref="ReviewState.HashOf"/>); null in tickets from before hashes were kept.</summary>
        public string? Sha256 { get; set; }

        public TicketOutcome? Outcome { get; set; }
        public string? Detail { get; set; }

        /// <summary>The agent has been told this file's outcome on its own (a Returned file, while its ticket may still be open).</summary>
        public bool Reported { get; set; }
    }

    /// <summary>The developer's answer to a definition request.</summary>
    public enum RequestAnswer
    {
        /// <summary>Done in App Designer, checked against the database and re-synced.</summary>
        Done,
        /// <summary>Not now: the request stays open, listed in the session, until done or declined.</summary>
        Deferred,
        /// <summary>Won't be done, with the developer's reason if they gave one.</summary>
        Declined,
    }

    /// <summary>
    /// request_definition_work: App Designer work the agent can't do itself (a new field, a record
    /// change...), as ordered steps for the developer.
    /// </summary>
    public sealed class DefinitionRequest
    {
        public string Reason { get; set; } = string.Empty;
        public List<string> Steps { get; set; } = new();

        /// <summary>Session files that need the work done first.</summary>
        public List<string> DependentFiles { get; set; } = new();

        /// <summary>Definitions ("kind:name", as get_definition takes them) that must exist when it's done; re-synced on Done.</summary>
        public List<string> Verify { get; set; } = new();

        public bool CanDefer { get; set; }
        public RequestAnswer? Answer { get; set; }
        public string? Detail { get; set; }

        /// <summary>Files re-synced when it was done.</summary>
        public List<string> Synced { get; set; } = new();

        /// <summary>The agent has been told it was deferred.</summary>
        public bool DeferralReported { get; set; }
    }

    /// <summary>
    /// One request the agent made of the developer: a submit_changes call (the files it asked the
    /// developer to accept, and what happened to each) or a request_definition_work call.
    /// </summary>
    public sealed class Ticket
    {
        public int Id { get; set; }
        public string Summary { get; set; } = string.Empty;
        public TicketOrigin Origin { get; set; }
        public DateTime SubmittedUtc { get; set; }
        public DateTime? ClosedUtc { get; set; }
        public List<TicketFile> Files { get; set; } = new();

        /// <summary>Set for a definition request (which has no files).</summary>
        public DefinitionRequest? Request { get; set; }

        /// <summary>The agent has been told it closed.</summary>
        public bool Reported { get; set; }

        [JsonIgnore] public bool IsOpen => ClosedUtc == null;

        /// <summary>A file in it was sent back to the agent.</summary>
        [JsonIgnore] public bool AnyReturned => Files.Any(f => f.Outcome == TicketOutcome.Returned);

        /// <summary>
        /// The developer answered (closed, a definition request deferred, or a file sent back): the agent's wait is over.
        /// </summary>
        [JsonIgnore] public bool IsAnswered => !IsOpen || Request?.Answer == RequestAnswer.Deferred || AnyReturned;
    }

    /// <summary>
    /// A session's tickets, in .apprefiner/tickets.json (so they survive closing AppRefiner, and a crash: saved to a file
    /// beside it and swapped in; one that doesn't parse is kept as tickets.json.corrupt; one that can't be read is never
    /// saved over, <see cref="IsReadOnly"/>). Ticket ids are never handed out twice, whatever happened to the file. A ticket
    /// closes when every file in it is settled: read back after a save, marked done, rejected, sent
    /// back to the agent, or submitted again. Closed tickets the agent hasn't been told about go out with its next call.
    /// Thread-safe.
    /// </summary>
    public sealed class TicketStore
    {
        public const string FileName = SyncPaths.MetaDir + "/tickets.json";
        private const int KeepClosed = 50;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() },
        };

        private readonly string root;
        private readonly object sync = new();
        private readonly Dictionary<int, TaskCompletionSource<Ticket>> waiters = new();
        private State state;

        private sealed class State
        {
            public int NextId { get; set; } = 1;
            public List<Ticket> Tickets { get; set; } = new();
        }

        public TicketStore(string root)
        {
            this.root = root;
            state = Load(root, out bool readOnly);
            IsReadOnly = readOnly;
        }

        /// <summary>
        /// tickets.json exists but couldn't be read when this store loaded (locked, or it doesn't parse and couldn't be moved
        /// aside): the store works in memory, starting empty, and never saves over the file. The next load reads it again.
        /// </summary>
        public bool IsReadOnly { get; }

        /// <summary>Raised (any thread) when tickets open or close, for the windows.</summary>
        public event Action? Changed;

        /// <summary>
        /// Opens a ticket for these files, each with its content hash; an open ticket that has any of them
        /// gets them marked superseded. Only the agent's tickets are reported to it: the developer's own
        /// (imported, treated as submitted) start out reported.
        /// </summary>
        public Ticket Create(string summary, IReadOnlyList<(string Path, string Sha256)> files, TicketOrigin origin = TicketOrigin.Agent)
        {
            Ticket ticket;
            var closed = new List<Ticket>();
            bool reported = origin != TicketOrigin.Agent;
            lock (sync)
            {
                ticket = new Ticket
                {
                    Id = state.NextId++,
                    Summary = summary,
                    Origin = origin,
                    SubmittedUtc = DateTime.UtcNow,
                    Files = files.Select(f => new TicketFile { Path = f.Path, Sha256 = f.Sha256, Reported = reported }).ToList(),
                    Reported = reported,
                };
                foreach (var (path, _) in files)
                    if (SettleLocked(path, TicketOutcome.Superseded, $"submitted again in ticket {ticket.Id}") is { } done) closed.Add(done);
                state.Tickets.Add(ticket);
                SaveLocked();
            }
            Signal(closed);
            return ticket;
        }

        /// <summary>Opens a definition request.</summary>
        public Ticket CreateRequest(string title, DefinitionRequest request)
        {
            Ticket ticket;
            lock (sync)
            {
                ticket = new Ticket { Id = state.NextId++, Summary = title, SubmittedUtc = DateTime.UtcNow, Request = request };
                state.Tickets.Add(ticket);
                SaveLocked();
            }
            Signal(Array.Empty<Ticket>());
            return ticket;
        }

        /// <summary>
        /// Records the developer's answer to a definition request: Done and Declined close it, Deferred
        /// leaves it open. Ends the agent's wait either way. False if it isn't an open request.
        /// </summary>
        public bool Answer(int id, RequestAnswer answer, string? detail, IReadOnlyList<string>? synced = null)
        {
            Ticket? ticket;
            lock (sync)
            {
                ticket = state.Tickets.FirstOrDefault(t => t.Id == id && t.IsOpen && t.Request != null);
                if (ticket == null) return false;
                var request = ticket.Request!;
                if (answer == RequestAnswer.Deferred && request.Answer == RequestAnswer.Deferred) return true;
                request.Answer = answer;
                request.Detail = detail;
                if (synced != null) request.Synced = synced.ToList();
                if (answer == RequestAnswer.Deferred) request.DeferralReported = false;
                else ticket.ClosedUtc = DateTime.UtcNow;
                SaveLocked();
            }
            Debug.Log($"CodeAssist: definition request {id} answered {answer}{(detail != null ? ": " + detail : "")}");
            Signal(new[] { ticket });
            return true;
        }

        /// <summary>Open definition requests, oldest first.</summary>
        public List<Ticket> OpenRequests()
        {
            lock (sync) return state.Tickets.Where(t => t.IsOpen && t.Request != null).OrderBy(t => t.Id).ToList();
        }

        public Ticket? Get(int id)
        {
            lock (sync) return state.Tickets.FirstOrDefault(t => t.Id == id);
        }

        /// <summary>Requests deferred since the agent last heard; marks them told.</summary>
        public List<Ticket> TakeDeferredUnreported()
        {
            lock (sync)
            {
                var taken = state.Tickets.Where(t => t.IsOpen && t.Request is { Answer: RequestAnswer.Deferred, DeferralReported: false }).ToList();
                if (taken.Count == 0) return taken;
                foreach (var t in taken) t.Request!.DeferralReported = true;
                SaveLocked();
                return taken;
            }
        }

        /// <summary>The agent has been told about this ticket's answer (in the answer to its own call).</summary>
        public void MarkAnswerReported(int id)
        {
            lock (sync)
            {
                var ticket = state.Tickets.FirstOrDefault(t => t.Id == id);
                if (ticket == null) return;
                if (!ticket.IsOpen) ticket.Reported = true;
                else if (ticket.Request?.Answer == RequestAnswer.Deferred) ticket.Request.DeferralReported = true;
                else return;
                SaveLocked();
            }
        }

        /// <summary>The open ticket a file is in, if any.</summary>
        public Ticket? OpenFor(string path)
        {
            lock (sync) return OpenForLocked(path);
        }

        /// <summary>The newest ticket entry for a file, open or closed, settled or not.</summary>
        public (Ticket Ticket, TicketFile File)? LatestFor(string path)
        {
            lock (sync)
            {
                foreach (var ticket in state.Tickets.OrderByDescending(t => t.Id))
                    if (ticket.Files.LastOrDefault(f => SamePath(f.Path, path)) is { } file) return (ticket, file);
                return null;
            }
        }

        /// <summary>
        /// Records what happened to a submitted file (no-op if it isn't in an open ticket). A file sent
        /// back (Returned) ends the agent's wait at once, even though the ticket stays open.
        /// </summary>
        public void Settle(string path, TicketOutcome outcome, string detail)
        {
            Ticket? answered;
            lock (sync)
            {
                var open = OpenForLocked(path);
                answered = SettleLocked(path, outcome, detail) ?? (outcome == TicketOutcome.Returned ? open : null);
                SaveLocked();
            }
            Signal(answered == null ? Array.Empty<Ticket>() : new[] { answered });
        }

        /// <summary>Waits until the ticket is answered (closed, a request deferred, or a file sent back) or the time is up; the ticket either way.</summary>
        public async Task<Ticket> WaitAsync(int id, TimeSpan timeout, CancellationToken cancellation)
        {
            TaskCompletionSource<Ticket> waiter;
            lock (sync)
            {
                var ticket = state.Tickets.FirstOrDefault(t => t.Id == id) ?? throw new ArgumentException($"No ticket {id}.");
                if (ticket.IsAnswered) return ticket;
                if (!waiters.TryGetValue(id, out waiter!))
                {
                    waiter = new TaskCompletionSource<Ticket>(TaskCreationOptions.RunContinuationsAsynchronously);
                    waiters[id] = waiter;
                }
            }
            try
            {
                await waiter.Task.WaitAsync(timeout, cancellation).ConfigureAwait(false);
            }
            catch (TimeoutException) { /* still open */ }
            lock (sync) return state.Tickets.First(t => t.Id == id);
        }

        /// <summary>The agent has been told about this ticket (in the answer to its own call).</summary>
        public void MarkReported(int id)
        {
            lock (sync)
            {
                var ticket = state.Tickets.FirstOrDefault(t => t.Id == id);
                if (ticket == null || ticket.IsOpen || ticket.Reported) return;
                ticket.Reported = true;
                MarkReturnedLocked(ticket);
                SaveLocked();
            }
        }

        /// <summary>The agent has been told about this ticket's returned files (in the answer to its own call).</summary>
        public void MarkFilesReported(int id)
        {
            lock (sync)
            {
                if (state.Tickets.FirstOrDefault(t => t.Id == id) is { } ticket && MarkReturnedLocked(ticket)) SaveLocked();
            }
        }

        /// <summary>Closed tickets the agent hasn't been told about; marks them told (their returned files too).</summary>
        public List<Ticket> TakeClosedUnreported()
        {
            lock (sync)
            {
                var taken = state.Tickets.Where(t => !t.IsOpen && !t.Reported).ToList();
                if (taken.Count == 0) return taken;
                foreach (var t in taken)
                {
                    t.Reported = true;
                    MarkReturnedLocked(t);
                }
                SaveLocked();
                return taken;
            }
        }

        /// <summary>Files sent back to the agent that it hasn't been told about, open ticket or closed; marks them told.</summary>
        public List<(int TicketId, TicketFile File)> TakeReturnedUnreported()
        {
            lock (sync)
            {
                var taken = state.Tickets
                    .SelectMany(t => t.Files.Where(f => f.Outcome == TicketOutcome.Returned && !f.Reported).Select(f => (t.Id, f)))
                    .ToList();
                if (taken.Count == 0) return taken;
                foreach (var (_, file) in taken) file.Reported = true;
                SaveLocked();
                return taken;
            }
        }

        /// <summary>
        /// One ticket's files sent back to the agent that it hasn't been told about; marks them told. For the call that
        /// waited on the ticket: taken in one step, so a call running meanwhile can't report the same files
        /// (<see cref="TakeReturnedUnreported"/>).
        /// </summary>
        public List<TicketFile> TakeReturnedFor(int id)
        {
            lock (sync)
            {
                var taken = state.Tickets.FirstOrDefault(t => t.Id == id)?.Files
                    .Where(f => f.Outcome == TicketOutcome.Returned && !f.Reported).ToList() ?? new List<TicketFile>();
                if (taken.Count == 0) return taken;
                foreach (var file in taken) file.Reported = true;
                SaveLocked();
                return taken;
            }
        }

        /// <summary>Open tickets, then the most recently closed.</summary>
        public (List<Ticket> Open, List<Ticket> Closed) List(int closedCount = 20)
        {
            lock (sync)
                return (state.Tickets.Where(t => t.IsOpen).ToList(),
                        state.Tickets.Where(t => !t.IsOpen).OrderByDescending(t => t.ClosedUtc).Take(closedCount).ToList());
        }

        private Ticket? OpenForLocked(string path) =>
            state.Tickets.FirstOrDefault(t => t.IsOpen && t.Files.Any(f => f.Outcome == null && SamePath(f.Path, path)));

        /// <summary>Settles the file in its open ticket; the ticket if that closed it.</summary>
        private Ticket? SettleLocked(string path, TicketOutcome outcome, string detail)
        {
            var ticket = OpenForLocked(path);
            if (ticket == null) return null;
            var file = ticket.Files.First(f => f.Outcome == null && SamePath(f.Path, path));
            file.Outcome = outcome;
            file.Detail = detail;
            if (ticket.Files.Any(f => f.Outcome == null)) return null;
            ticket.ClosedUtc = DateTime.UtcNow;
            Debug.Log($"CodeAssist: ticket {ticket.Id} closed: " + string.Join(", ", ticket.Files.Select(f => $"{f.Path} {f.Outcome}")));
            return ticket;
        }

        /// <summary>Marks the ticket's returned files told; whether any weren't.</summary>
        private static bool MarkReturnedLocked(Ticket ticket)
        {
            bool changed = false;
            foreach (var file in ticket.Files.Where(f => f.Outcome == TicketOutcome.Returned && !f.Reported))
            {
                file.Reported = true;
                changed = true;
            }
            return changed;
        }

        /// <summary>
        /// Ends the waits of these answered tickets (closed, a request deferred, or a file sent back while the ticket
        /// stays open) and tells the windows.
        /// </summary>
        private void Signal(IReadOnlyCollection<Ticket> answered)
        {
            foreach (var ticket in answered)
            {
                TaskCompletionSource<Ticket>? waiter;
                lock (sync) waiters.Remove(ticket.Id, out waiter);
                waiter?.TrySetResult(ticket);
            }
            try { Changed?.Invoke(); }
            catch (Exception ex) { Debug.LogException(ex, "CodeAssist: a ticket Changed handler failed"); }
        }

        /// <summary>A session path as tickets and the session ledger compare it: forward slashes (compared ignoring case).</summary>
        internal static string NormalizePath(string path) => path.Replace('\\', '/');

        internal static bool SamePath(string a, string b) =>
            string.Equals(NormalizePath(a), NormalizePath(b), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Reads the saved tickets. No file: empty. A file that doesn't parse (cut off by a crash mid-write, from before saves
        /// were atomic) is moved aside to <c>tickets.json.corrupt</c> and the store starts empty. A file that can't be read
        /// (locked) after a few tries: empty too, but <paramref name="readOnly"/>, so nothing is saved over what it holds.
        /// Starting empty never starts the ids over: see <see cref="NextIdWhenStartingEmpty"/>.
        /// </summary>
        private static State Load(string root, out bool readOnly)
        {
            readOnly = false;
            string path = SyncPaths.Absolute(root, FileName);
            string? text = StateFiles.Read(path, out bool unreadable);
            if (unreadable)
            {
                readOnly = true;
                Debug.Log($"CodeAssist: {FileName} can't be read now: tickets aren't saved until it's loaded again (nothing is written over it)");
                return new State { NextId = NextIdWhenStartingEmpty(root, null) };
            }
            if (text == null) return new State { NextId = NextIdWhenStartingEmpty(root, null) };
            try
            {
                var loaded = JsonSerializer.Deserialize<State>(text, JsonOptions) ?? new State();
                loaded.Tickets ??= new();
                // Never at or below an id it holds (a hand-edited or half-merged file).
                if (loaded.Tickets.Count > 0) loaded.NextId = Math.Max(loaded.NextId, loaded.Tickets.Max(t => t.Id) + 1);
                if (loaded.NextId < 1) loaded.NextId = 1;
                return loaded;
            }
            catch (Exception ex)
            {
                // Not moved aside: saving would destroy the only copy.
                if (!StateFiles.MoveAside(path, ex.Message)) readOnly = true;
                return new State { NextId = NextIdWhenStartingEmpty(root, text) };
            }
        }

        private static readonly System.Text.RegularExpressions.Regex IdInText =
            new("\"(?:NextId|Id|TicketId)\"\\s*:\\s*(\\d{1,9})", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// The first id of a store that starts empty: above every id that can still be found, so a ticket id the session's
        /// history (session.json: <see cref="SessionLedger.SettledEntry.TicketId"/>) or the agent refers to never comes to mean
        /// another ticket. Looks at what is left of a tickets.json that didn't parse (<paramref name="corruptText"/>: its
        /// "NextId" and every "Id") and at the ticket ids in session.json, as text (no parse: it may be damaged too).
        /// </summary>
        private static int NextIdWhenStartingEmpty(string root, string? corruptText)
        {
            int next = 1;
            void Scan(string? text, bool idsAreNext)
            {
                if (string.IsNullOrEmpty(text)) return;
                foreach (System.Text.RegularExpressions.Match m in IdInText.Matches(text))
                {
                    if (!int.TryParse(m.Groups[1].Value, out int id)) continue;
                    // "NextId" is already one past the last id; an "Id" or "TicketId" is an id in use.
                    bool isNext = idsAreNext && m.Value.StartsWith("\"NextId\"", StringComparison.Ordinal);
                    next = Math.Max(next, isNext ? id : id + 1);
                }
            }
            Scan(corruptText, idsAreNext: true);
            try
            {
                Scan(StateFiles.Read(SyncPaths.Absolute(root, SessionLedger.FileName), out _), idsAreNext: false);
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: couldn't look for ticket ids in {SessionLedger.FileName}: {ex.Message}");
            }
            if (next > 1) Debug.Log($"CodeAssist: {FileName} starts empty; ticket ids carry on from {next}");
            return next;
        }

        private bool saveSkippedLogged;

        private void SaveLocked()
        {
            // Keep every open ticket and the most recent closed ones.
            var closed = state.Tickets.Where(t => !t.IsOpen).OrderByDescending(t => t.ClosedUtc).Skip(KeepClosed).Where(t => t.Reported).ToHashSet();
            if (closed.Count > 0) state.Tickets.RemoveAll(closed.Contains);
            if (IsReadOnly)
            {
                // The file couldn't be read when this store loaded: what it holds isn't in memory, so it isn't replaced.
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
