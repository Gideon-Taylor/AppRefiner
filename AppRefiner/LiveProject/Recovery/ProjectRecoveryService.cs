using AppRefiner.Dialogs;
using System.Text;

namespace AppRefiner.LiveProject.Recovery
{
    /// <summary>
    /// Project recovery: while enabled, each signed-on App Designer gets a
    /// <see cref="ProjectRecoveryMonitor"/> that keeps a snapshot of its unsaved project changes.
    /// When an App Designer for the same database and operator comes to the foreground, snapshots
    /// left by sessions that are gone (and weren't closed normally) are offered for restore.
    /// Snapshots of sessions closed normally aren't offered, but are kept for
    /// <see cref="RetentionDays"/> so <see cref="RecoverOnRequest"/> (Instances tab, command
    /// palette) can still restore them, e.g. after answering "No" to the save prompt by mistake.
    /// MainForm calls in on the UI thread.
    /// </summary>
    public sealed class ProjectRecoveryService : IDisposable
    {
        private readonly Dictionary<uint, ProjectRecoveryMonitor> monitors = new();
        private readonly HashSet<uint> offered = new();     // processes already checked for snapshots to offer
        private readonly HashSet<uint> offering = new();    // processes with a recovery dialog on screen
        private readonly HashSet<string> declined = new(StringComparer.OrdinalIgnoreCase);  // "Later" this AppRefiner run
        private readonly object gate = new();               // guards the three sets (UI thread and offer tasks)

        public bool Enabled { get; private set; }

        /// <summary>How long snapshots of normally closed sessions are kept.</summary>
        public int RetentionDays { get; private set; }

        public ProjectRecoveryService(bool enabled, int retentionDays)
        {
            Enabled = enabled;
            RetentionDays = Math.Max(0, retentionDays);
            int days = RetentionDays;
            Task.Run(() => RecoveryStore.Sweep(days));
        }

        public void SetRetentionDays(int days)
        {
            RetentionDays = Math.Max(0, days);
            int sweep = RetentionDays;
            Task.Run(() => RecoveryStore.Sweep(sweep));
        }

        /// <summary>
        /// Recovery asked for by hand for <paramref name="appDesigner"/>: lists every kept snapshot
        /// for its database and operator from sessions that are gone, including ones closed
        /// normally, and offers the one picked. Works whether or not recovery is enabled.
        /// </summary>
        public void RecoverOnRequest(AppDesignerProcess appDesigner)
        {
            uint pid = appDesigner.ProcessId;
            if (string.IsNullOrEmpty(appDesigner.DBName))
            {
                ShowMessageLater(appDesigner, "Sign in to App Designer first: recovery looks up changes by database and user.");
                return;
            }
            string? oprid = monitors.TryGetValue(pid, out var monitor) ? monitor.Oprid : appDesigner.GetOprid(out _);
            if (oprid == null)
            {
                ShowMessageLater(appDesigner, "Couldn't tell which user is signed in to this App Designer yet. Try again once it's signed in.");
                return;
            }
            string database = appDesigner.DBName;

            lock (gate)
            {
                if (offering.Contains(pid)) return;   // a recovery dialog is already up
                offering.Add(pid);
            }
            Task.Delay(100).ContinueWith(async _ =>
            {
                try
                {
                    var snapshots = RecoveryStore.Load(database, oprid)
                        .Where(s => s.Items.Count > 0 && !RecoveryStore.IsSessionAlive(s))
                        .ToList();
                    if (snapshots.Count == 0)
                    {
                        ShowMessage(appDesigner, $"No unsaved project changes are kept for {database} ({oprid}).");
                        return;
                    }

                    await OfferSnapshotsAsync(appDesigner, snapshots, database, oprid, automatic: false);
                }
                catch (Exception ex)
                {
                    Debug.Log($"ProjectRecovery: recovery on request failed - {ex}");
                }
                finally
                {
                    lock (gate) offering.Remove(pid);
                }
            }).Unwrap();
        }

        public void SetEnabled(bool enabled)
        {
            if (Enabled == enabled) return;
            Enabled = enabled;
            if (!enabled)
            {
                // Keep the files: turning recovery off isn't discarding anything.
                foreach (var monitor in monitors.Values) monitor.Dispose();
                monitors.Clear();
                lock (gate) offered.Clear();
            }
        }

        /// <summary>
        /// An App Designer is in the foreground (and its DB name is current). Starts its monitor
        /// once it's signed on, then offers any snapshots from dead sessions, once per process.
        /// </summary>
        public void OnActivated(AppDesignerProcess appDesigner)
        {
            if (!Enabled || string.IsNullOrEmpty(appDesigner.DBName)) return;
            uint pid = appDesigner.ProcessId;

            if (!monitors.TryGetValue(pid, out var monitor))
            {
                string? oprid = appDesigner.GetOprid(out string? oprFailure);
                if (oprid == null)
                {
                    Debug.Log($"ProjectRecovery: no OPRID yet for process {pid} ({oprFailure}); will retry on activation");
                    return;
                }
                monitor = ProjectRecoveryMonitor.Start(appDesigner, appDesigner.DBName, oprid, out string? failure);
                if (monitor == null)
                {
                    Debug.Log($"ProjectRecovery: can't watch process {pid}: {failure}");
                    return;
                }
                monitors[pid] = monitor;
            }

            lock (gate)
            {
                if (offering.Contains(pid) || !offered.Add(pid)) return;
            }
            var candidates = RecoveryStore.Load(monitor.Database, monitor.Oprid)
                .Where(s => s.End != RecoverySessionEnd.Closed)
                .Where(s => s.Items.Count > 0)
                .Where(s => { lock (gate) return !declined.Contains(s.SessionKey); })
                .Where(s => !RecoveryStore.IsSessionAlive(s))
                .ToList();
            if (candidates.Count == 0) return;

            Debug.Log($"ProjectRecovery: {candidates.Count} snapshot(s) to offer in process {pid}");
            lock (gate) offering.Add(pid);
            Task.Delay(100).ContinueWith(async _ =>
            {
                try
                {
                    await OfferSnapshotsAsync(appDesigner, candidates, monitor.Database, monitor.Oprid, automatic: true);
                }
                catch (Exception ex)
                {
                    Debug.Log($"ProjectRecovery: offer failed - {ex}");
                }
                finally
                {
                    lock (gate) offering.Remove(pid);
                }
            }).Unwrap();
        }

        /// <summary>
        /// The hook saw App Designer's main window being destroyed: a normal close, after the user
        /// answered the save prompt. Stops watching (so App Designer's own teardown isn't recorded)
        /// and marks the snapshot closed. This is what tells a normal close from a crash; the exit
        /// code can't: pside returns 3 from a normal close, with or without AppRefiner (verified on 8.61).
        /// </summary>
        public void OnClosedNormally(uint processId)
        {
            if (!monitors.Remove(processId, out var monitor)) return;
            monitor.Dispose();
            RecoveryStore.MarkEnded((int)processId, monitor.ProcessStartUtc, RecoverySessionEnd.Closed, exitCode: null);
        }

        /// <summary>
        /// An App Designer exited: stop watching it and record how it ended on its snapshot, unless
        /// <see cref="OnClosedNormally"/> already did: an exit without that notification is a crash
        /// (or a kill), whatever the exit code.
        /// </summary>
        public void OnExited(uint processId, DateTime? processStartUtc, int? exitCode)
        {
            lock (gate) offered.Remove(processId);
            DateTime? started = processStartUtc;
            if (monitors.Remove(processId, out var monitor))
            {
                started ??= monitor.ProcessStartUtc;
                monitor.Dispose();
            }
            if (started is DateTime s)
                RecoveryStore.MarkEnded((int)processId, s,
                    RecoverySessionEnd.Crashed, exitCode);
        }

        public void Dispose()
        {
            foreach (var monitor in monitors.Values) monitor.Dispose();
            monitors.Clear();
        }

        // ---- offer and restore (runs off the UI thread; dialogs are owned by App Designer) ----

        /// <summary>
        /// Offers <paramref name="snapshots"/> (newest first), once: with more than one the user
        /// picks one from a list first. Whatever isn't picked or dealt with stays on disk: offered
        /// automatically, it isn't offered again until the next App Designer start, and it can
        /// always be recovered on request (Instances tab, command palette).
        /// </summary>
        private async Task OfferSnapshotsAsync(AppDesignerProcess appDesigner, List<RecoverySnapshot> snapshots,
            string database, string oprid, bool automatic)
        {
            RecoverySnapshot? pick = snapshots[0];
            if (snapshots.Count > 1)
            {
                var mainHandle = MainWindow(appDesigner);
                string intro = automatic
                    ? $"App Designer sessions on {database} ({oprid}) ended without saving their project changes. Pick one to review and restore; " +
                      "the others stay available from Recover Project... on AppRefiner's Instances tab."
                    : $"Unsaved project changes kept from App Designer sessions on {database} ({oprid}). Pick one to review and restore.";
                using var picker = new RecoverySnapshotPickerDialog(snapshots, intro, automatic ? "Ask Me Later" : "Cancel", mainHandle);
                picker.ShowDialog(new WindowWrapper(mainHandle));
                pick = picker.Selected;
            }
            if (pick != null) await OfferAsync(appDesigner, pick);

            if (automatic)
            {
                var rest = snapshots.Where(s => s != pick).ToList();
                lock (gate) foreach (var s in rest) declined.Add(s.SessionKey);
                if (rest.Count > 0) Debug.Log($"ProjectRecovery: {rest.Count} other snapshot(s) not offered again this session");
            }
        }

        /// <summary>
        /// Offers one snapshot and carries out the choice. True when it was dealt with (restored or
        /// discarded); false when it's kept for later.
        /// </summary>
        private async Task<bool> OfferAsync(AppDesignerProcess appDesigner, RecoverySnapshot snapshot)
        {
            var current = appDesigner.GetLiveProjectState(out string? failure);
            if (current == null || current.Status != LiveProjectStatus.Ok)
            {
                Debug.Log($"ProjectRecovery: can't read the open project to offer {snapshot.SessionKey}: {failure ?? current?.Error}");
                lock (gate) offered.Remove(appDesigner.ProcessId);   // try again on the next activation
                return false;
            }

            bool sameProject = snapshot.IsNamedProject && string.Equals(current.Name, snapshot.ProjectName, StringComparison.OrdinalIgnoreCase);
            bool opensProject = snapshot.IsNamedProject && !sameProject;
            string target;
            if (sameProject)
                target = $"Project {snapshot.ProjectName} is open now; the changes will be made to it (not saved).";
            else if (opensProject)
                target = $"Restoring opens project {snapshot.ProjectName} in place of {DescribeOpen(current)}, then makes the changes (not saved).";
            else
                target = $"That project was never saved, so restoring adds these changes to the project open now: {DescribeOpen(current)}.";

            var actions = RecoveryPlanner.Plan(snapshot, opensProject ? null : current);
            var mainHandle = MainWindow(appDesigner);
            using var dialog = new ProjectRecoveryDialog(snapshot, actions, target, mainHandle);
            dialog.ShowDialog(new WindowWrapper(mainHandle));

            switch (dialog.Choice)
            {
                case ProjectRecoveryChoice.Later:
                    lock (gate) declined.Add(snapshot.SessionKey);
                    Debug.Log($"ProjectRecovery: {snapshot.SessionKey} kept for later");
                    return false;
                case ProjectRecoveryChoice.Discard:
                    RecoveryStore.Delete(snapshot);
                    Debug.Log($"ProjectRecovery: {snapshot.SessionKey} discarded");
                    return true;
            }

            var chosen = actions.Where(a => a.Selected).Select(a => a.Item).ToHashSet();
            if (chosen.Count == 0)
            {
                RecoveryStore.Delete(snapshot);
                return true;
            }

            if (opensProject)
            {
                if (current.Items.Any(i => i.IsPending))
                {
                    ShowText(appDesigner, "Project Recovery",
                        $"{DescribeOpen(current)} has unsaved changes. Save or close it first, so opening " +
                        $"{snapshot.ProjectName} doesn't lose them. AppRefiner will offer the recovery again the next time App Designer starts.");
                    lock (gate) declined.Add(snapshot.SessionKey);
                    return false;
                }
                var open = await appDesigner.OpenProjectAsync(snapshot.ProjectName);
                var opened = appDesigner.GetLiveProjectState(out _);
                if (opened == null || opened.Status != LiveProjectStatus.Ok ||
                    !string.Equals(opened.Name, snapshot.ProjectName, StringComparison.OrdinalIgnoreCase))
                {
                    ShowText(appDesigner, "Project Recovery",
                        $"Couldn't open project {snapshot.ProjectName} ({open.Status} {open.Error}). The recovery is kept; " +
                        "AppRefiner will offer it again the next time App Designer starts.");
                    lock (gate) declined.Add(snapshot.SessionKey);
                    return false;
                }
                current = opened;
            }

            // Plan against the project as it is now (it may have just been opened).
            var plan = RecoveryPlanner.Plan(snapshot, current);
            foreach (var action in plan)
            {
                // Ticked changes still needed are applied. A ticked "already done" item only means
                // "set its Upgrade values back", which the user could only ask for when the dialog
                // showed it that way (not when the project still had to be opened).
                action.Selected = chosen.Contains(action.Item) && action.Kind switch
                {
                    RecoveryActionKind.AddBack or RecoveryActionKind.RemoveAgain => true,
                    RecoveryActionKind.AlreadyDone => !opensProject,
                    _ => false,
                };
            }

            var results = await RecoveryPlanner.ApplyAsync(appDesigner, plan);

            // Keep only what failed, so the next offer retries just that.
            var failed = results.Where(r => !r.Result.Succeeded).Select(r => r.Action.Item).ToList();
            if (failed.Count == 0)
            {
                RecoveryStore.Delete(snapshot);
            }
            else
            {
                snapshot.Items = failed;
                RecoveryStore.Save(snapshot);
            }
            ShowText(appDesigner, "Project Recovery", Report(snapshot, plan, results, failed.Count));
            return true;
        }

        private static string Report(RecoverySnapshot snapshot, List<RecoveryAction> plan,
            List<(RecoveryAction Action, ProjectOperationResult Result)> results, int failures)
        {
            var sb = new StringBuilder();
            int done = results.Count(r => r.Result.Succeeded);
            sb.AppendLine($"Restored {done} of {results.Count} change(s) to {snapshot.ProjectDisplayName}. The project isn't saved yet.");
            if (failures > 0) sb.AppendLine($"{failures} couldn't be restored; AppRefiner will offer those again the next time App Designer starts.");
            sb.AppendLine();
            foreach (var (action, result) in results)
            {
                sb.AppendLine($"{(result.Succeeded ? "OK    " : "FAILED")} {action.KindText,-13} {action.Item.ObjectTypeName,-22} {action.Item.DisplayName()}");
                if (!result.Succeeded) sb.AppendLine($"       {result.Status}: {result.Error}");
                foreach (var extra in result.Collateral)
                    sb.AppendLine($"       App Designer also changed {extra.ObjectTypeName} {string.Join(".", extra.Keys.Select(k => k.Value))}");
            }
            var skipped = plan.Where(a => !results.Any(r => r.Action == a)).ToList();
            if (skipped.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Not changed:");
                foreach (var a in skipped)
                    sb.AppendLine($"  {a.Item.ObjectTypeName,-22} {a.Item.DisplayName()}  ({(a.Note.Length > 0 ? a.Note : a.KindText)})");
            }
            return sb.ToString();
        }

        private static string DescribeOpen(LiveProjectState state) =>
            state.Name.Length == 0 ? "the new (unsaved) project" : $"project {state.Name}";

        private static IntPtr MainWindow(AppDesignerProcess appDesigner) =>
            System.Diagnostics.Process.GetProcessById((int)appDesigner.ProcessId).MainWindowHandle;

        private static void ShowMessage(AppDesignerProcess appDesigner, string text)
        {
            var mainHandle = MainWindow(appDesigner);
            using var dialog = new MessageBoxDialog(text, "Project Recovery", MessageBoxButtons.OK, mainHandle);
            dialog.ShowDialog(new WindowWrapper(mainHandle));
        }

        private static void ShowMessageLater(AppDesignerProcess appDesigner, string text) =>
            Task.Delay(100).ContinueWith(_ => ShowMessage(appDesigner, text));

        private static void ShowText(AppDesignerProcess appDesigner, string title, string text)
        {
            var mainHandle = MainWindow(appDesigner);
            using var dialog = new TextViewDialog(text, title, mainHandle);
            dialog.ShowDialog(new WindowWrapper(mainHandle));
        }
    }
}
