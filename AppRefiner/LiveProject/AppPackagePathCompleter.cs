namespace AppRefiner.LiveProject
{
    /// <summary>
    /// Keeps an App Designer project copyable: when an Application Package PeopleCode item (an
    /// app class) is added, App Designer adds only the PeopleCode, not the packages it lives in,
    /// and copying the project to another database then fails. On every project change this
    /// adds any missing package (root and each subpackage) for added, unsaved app classes.
    /// </summary>
    /// <remarks>
    /// Package keys mirror PSPACKAGEDEFN: APPLICATION_PACKAGE is the package's own name,
    /// PACKAGEROOT the top-level package, and PACKAGEQUALIFYPATH its qualify path (see
    /// <see cref="AppPackagePaths.QualifyPath"/>). Live-confirmed for a root package (ADS / ADS / ".") and a
    /// direct subpackage (Test / ZZ_CF / ":"); each derived insert is checked against a fresh
    /// snapshot.
    /// </remarks>
    public sealed class AppPackagePathCompleter : IDisposable
    {
        public const int AppPackageType = AppPackagePaths.AppPackageType;
        public const int AppPackagePeopleCodeType = AppPackagePaths.AppPackagePeopleCodeType;

        private readonly AppDesignerProcess appDesigner;
        private readonly object sync = new();
        private bool running;
        private bool rerun;
        private bool disposed;

        // Packages already added (or given up on) for each project, so a package the user then
        // removes isn't put straight back.
        private readonly Dictionary<string, HashSet<string>> handled = new(StringComparer.OrdinalIgnoreCase);

        private AppPackagePathCompleter(AppDesignerProcess appDesigner)
        {
            this.appDesigner = appDesigner;
        }

        /// <summary>Starts watching the project; returns null (with the reason) if the watch can't start.</summary>
        public static AppPackagePathCompleter? Start(AppDesignerProcess appDesigner, out string? failure)
        {
            if (!appDesigner.StartProjectWatch(out failure)) return null;
            var completer = new AppPackagePathCompleter(appDesigner);
            appDesigner.ProjectChanged += completer.OnProjectChanged;
            Debug.Log("AppPackagePathCompleter: started");
            completer.Trigger(); // the project may already have orphaned classes
            return completer;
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
            Debug.Log("AppPackagePathCompleter: stopped");
        }

        private void OnProjectChanged(AppDesignerProcess _, bool modified) => Trigger();

        // One pass at a time. Our own inserts raise further notifications; those collapse into
        // one rerun, which finds nothing left to add.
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
                    catch (Exception ex) { Debug.Log($"AppPackagePathCompleter: pass failed - {ex}"); }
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
            var snap = await SnapshotAsync();
            if (snap == null) return;

            var missing = FindMissingPackages(snap);
            if (missing.Count == 0) return;

            string project = string.IsNullOrEmpty(snap.Name) ? "(new project)" : snap.Name;
            HashSet<string>? done;
            lock (sync)
            {
                if (!handled.TryGetValue(project, out done))
                    handled[project] = done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            foreach (var (path, keys) in missing)
            {
                if (disposed) return;
                if (!done.Add(path)) continue;

                var result = await appDesigner.RestoreProjectItemAsync(AppPackageType, keys);
                if (result.Succeeded)
                {
                    Debug.Log($"AppPackagePathCompleter: added package {path} to {project} " +
                              $"[{LiveProjectKeyText.Format(keys)}]");
                }
                else
                {
                    // Stop on the first failure: deeper packages would likely fail the same way,
                    // and the log shows what App Designer did instead.
                    Debug.Log($"AppPackagePathCompleter: couldn't add package {path} " +
                              $"[{LiveProjectKeyText.Format(keys)}]: {result.Status} {result.Error}" +
                              (result.Collateral.Count > 0
                                  ? "; App Designer changed instead: " + string.Join(", ",
                                      result.Collateral.Select(c => $"type {c.ObjectType} [{LiveProjectKeyText.Format(c.Keys)}]"))
                                  : ""));
                    return;
                }
            }
        }

        private async Task<LiveProjectState?> SnapshotAsync()
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var snap = appDesigner.GetLiveProjectState(out string? failure);
                if (snap == null)
                {
                    Debug.Log($"AppPackagePathCompleter: snapshot failed - {failure}");
                    return null;
                }
                if (snap.Status == LiveProjectStatus.Ok) return snap;
                if (snap.Status != LiveProjectStatus.Busy) return null; // NoProject etc.
                await Task.Delay(200);
            }
            return null; // still busy; the operation's own change will trigger another pass
        }

        public static List<(string Path, IReadOnlyList<LiveProjectKey> Keys)> FindMissingPackages(LiveProjectState snap) =>
            AppPackagePaths.FindMissingPackages(snap);
    }
}
