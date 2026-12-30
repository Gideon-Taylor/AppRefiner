// DEBUG-ONLY: source control experiment. See docs/debug-only-code.md.
using AppRefiner.Database;
using AppRefiner.Dialogs;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Catalog;
using AppRefiner.ProjectSync.Import;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Debug: lists every definition (or those with given prefixes) through the SQL proxy, exports a sample and checks that
    /// each file leads back to its definition (see <see cref="ImportProbe"/>), times it, and measures how responsive App
    /// Designer stays meanwhile. Only reads the database; writes only its report.
    /// </summary>
    public class DebugImportProbeCommand : BaseCommand
    {
        private const string Title = "Source Control - Time an Import";

        public override string CommandName => "Debug: Source Control - Time an Import";

        public override string CommandDescription => "List every definition through the SQL proxy, export a sample, check it and time it. App Designer will be slow or stop responding meanwhile";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;
            DebugProjectUi.Run(appDesigner, Title, () => Task.FromResult(Probe(appDesigner)));
        }

        private static string? Probe(AppDesignerProcess appDesigner)
        {
            if (appDesigner.DataManager is not SqlProxyDataManager { IsConnected: true } proxy) return "Connect through the SQL proxy first.";

            string? prefixText = DebugProjectUi.PromptOrEmpty(appDesigner, Title,
                "Prefixes, separated by commas. Leave empty to list everything in the database. Save your work first: App Designer may stop responding while this runs.");
            if (prefixText == null) return null;
            var prefixes = SyncFilter.ParsePrefixes(prefixText).ToList();
            // Only an empty answer means everything: that can take long.
            if (prefixes.Count == 0 && prefixText.Trim().Length > 0) return $"'{prefixText}' has no prefix in it. Leave it empty to list everything.";
            var filter = new CatalogFilter(prefixes, Array.Empty<(int, int, int)>(), Customized: false);
            string? sampleText = DebugProjectUi.Prompt(appDesigner, Title, "How many of each kind to export and check. All are listed either way. 0 = export all of them, which can take hours on a whole database:", "50");
            if (sampleText == null) return null;
            if (!int.TryParse(sampleText.Trim(), out int sample) || sample < 0) return $"'{sampleText}' isn't a number of definitions.";

            var process = Process.GetProcessById((int)appDesigner.ProcessId);
            var mainHandle = process.MainWindowHandle;
            long memoryBefore = process.PrivateMemorySize64;
            IReadOnlyList<ProbeResult> results = Array.Empty<ProbeResult>();
            string? stopped = null;
            // Not %TEMP%: a remote desktop server can clear that at sign-out.
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AppRefiner", "sc-probe",
                SyncPaths.FolderName(string.IsNullOrWhiteSpace(appDesigner.DBName) ? "unknown" : appDesigner.DBName));
            Directory.CreateDirectory(folder);
            string file = Path.Combine(folder, $"import-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            string heading = $"AppRefiner {typeof(DebugImportProbeCommand).Assembly.GetName().Version}, database {appDesigner.DBName}, PeopleTools {appDesigner.ToolsVersion ?? "unknown"}, {DateTime.Now:yyyy-MM-dd HH:mm}\r\n" +
                $"Listing {(filter.IsEmpty ? "everything" : $"prefixes {string.Join(", ", prefixes)} (row counts are only compared when listing everything)")}; exporting {(sample == 0 ? "all of it" : $"up to {sample} of each kind")}\r\n";
            // Saved as it goes: if App Designer hangs, closing AppRefiner still leaves what was measured.
            void Save(IReadOnlyList<ProbeResult> soFar)
            {
                results = soFar;
                try { File.WriteAllText(file, heading + "\r\n" + ImportProbe.Report(soFar, "Still running, or ended without finishing")); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Debug.Log($"ImportProbe: couldn't save progress: {ex.Message}"); }
            }
            var watch = new ResponseWatch(mainHandle);
            var elapsed = Stopwatch.StartNew();

            using var dialog = new OperationProgressDialog(Title, progress =>
            {
                watch.Start();
                try
                {
                    (results, stopped) = ImportProbe.Run(proxy, DefinitionCatalog.For(proxy), ProjectSyncEngine.DefaultHandlers, filter, sample, progress.Progress, progress.Token, Save);
                }
                finally
                {
                    elapsed.Stop();
                    watch.Stop();
                }
                return Task.CompletedTask;
            }, mainHandle);
            dialog.ShowDialog(new WindowWrapper(mainHandle));

            var report = new StringBuilder(heading);
            report.Append($"Ran for {elapsed.Elapsed.TotalSeconds:F0} s\r\n\r\n");
            if (dialog.Error != null) report.Append($"FAILED: {dialog.Error.Message}\r\n\r\n");
            report.Append(ImportProbe.Report(results, stopped ?? (dialog.Error != null ? "Failed part way" : null)));
            report.Append($"\r\nApp Designer's longest time without responding: {watch.Longest.TotalSeconds:F1} s\r\n");
            report.Append($"Time spent waiting over 1 s for it to respond: {(elapsed.Elapsed > TimeSpan.Zero ? Math.Min(1, watch.Slow / elapsed.Elapsed) : 0):P0} of the run\r\n");
            process.Refresh();
            report.Append(process.HasExited ? "App Designer has CLOSED\r\n"
                : $"App Designer memory: {memoryBefore / 1048576.0:N0} MB before, {process.PrivateMemorySize64 / 1048576.0:N0} MB after\r\n");

            try
            {
                File.WriteAllText(file, report.ToString());
                Debug.Log($"ImportProbe: report saved to {file}");
                report.Append($"\r\nSaved to {file}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                report.Append($"\r\nCOULDN'T BE SAVED to {file} ({ex.Message}): copy this text\r\n");
            }
            return report.ToString();
        }

        /// <summary>Asks a window for an answer every 250 ms and keeps how long it took.</summary>
        private sealed class ResponseWatch
        {
            private readonly IntPtr window;
            private readonly ManualResetEventSlim stop = new();
            private Thread? thread;

            public ResponseWatch(IntPtr window) => this.window = window;

            public TimeSpan Longest { get; private set; }

            /// <summary>The total of the waits over one second.</summary>
            public TimeSpan Slow { get; private set; }

            public void Start()
            {
                thread = new Thread(Watch) { IsBackground = true, Name = "ImportProbe response watch" };
                thread.Start();
            }

            /// <summary>Waits for the question in hand (up to its 30 s limit), so the results are final.</summary>
            public void Stop()
            {
                stop.Set();
                thread?.Join();
            }

            private void Watch()
            {
                const uint WM_NULL = 0, SMTO_NORMAL = 0;
                var waited = Stopwatch.StartNew();
                while (true)
                {
                    bool answered = SendMessageTimeout(window, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_NORMAL, 30_000, out _) != IntPtr.Zero;
                    bool gone = !answered && !IsWindow(window);
                    bool last = stop.IsSet || gone;
                    // Unanswered questions in a row are one wait: the clock runs until the window answers.
                    if (answered || last)
                    {
                        if (waited.Elapsed > Longest) Longest = waited.Elapsed;
                        if (waited.Elapsed.TotalSeconds > 1) Slow += waited.Elapsed;
                    }
                    if (last || (answered && stop.Wait(250))) return;
                    if (answered) waited.Restart();
                }
            }

            [DllImport("user32.dll", SetLastError = true)]
            private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

            [DllImport("user32.dll")]
            private static extern bool IsWindow(IntPtr hWnd);
        }
    }
}
