using AppRefiner.CodeAssist;
using AppRefiner.Dialogs;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.References;
using System.Text;

namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Starts a code assist session: syncs the open project to its folder (incremental, see
    /// <see cref="DefinitionVersions"/>), commits the result as the git baseline, opens the coding agent on the folder and shows the
    /// session window, which tracks what the agent changes. All behind a progress dialog.
    /// Definitions outside the project are loaded up front into .refs/ only with the
    /// <see cref="CodeAssist.CodeAssistSettings.LoadReferences"/> setting on; otherwise the agent fetches what it needs with get_definition.
    /// </summary>
    public class StartCodeAssistSessionCommand : BaseCommand
    {
        protected virtual bool FullSync => false;

        protected virtual string Title => "Start Code Assist Session";

        /// <summary>Why this can't run while a session window is open for the project; null brings that window forward instead.</summary>
        protected virtual string? OpenSessionBlocks => null;

        public override string CommandName => "Code Assist: Start Session";

        public override string CommandDescription =>
            "Sync the open project to a folder for a coding agent (only what changed since the last session)";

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

            // A session lasts until End Session: one still going is continued or started fresh (one question). A throwaway
            // ledger for the decision; the session reads its own from disk when its window opens.
            SessionLedger? ledger = null;
            bool asked = false;
            if (TracksSession)
            {
                var current = new SessionLedger(target.Root);
                // Locked just now: read empty it would pass for "no session", and a sync would begin over one still going.
                if (SessionLifecycle.RefuseStart(current) is { } unread)
                {
                    Debug.Log($"CodeAssist: start session for {projectName} refused: {SessionLedger.FileName} couldn't be read");
                    DebugProjectUi.ShowText(appDesigner, Title, unread);
                    return;
                }
                var waiting = LeftoverChanges(repository);
                var choice = SessionLifecycle.Decide(current, () => AskContinue(appDesigner, Title, projectName, current, waiting.Count, leftovers: true));
                Debug.Log($"CodeAssist: start session for {projectName}: {choice}");
                if (choice == SessionStartChoice.Cancel) return;
                asked = choice != SessionStartChoice.New;
                // New and fresh begin below (after the baseline, or at HEAD over leftovers): Begin replaces the old state, so
                // a fresh start that's cancelled or fails before then keeps the old session whole. A continued one is kept.
                ledger = choice == SessionStartChoice.Continue ? null : current;
                if (asked)
                {
                    // The agent may have changed files while the question was up: what's there now decides.
                    waiting = LeftoverChanges(repository);
                    if (waiting.Count > 0)
                    {
                        // A sync can't run over them, whichever was chosen: review them first. Started fresh, at the current HEAD.
                        if (mainForm != null)
                        {
                            if (ledger != null && repository.BaselineId is { } head) ledger.Begin(head);
                            ShowLeftovers(appDesigner, mainForm, target.Root, projectName, waiting.Count);
                        }
                        return;
                    }
                }
            }

            // Asked already, the developer answered the one question; otherwise today's leftover prompt.
            if (!asked && HasLeftoverChanges(appDesigner, repository, out int leftoverCount))
            {
                // Syncing now would overwrite the agent's files with the database's; review them first.
                if (leftoverCount > 0 && mainForm != null)
                {
                    if (ledger != null && repository.BaselineId is { } head) ledger.Begin(head);
                    ShowLeftovers(appDesigner, mainForm, target.Root, projectName, leftoverCount);
                }
                return;
            }
            SyncReport? syncReport = null;
            string? extra = null;
            bool full = FullSync;
            bool loadReferences = CodeAssist.CodeAssistSettings.LoadReferences;
            string? referencesNote = null;
            var mainHandle = System.Diagnostics.Process.GetProcessById((int)appDesigner.ProcessId).MainWindowHandle;

            using var progress = new OperationProgressDialog(Title, dialog =>
            {
                syncReport = new ProjectSyncEngine().Sync(target.State, target.DataManager, target.Context,
                    dialog.Progress, dialog.Token, fullSync: full);
                if (syncReport.Cancelled) return Task.CompletedTask;

                if (loadReferences) referencesNote = LoadReferences(target, dialog.Progress, dialog.Token, full);

                // What the agent starts from; review compares against it.
                dialog.Progress.Report(new SyncProgress("Recording the baseline", 0, 0, "git commit in the session folder"));
                repository.Ensure();
                repository.CommitBaseline($"Baseline for {projectName} ({DateTime.Now:yyyy-MM-dd HH:mm})");
                // A new (or freshly started) session starts from this baseline; a continued one keeps its history.
                if (ledger != null) ledger.Begin(repository.BaselineId ?? throw new InvalidOperationException("The baseline wasn't committed."));
                extra = AfterBaseline(target, repository, projectName, dialog.Progress);
                return Task.CompletedTask;
            }, mainHandle);
            var result = progress.ShowDialog(new WindowWrapper(mainHandle));

            Debug.Log($"CodeAssist: {result}; project {syncReport?.Mode}: {syncReport?.DefinitionsSynced} read, " +
                      $"{syncReport?.DefinitionsUnchanged} unchanged, to {target.Root}");

            if (result != DialogResult.OK || mainForm == null)
            {
                string summary = Summarize(result, progress.Error, target.Root, syncReport);
                if (DebugProjectUi.Confirm(appDesigner, Title, summary, "Open Folder"))
                {
                    try { System.Diagnostics.Process.Start("explorer.exe", $"\"{target.Root}\""); }
                    catch (Exception ex) { Debug.Log($"CodeAssist: couldn't open the folder: {ex.Message}"); }
                }
                return;
            }

            string note = SessionNote(syncReport);
            if (referencesNote != null) note += " " + referencesNote;
            Ready(appDesigner, mainForm, target, projectName, note, extra);
        }

        /// <summary>
        /// Copies every definition the project's code uses into .refs/ (<see cref="CodeAssist.CodeAssistSettings.LoadReferences"/>),
        /// before the baseline so they're part of it. A failure is noted, not fatal: the agent can still
        /// fetch what it needs with get_definition.
        /// </summary>
        private static string LoadReferences(SyncTarget target, IProgress<SyncProgress> progress, CancellationToken token, bool full)
        {
            try
            {
                progress.Report(new SyncProgress("Finding the definitions the project uses", 0, 0, ""));
                var loader = new ReferenceLoader(target.DataManager, target.Context.Filter);
                var plan = loader.Discover(target.Root, target.State, progress: progress, cancellationToken: token, fullLoad: full);
                int found = plan.ToLoad.Count();
                if (found == 0) return "References: none to load.";
                var report = loader.Apply(plan, progress);
                Debug.Log($"CodeAssist: references {report.DefinitionsSynced} read, {report.DefinitionsUnchanged} unchanged, to {target.Root}");
                return $"References: {report.DefinitionsSynced + report.DefinitionsUnchanged:N0} definitions in .refs/ ({report.DefinitionsSynced:N0} read).";
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, "CodeAssist: loading references failed");
                return $"References weren't loaded: {ex.Message}";
            }
        }

        /// <summary>Runs in the progress dialog after the baseline is committed; its result goes to <see cref="Ready"/>.</summary>
        private protected virtual string? AfterBaseline(SyncTarget target, SessionRepository repository, string projectName,
            IProgress<SyncProgress> progress) => null;

        /// <summary>The folder is synced and committed: opens the coding agent and the session window.</summary>
        private protected virtual void Ready(AppDesignerProcess appDesigner, MainForm mainForm, SyncTarget target,
            string projectName, string note, string? extra)
        {
            var agent = AgentLauncher.FromSettings();
            CodeAssist.Connector.McpConfig.Write(target.Root); // so the agent finds AppRefiner's tools when it starts
            string? launchError = agent == CodingAgent.None ? null : AgentLauncher.Launch(agent, target.Root);
            if (launchError != null) note = $"Couldn't open {AgentLauncher.NameOf(agent)}: {launchError}";
            // Review from the start: the agent's changes appear as it makes them, and its submissions land there.
            ShowWindow(appDesigner, mainForm, target.Root, projectName, note, openReview: true);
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
            CodeAssist.Connector.McpConfig.Write(root); // before the agent opens the folder
            CodeAssistSession.Register(session);
            mainForm.Invoke(() =>
            {
                var window = new CodeAssistSessionWindow(session, note, mainHandle);
                session.Window = window;
                window.Show(new WindowWrapper(mainHandle));
                if (openReview) window.OpenReview(note: note);
            });
        }

        /// <summary>
        /// Whether this command begins and continues sessions (Start Session); false for Export, which only syncs and
        /// records a baseline, and never asks to continue.
        /// </summary>
        protected virtual bool TracksSession => true;

        /// <summary>
        /// Asks whether to continue the session the ledger holds or start fresh (<see cref="SessionContinueDialog"/>, owned by
        /// App Designer): true to continue, false to start fresh, null to cancel. <paramref name="leftovers"/>: Start
        /// Session's wording, with the number of changes waiting to review; false for a zip import.
        /// </summary>
        internal static bool? AskContinue(AppDesignerProcess appDesigner, string title, string projectName, SessionLedger ledger,
            int waiting, bool leftovers)
        {
            var mainHandle = System.Diagnostics.Process.GetProcessById((int)appDesigner.ProcessId).MainWindowHandle;
            return SessionContinueDialog.Ask(title, SessionLifecycle.ContinueText(projectName, ledger.StartedUtc, waiting, leftovers), mainHandle);
        }

        /// <summary>Opens review on what an earlier session left in the folder, without a sync.</summary>
        private static void ShowLeftovers(AppDesignerProcess appDesigner, MainForm mainForm, string root, string projectName, int count) =>
            ShowWindow(appDesigner, mainForm, root, projectName,
                $"{count} change(s) left from the last session (no sync was run). Review them, " +
                "then end this session and start a new one to sync.", openReview: true);

        /// <summary>The changes the folder holds against its baseline (none if it has no repository or can't be read).</summary>
        private static List<ChangedFile> LeftoverChanges(SessionRepository repository)
        {
            if (!repository.Exists) return new List<ChangedFile>();
            try
            {
                return repository.Changes();
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: couldn't read leftover changes: {ex.Message}");
                return new List<ChangedFile>();
            }
        }

        /// <summary>
        /// Whether the folder has changes an earlier session left unreviewed. If so it lists them and
        /// asks to review them (a new sync would overwrite them): <paramref name="count"/> is their
        /// number when the user chose to review, 0 when they cancelled. Either way the caller doesn't sync.
        /// </summary>
        private bool HasLeftoverChanges(AppDesignerProcess appDesigner, SessionRepository repository, out int count)
        {
            count = 0;
            var leftover = LeftoverChanges(repository);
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
        private static string SessionNote(SyncReport? syncReport)
        {
            string note = syncReport == null ? string.Empty
                : $"Project: {syncReport.DefinitionsSynced + syncReport.DefinitionsUnchanged:N0} definitions ({syncReport.DefinitionsSynced:N0} read).";
            int problems = (syncReport?.Errors.Count ?? 0) +
                           (syncReport?.Unsupported.Count ?? 0) + (syncReport?.Missing.Count ?? 0);
            if (problems > 0) note += $" {problems} item(s) not synced: see {SyncPaths.LastSyncReportFile}.";
            return note;
        }

        /// <summary>A few lines for the user; the full reports are in the folder.</summary>
        private static string Summarize(DialogResult result, Exception? error, string root,
            SyncReport? syncReport)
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

            int warnings = syncReport?.Warnings.Count ?? 0;
            int errors = syncReport?.Errors.Count ?? 0;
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
