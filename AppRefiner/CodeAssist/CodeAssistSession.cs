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

        /// <summary>Sessions of an App Designer that exited, to close their windows.</summary>
        public static List<CodeAssistSession> ForProcess(uint processId)
        {
            lock (Sync) return Open.Values.Where(s => s.AppDesigner.ProcessId == processId).ToList();
        }
    }
}
