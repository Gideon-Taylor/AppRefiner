namespace AppRefiner
{
    /// <summary>Severity of a <see cref="Debug"/> message.</summary>
    public enum DebugMessageType
    {
        Info,
        Warning,
        Error
    }

    /// <summary>
    /// AppRefiner's log (not <c>System.Diagnostics.Debug</c>). Messages go to <see cref="Sink"/>: the debug console in
    /// AppRefiner, whatever a host sets elsewhere. Messages logged before a sink is set are kept (up to a limit) and handed
    /// to the first one.
    /// </summary>
    public static class Debug
    {
        private const int MaxPending = 2000;
        private static readonly object Sync = new();
        private static readonly Queue<(string Message, DebugMessageType Type)> Pending = new();
        private static Action<string, DebugMessageType>? sink;

        /// <summary>Where messages go. Setting it hands it the messages logged so far.</summary>
        public static Action<string, DebugMessageType>? Sink
        {
            get => sink;
            set
            {
                List<(string, DebugMessageType)> backlog;
                lock (Sync)
                {
                    sink = value;
                    if (value == null) return;
                    backlog = Pending.ToList();
                    Pending.Clear();
                }
                foreach (var (message, type) in backlog) value(message, type);
            }
        }

        public static void Log(string message) => Write(message, DebugMessageType.Info);

        public static void LogWarning(string message) => Write(message, DebugMessageType.Warning);

        public static void LogError(string message) => Write(message, DebugMessageType.Error);

        public static void LogException(Exception ex, string context = "")
        {
            string message = string.IsNullOrEmpty(context)
                ? $"Exception: {ex.Message}\n{ex.StackTrace}"
                : $"Exception in {context}: {ex.Message}\n{ex.StackTrace}";

            Write(message, DebugMessageType.Error);

            // Log inner exceptions if they exist
            if (ex.InnerException != null)
            {
                LogException(ex.InnerException, "Inner Exception");
            }
        }

        private static void Write(string message, DebugMessageType type)
        {
            Action<string, DebugMessageType>? target;
            lock (Sync)
            {
                target = sink;
                if (target == null)
                {
                    Pending.Enqueue((message, type));
                    while (Pending.Count > MaxPending) Pending.Dequeue();
                    return;
                }
            }
            target(message, type);
        }
    }
}
