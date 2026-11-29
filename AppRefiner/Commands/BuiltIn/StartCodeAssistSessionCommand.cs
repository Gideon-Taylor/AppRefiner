using AppRefiner.CodeAssist;
using AppRefiner.Dialogs;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.References;
using System.Text;

namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Starts a code assist session: syncs the open project to its folder and loads everything its
    /// code refers to into .refs/ (both incremental, see <see cref="DefinitionVersions"/>),
    /// commits the result as the git baseline, opens the coding agent on the folder and shows the
    /// session window, which tracks what the agent changes. All behind a progress dialog.
    /// </summary>
    public class StartCodeAssistSessionCommand : BaseCommand
    {
        protected virtual bool FullSync => false;

        protected virtual string Title => "Start Code Assist Session";

        /// <summary>Why this can't run while a session window is open for the project; null brings that window forward instead.</summary>
        protected virtual string? OpenSessionBlocks => null;

        public override string CommandName => "Code Assist: Start Session";

        public override string CommandDescription =>
            "Sync the open project and the definitions it uses to a folder for a coding agent (only what changed since the last session)";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;
            var mainForm = context.MainForm;

            Task.Delay(100).ContinueWith(_ =>
            {
                try
                {
                    Run(appDesigner, mainForm);
                }
                catch (Exception ex)
                {
                    Debug.Log($"CodeAssist: start failed - {ex}");
                    DebugProjectUi.ShowText(appDesigner, Title, $"Couldn't start the session: {ex.Message}");
                }
            });
        }

        private void Run(AppDesignerProcess appDesigner, MainForm? mainForm)
        {
            var target = SyncTarget.Resolve(appDesigner, out string? problem);
            if (target == null)
            {
                if (problem != null) DebugProjectUi.ShowText(appDesigner, Title, problem);
                return;
            }

            // Already open for this project: bring its window forward rather than starting another.
            if (CodeAssistSession.Find(target.Root) is { Window: { } openWindow } && mainForm != null)
            {
                if (OpenSessionBlocks is string blocked)
                {
                    DebugProjectUi.ShowText(appDesigner, Title, blocked);
                    return;
                }
                mainForm.BeginInvoke(() => openWindow.Activate());
                return;
            }

            // Changes an earlier session left behind would otherwise become part of the new baseline.
            var repository = new SessionRepository(target.Root);
            string projectName = target.State.Name.Length > 0 ? target.State.Name : "(new project)";
            if (HasLeftoverChanges(appDesigner, repository, out int leftoverCount))
            {
                // Syncing now would overwrite the agent's files with the database's; review them first.
                if (leftoverCount > 0 && mainForm != null)
                    ShowWindow(appDesigner, mainForm, target.Root, projectName,
                        $"{leftoverCount} change(s) left from the last session (no sync was run). Review them, " +
                        "then end this session and start a new one to sync.", openReview: true);
                return;
            }
            SyncReport? syncReport = null;
            ReferencePlan? plan = null;
            SyncReport? referenceReport = null;
            string? extra = null;
            bool full = FullSync;
            var mainHandle = System.Diagnostics.Process.GetProcessById((int)appDesigner.ProcessId).MainWindowHandle;

            using var progress = new OperationProgressDialog(Title, dialog =>
            {
                syncReport = new ProjectSyncEngine().Sync(target.State, target.DataManager, target.Context,
                    dialog.Progress, dialog.Token, fullSync: full);
                if (syncReport.Cancelled) return Task.CompletedTask;

                var loader = new ReferenceLoader(target.DataManager, target.Context.Filter);
                plan = loader.Discover(target.Root, target.State, progress: dialog.Progress,
                    cancellationToken: dialog.Token, fullLoad: full);
                referenceReport = loader.Apply(plan, dialog.Progress);

                // What the agent starts from; review compares against it.
                dialog.Progress.Report(new SyncProgress("Recording the baseline", 0, 0, "git commit in the session folder"));
                repository.Ensure();
                repository.CommitBaseline($"Baseline for {projectName} ({DateTime.Now:yyyy-MM-dd HH:mm})");
                extra = AfterBaseline(target, repository, projectName, dialog.Progress);
                return Task.CompletedTask;
            }, mainHandle);
            var result = progress.ShowDialog(new WindowWrapper(mainHandle));

            Debug.Log($"CodeAssist: {result}; project {syncReport?.Mode}: {syncReport?.DefinitionsSynced} read, " +
                      $"{syncReport?.DefinitionsUnchanged} unchanged; references {plan?.Mode}: {plan?.ToLoad.Count()} to {target.Root}");

            if (result != DialogResult.OK || mainForm == null)
            {
                string summary = Summarize(result, progress.Error, target.Root, syncReport, plan, referenceReport);
                if (DebugProjectUi.Confirm(appDesigner, Title, summary, "Open Folder"))
                {
                    try { System.Diagnostics.Process.Start("explorer.exe", $"\"{target.Root}\""); }
                    catch (Exception ex) { Debug.Log($"CodeAssist: couldn't open the folder: {ex.Message}"); }
                }
                return;
            }

            Ready(appDesigner, mainForm, target, projectName, SessionNote(syncReport, plan, referenceReport), extra);
        }

        /// <summary>Runs in the progress dialog after the baseline is committed; its result goes to <see cref="Ready"/>.</summary>
        private protected virtual string? AfterBaseline(SyncTarget target, SessionRepository repository, string projectName,
            IProgress<SyncProgress> progress) => null;

        /// <summary>The folder is synced and committed: opens the coding agent and the session window.</summary>
        private protected virtual void Ready(AppDesignerProcess appDesigner, MainForm mainForm, SyncTarget target,
            string projectName, string note, string? extra)
        {
            var agent = AgentLauncher.FromSettings();
            string? launchError = agent == CodingAgent.None ? null : AgentLauncher.Launch(agent, target.Root);
            if (launchError != null) note = $"Couldn't open {AgentLauncher.NameOf(agent)}: {launchError}";
            ShowWindow(appDesigner, mainForm, target.Root, projectName, note, openReview: false);
        }

        /// <summary>Opens the session window for the folder (or, if one is open, brings it forward), optionally with review.</summary>
        internal static void ShowWindow(AppDesignerProcess appDesigner, MainForm mainForm, string root, string projectName, string note, bool openReview)
        {
            var mainHandle = System.Diagnostics.Process.GetProcessById((int)appDesigner.ProcessId).MainWindowHandle;
            if (CodeAssistSession.Find(root) is { Window: { } open })
            {
                mainForm.Invoke(() =>
                {
                    if (!string.IsNullOrEmpty(note)) open.ShowNote(note);
                    open.Activate();
                    if (openReview) open.OpenReview();
                });
                return;
            }
            var session = new CodeAssistSession(root, projectName, appDesigner);
            CodeAssistSession.Register(session);
            mainForm.Invoke(() =>
            {
                var window = new CodeAssistSessionWindow(session, note, mainHandle);
                session.Window = window;
                window.Show(new WindowWrapper(mainHandle));
                if (openReview) window.OpenReview();
            });
        }

        /// <summary>
        /// Whether the folder has changes an earlier session left unreviewed. If so it lists them and
        /// asks to review them (a new sync would overwrite them): <paramref name="count"/> is their
        /// number when the user chose to review, 0 when they cancelled. Either way the caller doesn't sync.
        /// </summary>
        private bool HasLeftoverChanges(AppDesignerProcess appDesigner, SessionRepository repository, out int count)
        {
            count = 0;
            if (!repository.Exists) return false;
            List<ChangedFile> leftover;
            try
            {
                leftover = repository.Changes();
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: couldn't read leftover changes: {ex.Message}");
                return false;
            }
            if (leftover.Count == 0) return false;

            var list = new StringBuilder();
            foreach (var change in leftover.Take(20)) list.AppendLine($"  {change.Change,-9} {change.Path}");
            if (leftover.Count > 20) list.AppendLine($"  ... and {leftover.Count - 20} more");
            string text =
                $"The last code assist session for this project left {leftover.Count} change(s) that weren't reviewed:\r\n\r\n" +
                list + "\r\n" +
                "A new session syncs from the database, which would overwrite them, so review them first " +
                "(accept, reject or mark each one done), then start again. Cancel leaves them in the folder.";
            if (DebugProjectUi.Confirm(appDesigner, Title, text, "Review Them"))
            {
                count = leftover.Count;
                Debug.Log($"CodeAssist: reviewing {leftover.Count} leftover change(s) in {repository.Root}");
            }
            return true;
        }

        /// <summary>One or two lines for the session window about the sync that started it.</summary>
        private static string SessionNote(SyncReport? syncReport, ReferencePlan? plan, SyncReport? referenceReport)
        {
            var parts = new List<string>();
            if (syncReport != null)
                parts.Add($"Project: {syncReport.DefinitionsSynced + syncReport.DefinitionsUnchanged:N0} definitions ({syncReport.DefinitionsSynced:N0} read)");
            if (plan != null)
            {
                var load = plan.ToLoad.ToList();
                parts.Add($"references: {load.Count:N0} ({load.Count(n => !n.Reused):N0} read)");
            }
            string note = string.Join(", ", parts) + ".";
            int problems = (syncReport?.Errors.Count ?? 0) + (referenceReport?.Errors.Count ?? 0) +
                           (syncReport?.Unsupported.Count ?? 0) + (syncReport?.Missing.Count ?? 0);
            if (problems > 0) note += $" {problems} item(s) not synced: see {SyncPaths.LastSyncReportFile}.";
            return note;
        }

        /// <summary>A few lines for the user; the full reports are in the folder.</summary>
        private static string Summarize(DialogResult result, Exception? error, string root,
            SyncReport? syncReport, ReferencePlan? plan, SyncReport? referenceReport)
        {
            var sb = new StringBuilder();
            sb.AppendLine(result switch
            {
                DialogResult.Abort => $"The session didn't finish starting: {error?.Message}",
                DialogResult.Cancel => "Cancelled. What was synced before cancelling is in the folder.",
                _ => "Ready. Open this folder in your coding agent:",
            });
            sb.AppendLine();
            sb.AppendLine($"  {root}");
            sb.AppendLine();

            if (syncReport != null)
            {
                int items = syncReport.DefinitionsSynced + syncReport.DefinitionsUnchanged;
                sb.AppendLine($"Project:     {items:N0} definitions, {syncReport.DefinitionsSynced:N0} read from the database" +
                              $" ({ShortMode(syncReport.Mode)})");
            }
            if (plan != null)
            {
                var load = plan.ToLoad.ToList();
                int reused = load.Count(n => n.Reused);
                sb.AppendLine($"References:  {load.Count:N0} definitions, {load.Count - reused:N0} read from the database" +
                              $" ({ShortMode(plan.Mode)})");
            }

            int warnings = (syncReport?.Warnings.Count ?? 0) + (plan?.Warnings.Count ?? 0) + (plan?.ParseWarnings.Count ?? 0);
            int errors = (syncReport?.Errors.Count ?? 0) + (referenceReport?.Errors.Count ?? 0);
            int skipped = (syncReport?.Unsupported.Count ?? 0) + (syncReport?.Missing.Count ?? 0);
            if (warnings + errors + skipped > 0)
            {
                sb.AppendLine();
                var parts = new List<string>();
                if (errors > 0) parts.Add($"{errors} errors");
                if (warnings > 0) parts.Add($"{warnings} warnings");
                if (skipped > 0) parts.Add($"{skipped} items not synced (unsupported or missing)");
                sb.AppendLine($"{string.Join(", ", parts)}. Details:");
                sb.AppendLine($"  {SyncPaths.LastSyncReportFile}");
                if (plan != null) sb.AppendLine($"  {SyncPaths.LastReferencesReportFile}");
            }
            return sb.ToString();
        }

        private static string ShortMode(string mode) =>
            mode.StartsWith("incremental", StringComparison.Ordinal) ? "only what changed since the last session"
            : mode.StartsWith("full (", StringComparison.Ordinal) ? mode[6..].TrimEnd(')')
            : mode;
    }

    /// <summary>
    /// <see cref="StartCodeAssistSessionCommand"/> that re-reads everything, for a clean slate
    /// (e.g. after definitions were deleted, which the incremental check doesn't see).
    /// </summary>
    public class StartCodeAssistSessionFullSyncCommand : StartCodeAssistSessionCommand
    {
        protected override bool FullSync => true;

        protected override string Title => "Start Code Assist Session (Full Sync)";

        public override string CommandName => "Code Assist: Start Session (Full Sync)";

        public override string CommandDescription =>
            "Re-read the whole project and every definition it uses from the database, then start a code assist session";
    }
}
