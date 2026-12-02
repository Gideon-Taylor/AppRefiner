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
    }

    public sealed class TicketFile
    {
        public string Path { get; set; } = string.Empty;
        public TicketOutcome? Outcome { get; set; }
        public string? Detail { get; set; }
    }

    /// <summary>One submit_changes call: the files the agent asked the developer to accept, and what happened to each.</summary>
    public sealed class Ticket
    {
        public int Id { get; set; }
        public string Summary { get; set; } = string.Empty;
        public DateTime SubmittedUtc { get; set; }
        public DateTime? ClosedUtc { get; set; }
        public List<TicketFile> Files { get; set; } = new();

        /// <summary>The agent has been told it closed.</summary>
        public bool Reported { get; set; }

        [JsonIgnore] public bool IsOpen => ClosedUtc == null;
    }

    /// <summary>
    /// A session's tickets, in .apprefiner/tickets.json (so they survive closing AppRefiner). A ticket
    /// closes when every file in it is settled: read back after a save, marked done, rejected, or
    /// submitted again. Closed tickets the agent hasn't been told about go out with its next call.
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
            state = Load(root);
        }

        /// <summary>Raised (any thread) when tickets open or close, for the windows.</summary>
        public event Action? Changed;

        /// <summary>Opens a ticket for these files; an open ticket that has any of them gets them marked superseded.</summary>
        public Ticket Create(string summary, IReadOnlyList<string> paths)
        {
            Ticket ticket;
            var closed = new List<Ticket>();
            lock (sync)
            {
                ticket = new Ticket
                {
                    Id = state.NextId++,
                    Summary = summary,
                    SubmittedUtc = DateTime.UtcNow,
                    Files = paths.Select(p => new TicketFile { Path = p }).ToList(),
                };
                foreach (var path in paths)
                    if (SettleLocked(path, TicketOutcome.Superseded, $"submitted again in ticket {ticket.Id}") is { } done) closed.Add(done);
                state.Tickets.Add(ticket);
                SaveLocked();
            }
            Signal(closed);
            return ticket;
        }

        /// <summary>The open ticket a file is in, if any.</summary>
        public Ticket? OpenFor(string path)
        {
            lock (sync) return OpenForLocked(path);
        }

        /// <summary>Records what happened to a submitted file (no-op if it isn't in an open ticket).</summary>
        public void Settle(string path, TicketOutcome outcome, string detail)
        {
            Ticket? closed;
            lock (sync)
            {
                closed = SettleLocked(path, outcome, detail);
                SaveLocked();
            }
            Signal(closed == null ? Array.Empty<Ticket>() : new[] { closed });
        }

        /// <summary>Waits until the ticket closes or the time is up; the ticket either way.</summary>
        public async Task<Ticket> WaitAsync(int id, TimeSpan timeout, CancellationToken cancellation)
        {
            TaskCompletionSource<Ticket> waiter;
            lock (sync)
            {
                var ticket = state.Tickets.FirstOrDefault(t => t.Id == id) ?? throw new ArgumentException($"No ticket {id}.");
                if (!ticket.IsOpen) return ticket;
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
                SaveLocked();
            }
        }

        /// <summary>Closed tickets the agent hasn't been told about; marks them told.</summary>
        public List<Ticket> TakeClosedUnreported()
        {
            lock (sync)
            {
                var taken = state.Tickets.Where(t => !t.IsOpen && !t.Reported).ToList();
                if (taken.Count == 0) return taken;
                foreach (var t in taken) t.Reported = true;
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

        private void Signal(IReadOnlyCollection<Ticket> closed)
        {
            foreach (var ticket in closed)
            {
                TaskCompletionSource<Ticket>? waiter;
                lock (sync) waiters.Remove(ticket.Id, out waiter);
                waiter?.TrySetResult(ticket);
            }
            try { Changed?.Invoke(); }
            catch (Exception ex) { Debug.LogException(ex, "CodeAssist: a ticket Changed handler failed"); }
        }

        private static bool SamePath(string a, string b) =>
            string.Equals(a.Replace('\\', '/'), b.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

        private static State Load(string root)
        {
            try
            {
                string path = SyncPaths.Absolute(root, FileName);
                if (!File.Exists(path)) return new State();
                return JsonSerializer.Deserialize<State>(File.ReadAllText(path), JsonOptions) ?? new State();
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: couldn't read {FileName}: {ex.Message}");
                return new State();
            }
        }

        private void SaveLocked()
        {
            // Keep every open ticket and the most recent closed ones.
            var closed = state.Tickets.Where(t => !t.IsOpen).OrderByDescending(t => t.ClosedUtc).Skip(KeepClosed).Where(t => t.Reported).ToHashSet();
            if (closed.Count > 0) state.Tickets.RemoveAll(closed.Contains);
            try
            {
                string path = SyncPaths.Absolute(root, FileName);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(state, JsonOptions));
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: couldn't write {FileName}: {ex.Message}");
            }
        }
    }
}
