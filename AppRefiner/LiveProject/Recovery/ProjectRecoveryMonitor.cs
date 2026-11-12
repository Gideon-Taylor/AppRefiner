namespace AppRefiner.LiveProject.Recovery
{
    /// <summary>
    /// Keeps a recovery snapshot of one App Designer's unsaved project changes. On every project
    /// change notification it reads the project and writes the pending items (unsaved additions
    /// and removals) to <see cref="RecoveryStore"/>, or deletes the session's file once nothing is
    /// pending (after a save, or opening another project).
    /// </summary>
    public sealed class ProjectRecoveryMonitor : IDisposable
    {
        private readonly AppDesignerProcess appDesigner;
        private readonly RecoverySnapshot session;
        private readonly object sync = new();
        private bool running;
        private bool rerun;
        private bool disposed;
        // Fingerprint of the pending items last written; empty once the file is deleted. Starts
        // non-empty so the first pass also clears a file left by an earlier AppRefiner run for
        // this same (still running) session.
        private string lastWritten = "(unknown)";

        private ProjectRecoveryMonitor(AppDesignerProcess appDesigner, RecoverySnapshot session)
        {
            this.appDesigner = appDesigner;
            this.session = session;
        }

        public string Database => session.Database;

        public string Oprid => session.Oprid;

        /// <summary>This session's process start time, for <see cref="RecoveryStore.MarkEnded"/>.</summary>
        public DateTime ProcessStartUtc => session.ProcessStartUtc;

        /// <summary>Starts watching; returns null (with the reason) if the project watch can't start.</summary>
        public static ProjectRecoveryMonitor? Start(AppDesignerProcess appDesigner, string database, string oprid, out string? failure)
        {
            DateTime started;
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById((int)appDesigner.ProcessId);
                started = process.StartTime.ToUniversalTime();
            }
            catch (Exception ex)
            {
                failure = $"Couldn't read the App Designer process start time: {ex.Message}";
                return null;
            }

            if (!appDesigner.StartProjectWatch(out failure)) return null;

            var monitor = new ProjectRecoveryMonitor(appDesigner, new RecoverySnapshot
            {
                Database = database,
                Oprid = oprid,
                ProcessId = (int)appDesigner.ProcessId,
                ProcessStartUtc = started,
            });
            appDesigner.ProjectChanged += monitor.OnProjectChanged;
            Debug.Log($"ProjectRecovery: watching process {appDesigner.ProcessId} ({database}/{oprid})");
            monitor.Trigger();   // the project may already have unsaved changes
            return monitor;
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
            }
            appDesigner.ProjectChanged -= OnProjectChanged;
            appDesigner.StopProjectWatch();
            Debug.Log($"ProjectRecovery: stopped watching process {appDesigner.ProcessId}");
        }

        private void OnProjectChanged(AppDesignerProcess _, bool modified) => Trigger();

        // One pass at a time; changes during a pass collapse into one more pass.
        private void Trigger()
        {
            lock (sync)
            {
                if (disposed) return;
                if (running) { rerun = true; return; }
                running = true;
            }
            Task.Run(async () =>
            {
                while (true)
                {
                    try { await RunPassAsync(); }
                    catch (Exception ex) { Debug.Log($"ProjectRecovery: snapshot pass failed - {ex}"); }
                    lock (sync)
                    {
                        if (!rerun || disposed) { running = false; return; }
                        rerun = false;
                    }
                }
            });
        }

        private async Task RunPassAsync()
        {
            var state = await SnapshotAsync();
            if (state == null) return;

            var pending = state.Items.Where(i => i.IsPending).Select(RecoveryItem.From).ToList();
            lock (sync)
            {
                if (disposed) return;
                if (pending.Count == 0)
                {
                    if (lastWritten.Length == 0) return;
                    RecoveryStore.Delete(session);
                    lastWritten = string.Empty;
                    Debug.Log($"ProjectRecovery: nothing pending in {Describe(state)}; snapshot removed");
                    return;
                }

                session.ProjectName = state.Name;
                session.Items = pending;
                // Skip identical rewrites (an Upgrade-tab edit can notify without changing pending items).
                string fingerprint = state.Name + "|" + string.Join("|", pending.Select(p =>
                    $"{p.ObjectType}:{p.Status}:{p.DisplayName()}:{p.Attrs?.UpgradeAction}:{p.Attrs?.TakeAction}"));
                if (fingerprint == lastWritten) return;
                session.TakenUtc = DateTime.UtcNow;
                RecoveryStore.Save(session);
                lastWritten = fingerprint;
            }
            Debug.Log($"ProjectRecovery: saved {pending.Count} pending item(s) of {Describe(state)}");
        }

        private static string Describe(LiveProjectState state) =>
            state.Name.Length == 0 ? "the new project" : $"project {state.Name}";

        // A snapshot taken while a project operation runs answers Busy; try again shortly.
        private async Task<LiveProjectState?> SnapshotAsync()
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                var state = appDesigner.GetLiveProjectState(out string? failure);
                if (state == null)
                {
                    Debug.Log($"ProjectRecovery: snapshot failed - {failure}");
                    return null;
                }
                if (state.Status == LiveProjectStatus.Ok) return state;
                if (state.Status != LiveProjectStatus.Busy)
                {
                    Debug.Log($"ProjectRecovery: snapshot {state.Status} - {state.Error}");
                    return null;
                }
                await Task.Delay(500);
                if (disposed) return null;
            }
            Debug.Log("ProjectRecovery: project stayed busy; will snapshot on the next change");
            return null;
        }
    }
}
