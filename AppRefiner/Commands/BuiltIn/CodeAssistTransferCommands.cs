using AppRefiner.CodeAssist;
using AppRefiner.ProjectSync;
using System.Text;

namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Starts a code assist session for a coding agent on another machine: syncs and commits the
    /// baseline like <see cref="StartCodeAssistSessionCommand"/>, then zips the folder next to itself
    /// instead of opening an agent. <see cref="ImportCodeAssistChangesCommand"/> brings the agent's work back.
    /// </summary>
    public class ExportCodeAssistSessionCommand : StartCodeAssistSessionCommand
    {
        protected override string Title => "Export Code Assist Session";

        public override string CommandName => "Code Assist: Export Session to Zip";

        public override string CommandDescription =>
            "Sync the open project for a coding agent on another machine and zip the folder; import the agent's changes back afterwards";

        protected override string? OpenSessionBlocks =>
            "A code assist session is open for this project. End it first (its changes stay in the folder), then export.";

        /// <summary>Export only syncs and records a baseline: it never begins a session or asks to continue one.</summary>
        protected override bool TracksSession => false;

        private protected override string? AfterBaseline(SyncTarget target, SessionRepository repository, string projectName,
            IProgress<SyncProgress> progress)
        {
            var marker = new ExportMarker
            {
                Project = target.State.Name,
                Database = target.Context.DbName,
                Oprid = target.Context.Oprid,
                Baseline = repository.BaselineId ?? throw new InvalidOperationException("The baseline wasn't committed."),
                ExportedUtc = DateTime.UtcNow,
            };
            return SessionTransfer.Export(target.Root, marker, progress);
        }

        private protected override void Ready(AppDesignerProcess appDesigner, MainForm mainForm, SyncTarget target,
            string projectName, string note, string? zipPath)
        {
            if (zipPath == null) return;
            string text =
                $"Exported {projectName} for a coding agent on another machine:\r\n\r\n" +
                $"  {zipPath}\r\n\r\n" +
                $"{note}\r\n\r\n" +
                "1. Copy the zip there and unzip it anywhere.\r\n" +
                "2. Run the agent on the unzipped folder (it reads AGENTS.md / CLAUDE.md there).\r\n" +
                "3. Zip the folder again, including the folders whose names start with a dot, and copy it back.\r\n" +
                "4. Here, run \"Code Assist: Import Changes from Zip\" with this project open, and review.\r\n\r\n" +
                "Until then, starting a session here re-syncs the folder; that's fine (the import knows what was exported), " +
                "but anything the database changes in the meantime wins over the agent's version of that file.";
            if (DebugProjectUi.Confirm(appDesigner, Title, text, "Show in Explorer"))
            {
                try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{zipPath}\""); }
                catch (Exception ex) { Debug.Log($"CodeAssist: couldn't open Explorer: {ex.Message}"); }
            }
        }
    }

    /// <summary>
    /// Takes a coding agent's work back from a zip made by <see cref="ExportCodeAssistSessionCommand"/>:
    /// puts the files it changed (relative to the exported baseline) into the sync folder, then opens
    /// the session and review on them. A file that changed here since the export isn't imported.
    /// </summary>
    public class ImportCodeAssistChangesCommand : BaseCommand
    {
        private const string Title = "Import Code Assist Changes";
        private const int ListLimit = 40;

        public override string CommandName => "Code Assist: Import Changes from Zip...";

        public override string CommandDescription =>
            "Bring a coding agent's changes back from a zip made by Export Session to Zip, and review them";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            var mainForm = context.MainForm;
            if (appDesigner == null || mainForm == null) return;

            Task.Delay(100).ContinueWith(_ =>
            {
                try
                {
                    Run(appDesigner, mainForm);
                }
                catch (Exception ex)
                {
                    Debug.Log($"CodeAssist: import failed - {ex}");
                    DebugProjectUi.ShowText(appDesigner, Title, $"Couldn't import: {ex.Message}");
                }
            });
        }

        private static void Run(AppDesignerProcess appDesigner, MainForm mainForm)
        {
            var target = SyncTarget.Resolve(appDesigner, out string? problem);
            if (target == null)
            {
                if (problem != null) DebugProjectUi.ShowText(appDesigner, Title, problem);
                return;
            }
            string root = target.Root;
            string projectName = target.State.Name.Length > 0 ? target.State.Name : "(new project)";

            string? zipPath = DebugProjectUi.PickFile(appDesigner, $"Import the agent's changes for {projectName}",
                "Zip files (*.zip)|*.zip|All files (*.*)|*.*", Path.GetDirectoryName(root));
            if (zipPath == null) return;

            ImportPlan plan;
            try
            {
                plan = SessionTransfer.Plan(root, zipPath, target.State.Name, target.Context.DbName, target.Context.Oprid);
            }
            catch (InvalidDataException ex)
            {
                DebugProjectUi.ShowText(appDesigner, Title, ex.Message);
                return;
            }

            var toImport = plan.ToImport.ToList();
            var conflicts = plan.Conflicts.ToList();
            string report = Describe(plan, toImport, conflicts, zipPath, projectName);

            if (toImport.Count == 0)
            {
                // Nothing new; if an earlier import is still waiting, that's what they want to look at.
                if (plan.AlreadyThere > 0 && DebugProjectUi.Confirm(appDesigner, Title, report, "Review"))
                {
                    var (reviewChoice, reviewLedger) = DecideSession(appDesigner, root, projectName);
                    if (reviewChoice == SessionStartChoice.Cancel) return;
                    // Nothing to write: the session begins (a new one, or fresh) before the tickets are made.
                    SessionLifecycle.ImportThenBegin(reviewLedger, reviewChoice, new SessionRepository(root).BaselineId, () => 0);
                    TicketImport(root, plan, zipPath);
                    StartCodeAssistSessionCommand.ShowWindow(appDesigner, mainForm, root, projectName,
                        $"Changes from {Path.GetFileName(zipPath)}.", openReview: true);
                }
                else if (plan.AlreadyThere == 0)
                    DebugProjectUi.ShowText(appDesigner, Title, report);
                return;
            }

            if (!DebugProjectUi.Confirm(appDesigner, Title, report, "Import and Review")) return;
            var (choice, ledger) = DecideSession(appDesigner, root, projectName);
            if (choice == SessionStartChoice.Cancel) return;
            // The files first: a fresh start clears the old session only once the import is in (an import that fails keeps
            // it whole). Then the session begins, at the commit the folder had before the import, and the tickets are made.
            string? head = new SessionRepository(root).BaselineId;
            int imported;
            try
            {
                imported = SessionLifecycle.ImportThenBegin(ledger, choice, head, () => SessionTransfer.Apply(root, plan));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Debug.LogException(ex, $"CodeAssist: importing {zipPath} into {root} failed");
                DebugProjectUi.ShowText(appDesigner, Title,
                    $"The import failed partway: {ex.Message}\r\n\r\nThe session is as it was (nothing was cleared). Files already written stay in the folder as changes; import the zip again to get the rest.");
                return;
            }
            TicketImport(root, plan, zipPath);
            string note = $"Imported {imported} change(s) from {Path.GetFileName(zipPath)}." +
                          (conflicts.Count > 0 ? $" {conflicts.Count} not imported (changed here since the export)." : "");
            StartCodeAssistSessionCommand.ShowWindow(appDesigner, mainForm, root, projectName, note, openReview: true);
        }

        /// <summary>
        /// What the import does with the session: it starts one if none is going; one still going is continued or started
        /// fresh, as Start Session asks (without the leftover wording); Cancel: import nothing. With the session's window
        /// open it's continued without asking (its own ledger, so the window sees any change). Changes nothing: the session
        /// begins once the import is in (<see cref="SessionLifecycle.ImportThenBegin"/>), on the ledger returned.
        /// </summary>
        private static (SessionStartChoice Choice, SessionLedger Ledger) DecideSession(AppDesignerProcess appDesigner, string root, string projectName)
        {
            // An open session window is the session the developer is in: the import joins it, without asking.
            var live = CodeAssistSession.Find(root);
            var ledger = live?.Ledger ?? new SessionLedger(root);
            // Couldn't be read (locked): a session begun on it isn't saved, and may be over one still going. Import nothing.
            if (SessionLifecycle.RefuseStart(ledger) is { } unread)
            {
                Debug.Log($"CodeAssist: import for {projectName} refused: {SessionLedger.FileName} couldn't be read");
                DebugProjectUi.ShowText(appDesigner, Title, unread);
                return (SessionStartChoice.Cancel, ledger);
            }
            var choice = live != null
                ? (ledger.IsActive ? SessionStartChoice.Continue : SessionStartChoice.New)
                : SessionLifecycle.Decide(ledger,
                    () => StartCodeAssistSessionCommand.AskContinue(appDesigner, Title, projectName, ledger, 0, leftovers: false));
            Debug.Log($"CodeAssist: import for {projectName}: {choice}{(live != null ? " (session open)" : "")}");
            return (choice, ledger);
        }

        /// <summary>
        /// The agent's work arrives whole: what the developer chose to take can be applied. That's what was imported, and
        /// what an earlier import of the zip left in the folder without a ticket; conflicts weren't imported, so never.
        /// </summary>
        private static void TicketImport(string root, ImportPlan plan, string zipPath)
        {
            var tickets = CodeAssistSession.Find(root)?.Tickets ?? new TicketStore(root);
            var paths = SubmissionGate.ImportPathsToTicket(plan, tickets, root);
            if (paths.Count > 0)
                SubmissionGate.TreatAsSubmitted(tickets, root, paths, TicketOrigin.Import, $"Imported from {Path.GetFileName(zipPath)}");
        }

        private static string Describe(ImportPlan plan, List<ImportedFile> toImport, List<ImportedFile> conflicts,
            string zipPath, string projectName)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{Path.GetFileName(zipPath)}: {projectName}, exported {plan.Marker.ExportedUtc.ToLocalTime():yyyy-MM-dd HH:mm}" +
                          $" (baseline {SessionTransfer.Short(plan.Marker.Baseline)}).");
            if (plan.BaselineMoved)
                sb.AppendLine("The folder has been synced again since then; files the database changed in the meantime aren't imported.");
            sb.AppendLine();

            if (toImport.Count == 0)
            {
                sb.AppendLine(plan.AlreadyThere > 0
                    ? $"All {plan.AlreadyThere} of the agent's changes are already in the folder (imported before)."
                    : "The agent didn't change anything: every file is as it was exported.");
            }
            else
            {
                sb.AppendLine($"{toImport.Count} change(s) to import " +
                              $"({toImport.Count(f => f.Change == FileChange.Modified)} modified, " +
                              $"{toImport.Count(f => f.Change == FileChange.Added)} added, " +
                              $"{toImport.Count(f => f.Change == FileChange.Deleted)} deleted):");
                foreach (var file in toImport.Take(ListLimit)) sb.AppendLine($"  {file.Change,-9} {file.Path}");
                if (toImport.Count > ListLimit) sb.AppendLine($"  ... and {toImport.Count - ListLimit} more");
                if (plan.AlreadyThere > 0) sb.AppendLine($"{plan.AlreadyThere} more are already in the folder.");
            }

            if (conflicts.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"{conflicts.Count} change(s) NOT imported, because the file changed here since the export " +
                              "(compare the zip's copy by hand if you still want the agent's version):");
                foreach (var file in conflicts.Take(ListLimit)) sb.AppendLine($"  {file.Change,-9} {file.Path}: {file.Conflict}");
                if (conflicts.Count > ListLimit) sb.AppendLine($"  ... and {conflicts.Count - ListLimit} more");
            }

            if (toImport.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Importing writes these into the sync folder as unreviewed changes and opens review. " +
                              "Nothing goes into App Designer until you apply it there.");
            }
            return sb.ToString();
        }
    }
}
