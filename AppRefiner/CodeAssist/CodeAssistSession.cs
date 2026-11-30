namespace AppRefiner.CodeAssist
{
    /// <summary>
    /// An open code assist session: a synced project folder with a git baseline, the App Designer it
    /// belongs to, and its session window. One per folder; kept here so the start command can find
    /// a session that's already open (and a future MCP server can map a request to its session).
    /// </summary>
    public sealed class CodeAssistSession
    {
        private static readonly Dictionary<string, CodeAssistSession> Open = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object Sync = new();

        public CodeAssistSession(string root, string projectName, AppDesignerProcess appDesigner)
        {
            Root = root;
            ProjectName = projectName;
            AppDesigner = appDesigner;
            Repository = new SessionRepository(root);
        }

        public string Root { get; }

        public string ProjectName { get; }

        public AppDesignerProcess AppDesigner { get; }

        public SessionRepository Repository { get; }

        /// <summary>The session window, once shown (UI thread).</summary>
        public Dialogs.CodeAssistSessionWindow? Window { get; set; }

        /// <summary>One save read-back at a time (two quick saves of one window must not interleave commits).</summary>
        internal SemaphoreSlim ResyncLock { get; } = new(1, 1);

        /// <summary>
        /// Files were re-read from the database after an App Designer save and their baselines moved.
        /// Raised off the UI thread.
        /// </summary>
        public event Action<ResyncResult>? Resynced;

        internal void OnResynced(ResyncResult result)
        {
            var window = Window;
            if (window != null && !window.IsDisposed)
            {
                try { window.BeginInvoke(new Action(window.OnResynced)); }
                catch (InvalidOperationException) { /* closing */ }
            }
            try { Resynced?.Invoke(result); }
            catch (Exception ex) { Debug.LogException(ex, "CodeAssist: a Resynced handler failed"); }
        }

        public static CodeAssistSession? Find(string root)
        {
            lock (Sync) return Open.TryGetValue(root, out var session) ? session : null;
        }

        public static void Register(CodeAssistSession session)
        {
            lock (Sync) Open[session.Root] = session;
        }

        public static void Unregister(CodeAssistSession session)
        {
            lock (Sync)
            {
                if (Open.TryGetValue(session.Root, out var current) && current == session) Open.Remove(session.Root);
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
