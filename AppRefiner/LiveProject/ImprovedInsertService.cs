namespace AppRefiner.LiveProject
{
    /// <summary>
    /// Improved Insert: while any of its rules is on, each signed-on App Designer gets an
    /// <see cref="ImprovedInsertMonitor"/>. Independent of project recovery and project sync.
    /// MainForm calls in on the UI thread.
    /// </summary>
    public sealed class ImprovedInsertService : IDisposable
    {
        private readonly Dictionary<uint, ImprovedInsertMonitor> monitors = new();

        /// <summary>The rules that are on.</summary>
        public RequiredItemKinds Kinds { get; private set; }

        public bool Enabled => Kinds != RequiredItemKinds.None;

        public ImprovedInsertService(RequiredItemKinds kinds)
        {
            Kinds = kinds;
        }

        public void SetKinds(RequiredItemKinds kinds)
        {
            Kinds = kinds;
            if (!Enabled) { Dispose(); return; }
            foreach (var monitor in monitors.Values) monitor.SetKinds(kinds);
        }

        /// <summary>An App Designer is in the foreground: starts its monitor once it's signed on.</summary>
        public void OnActivated(AppDesignerProcess appDesigner)
        {
            if (!Enabled || string.IsNullOrEmpty(appDesigner.DBName) || monitors.ContainsKey(appDesigner.ProcessId)) return;
            var monitor = ImprovedInsertMonitor.Start(appDesigner, Kinds, out string? failure);
            if (monitor == null)
            {
                Debug.Log($"ImprovedInsert: can't watch process {appDesigner.ProcessId}: {failure}");
                return;
            }
            monitors[appDesigner.ProcessId] = monitor;
        }

        /// <summary>An App Designer is closing or has exited.</summary>
        public void OnClosed(uint processId)
        {
            if (monitors.Remove(processId, out var monitor)) monitor.Dispose();
        }

        public void Dispose()
        {
            foreach (var monitor in monitors.Values) monitor.Dispose();
            monitors.Clear();
        }
    }
}
