namespace AppRefiner.CodeAssist
{
    /// <summary>A file AppRefiner changed in a session folder, and why, for the agent.</summary>
    public sealed record FileNotice(string Path, string Why);

    /// <summary>
    /// An open code assist session: a synced project folder with a git baseline, the App Designer it
    /// belongs to, and its session window. One per folder; kept here so the start command can find
    /// a session that's already open (and a future MCP server can map a request to its session).
    /// </summary>
    public sealed class CodeAssistSession
    {
        /// <summary>How the applied-change marks name code assist (<see cref="ScintillaEditor.RecordExternalChange"/>).</summary>
        public const string ChangeSource = "the code assist session";

        private static readonly Dictionary<string, CodeAssistSession> Open = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object Sync = new();

        public CodeAssistSession(string root, string projectName, AppDesignerProcess appDesigner)
        {
            Root = root;
            ProjectName = projectName;
            AppDesigner = appDesigner;
            Repository = new SessionRepository(root);
            Tickets = new TicketStore(root);
            Tickets.Changed += RefreshWindow;
            Ledger = new SessionLedger(root);
        }

        /// <summary>The agent's submit_changes requests and what the developer did with them.</summary>
        public TicketStore Tickets { get; }

        /// <summary>This session's state: start commit, progress notes, failure counts, developer holds and settled history.</summary>
        public SessionLedger Ledger { get; }

        /// <summary>The agent submitted changes: review comes forward on the first of them. Any thread.</summary>
        internal void ShowSubmission(Ticket ticket)
        {
            var window = Window;
            if (window == null || window.IsDisposed) return;
            string? first = ticket.Files.FirstOrDefault()?.Path;
            try { window.BeginInvoke(new Action(() => window.OpenReview(first))); }
            catch (InvalidOperationException) { /* closing */ }
        }

        /// <summary>The agent asked for App Designer work: the requests window comes forward on it. Any thread.</summary>
        internal void ShowRequest(Ticket ticket)
        {
            var window = Window;
            if (window == null || window.IsDisposed) return;
            try { window.BeginInvoke(new Action(() => window.OpenRequests(ticket.Id))); }
            catch (InvalidOperationException) { /* closing */ }
        }

        public string Root { get; }

        public string ProjectName { get; }

        public AppDesignerProcess AppDesigner { get; }

        public SessionRepository Repository { get; }

        /// <summary>The session window, once shown (UI thread).</summary>
        public Dialogs.CodeAssistSessionWindow? Window { get; set; }

        private readonly object tablespaceLock = new();
        private IReadOnlyList<(string Name, string DbName)>? tablespaces;

        /// <summary>
        /// The tablespaces a record can be built in (PSTBLSPCCAT, cleaned: <see cref="Managed.RecordTablespaces.Clean"/>), read once
        /// per session; an empty or failed read is tried again next time. Any thread. Throws on query failures.
        /// </summary>
        public IReadOnlyList<(string Name, string DbName)> Tablespaces(Database.IDataManager dataManager)
        {
            lock (tablespaceLock)
                if (tablespaces != null) return tablespaces;
            var loaded = Managed.RecordTablespaces.Clean(dataManager.GetTablespaces());
            if (loaded.Count > 0)
                lock (tablespaceLock) tablespaces = loaded;
            return loaded;
        }

        /// <summary>
        /// The tablespace a new table record goes in when its record.yaml leaves it out: the review window's choice for this
        /// database (user settings), else PTAPP, else the first; null when there's none. Throws on query failures.
        /// </summary>
        public (string Name, string DbName)? DefaultTablespace(Database.IDataManager dataManager) =>
            Managed.RecordTablespaces.Choose(Tablespaces(dataManager),
                Managed.RecordTablespaces.Remembered(CodeAssistSettings.Tablespaces, AppDesigner.DBName ?? string.Empty));

        /// <summary>Drops the cached tablespace list: the next use reads PSTBLSPCCAT again (review's Check Again).</summary>
        public void ForgetTablespaces()
        {
            lock (tablespaceLock) tablespaces = null;
        }

        /// <summary>Remembers <paramref name="space"/> as this database's tablespace for new tables (user settings); not without a database name.</summary>
        public void ChooseTablespace(string space)
        {
            string database = AppDesigner.DBName ?? string.Empty;
            if (database.Trim().Length == 0)
            {
                Debug.Log($"CodeAssist: tablespace {space} not remembered: App Designer's database name isn't known");
                return;
            }
            CodeAssistSettings.Tablespaces = Managed.RecordTablespaces.Remember(CodeAssistSettings.Tablespaces, database, space);
            Debug.Log($"CodeAssist: new tables go in tablespace {space} ({database})");
        }

        /// <summary>One save read-back at a time (two quick saves of one window must not interleave commits).</summary>
        internal SemaphoreSlim ResyncLock { get; } = new(1, 1);

        /// <summary>
        /// Files were re-read from the database after an App Designer save and their baselines moved.
        /// Raised off the UI thread.
        /// </summary>
        public event Action<ResyncResult>? Resynced;

        /// <summary>Has the session window (and review, if open) re-read the folder. Any thread.</summary>
        internal void RefreshWindow()
        {
            var window = Window;
            if (window != null && !window.IsDisposed)
            {
                try { window.BeginInvoke(new Action(window.OnResynced)); }
                catch (InvalidOperationException) { /* closing */ }
            }
        }

        internal void OnResynced(ResyncResult result)
        {
            RefreshWindow();
            try { Resynced?.Invoke(result); }
            catch (Exception ex) { Debug.LogException(ex, "CodeAssist: a Resynced handler failed"); }
        }

        private readonly object noticesSync = new();
        private readonly List<FileNotice> notices = new();

        /// <summary>
        /// AppRefiner changed these files in the folder (a save read back, a review reject...): the
        /// agent is told on its next connector call, so it doesn't keep working from what it read before.
        /// </summary>
        public void Notice(IEnumerable<FileNotice> changed)
        {
            lock (noticesSync) notices.AddRange(changed);
        }

        /// <summary>The notices since the last call, oldest first; clears them.</summary>
        public List<FileNotice> TakeNotices()
        {
            lock (noticesSync)
            {
                var taken = notices.ToList();
                notices.Clear();
                return taken;
            }
        }

        private readonly HashSet<string> progressReminded = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Of <paramref name="paths"/>, those the agent hasn't been reminded to report progress on yet and that
        /// <paramref name="due"/> says need it (asked only of those not reminded of yet), in the order given; marks them
        /// reminded. In memory only: a reopened session reminds again.
        /// </summary>
        internal List<string> TakeUnremindedOfProgress(IEnumerable<string> paths, Func<string, bool> due)
        {
            lock (progressReminded)
                return paths.Where(p => !progressReminded.Contains(p) && due(p)).Where(p => progressReminded.Add(p)).ToList();
        }

        public static CodeAssistSession? Find(string root)
        {
            lock (Sync) return Open.TryGetValue(root, out var session) ? session : null;
        }

        /// <summary>The open session whose folder is exactly <paramref name="folder"/> (not a parent or child of it).</summary>
        public static CodeAssistSession? FindByFolder(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return null;
            string wanted;
            try { wanted = NormalizeFolder(folder); }
            catch (Exception) { return null; }
            lock (Sync)
                return Open.Values.FirstOrDefault(s => string.Equals(NormalizeFolder(s.Root), wanted, StringComparison.OrdinalIgnoreCase));
        }

        private static string NormalizeFolder(string path) =>
            Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        public static void Register(CodeAssistSession session)
        {
            lock (Sync) Open[session.Root] = session;
            Connector.ConnectorHost.Update(); // the pipe runs while any session is open
        }

        public static void Unregister(CodeAssistSession session)
        {
            lock (Sync)
            {
                if (Open.TryGetValue(session.Root, out var current) && current == session) Open.Remove(session.Root);
            }
            Connector.ConnectorHost.Update();
            if (ForProcess(session.AppDesigner.ProcessId).Count == 0) ClearAppliedMarks(session.AppDesigner);
        }

        /// <summary>
        /// Forgets what App Designer's editors held before changes were applied, so the applied-change
        /// marks (ExternalChangeStyler) go at the next restyle.
        /// </summary>
        private static void ClearAppliedMarks(AppDesignerProcess appDesigner)
        {
            try
            {
                foreach (var editor in appDesigner.Editors.Values.ToList()) editor.ClearExternalChanges(ChangeSource);
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: clearing applied-change marks failed: {ex.Message}");
            }
        }

        public static bool AnyOpen
        {
            get { lock (Sync) return Open.Count > 0; }
        }

        /// <summary>The open sessions and the App Designer each is bound to, for logs.</summary>
        public static string Describe()
        {
            lock (Sync)
                return Open.Count == 0 ? "none open"
                    : string.Join("; ", Open.Values.Select(s => $"{s.ProjectName} -> App Designer {s.AppDesigner.ProcessId}"));
        }

        /// <summary>Sessions of an App Designer that exited, to close their windows.</summary>
        public static List<CodeAssistSession> ForProcess(uint processId)
        {
            lock (Sync) return Open.Values.Where(s => s.AppDesigner.ProcessId == processId).ToList();
        }
    }
}
