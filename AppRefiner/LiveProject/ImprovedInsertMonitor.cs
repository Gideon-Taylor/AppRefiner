namespace AppRefiner.LiveProject
{
    /// <summary>
    /// Improved Insert for one App Designer: when an item is added to the open project, also adds
    /// the definitions it needs that App Designer leaves out (see <see cref="RequiredItems"/>).
    /// </summary>
    /// <remarks>
    /// Each added, unsaved item is dealt with once, so a definition the user then removes isn't put
    /// straight back. Removing the item itself and adding it again deals with it again. Items whose
    /// rule is off aren't marked, so turning it on picks them up.
    /// </remarks>
    public sealed class ImprovedInsertMonitor : IDisposable
    {
        private const int DeleteAction = 1; // LiveProjectItemAttrs.UpgradeAction

        private readonly AppDesignerProcess appDesigner;
        private volatile RequiredItemKinds kinds;
        private readonly object sync = new();
        private bool running;
        private bool rerun;
        private volatile bool disposed;

        // Items already dealt with, by project. Only touched by the one running pass.
        private readonly Dictionary<string, HashSet<string>> handled = new(StringComparer.OrdinalIgnoreCase);

        private ImprovedInsertMonitor(AppDesignerProcess appDesigner, RequiredItemKinds kinds)
        {
            this.appDesigner = appDesigner;
            this.kinds = kinds;
        }

        /// <summary>Starts watching the project; returns null (with the reason) if the watch can't start.</summary>
        public static ImprovedInsertMonitor? Start(AppDesignerProcess appDesigner, RequiredItemKinds kinds, out string? failure)
        {
            if (!appDesigner.StartProjectWatch(out failure)) return null;
            var monitor = new ImprovedInsertMonitor(appDesigner, kinds);
            appDesigner.ProjectChanged += monitor.OnProjectChanged;
            Debug.Log($"ImprovedInsert: started for process {appDesigner.ProcessId}");
            monitor.Trigger(); // the project may already have unsaved additions
            return monitor;
        }

        /// <summary>Changes which rules apply, and looks at the project again with them.</summary>
        public void SetKinds(RequiredItemKinds value)
        {
            kinds = value;
            Trigger();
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
            Debug.Log($"ImprovedInsert: stopped for process {appDesigner.ProcessId}");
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
                    catch (Exception ex) { Debug.Log($"ImprovedInsert: pass failed - {ex}"); }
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

            var added = snap.Items.Where(IsNewItem).Select(i => (Item: i, Id: Identity(i))).ToList();
            if (!handled.TryGetValue(snap.Name, out var done))
                handled[snap.Name] = done = new HashSet<string>(StringComparer.Ordinal);
            done.IntersectWith(added.Select(a => a.Id)); // saved or removed since

            foreach (var (item, id) in added)
            {
                if (disposed) return;
                if (done.Contains(id) || (RequiredItems.KindOf(item) & kinds) == 0) continue;

                var dataManager = appDesigner.DataManager;
                if (RequiredItems.NeedsDatabase(item) && dataManager?.IsConnected != true)
                {
                    // Not marked as done: the next project change tries again.
                    Debug.Log($"ImprovedInsert: [{LiveProjectKeyText.Format(item.Keys)}] needs a database connection to find what it requires; skipped");
                    continue;
                }

                IReadOnlyList<RequiredItem> required;
                try
                {
                    required = RequiredItems.For(item, dataManager);
                }
                catch (Exception ex)
                {
                    Debug.Log($"ImprovedInsert: couldn't find what [{LiveProjectKeyText.Format(item.Keys)}] requires: {ex.Message}");
                    continue;
                }

                if (required.Any(r => !RequiredItems.IsPresent(snap, r)))
                {
                    // Look again: the lookup and earlier inserts took time, and another project may be open now.
                    var fresh = await SnapshotAsync();
                    if (fresh == null || !fresh.Name.Equals(snap.Name, StringComparison.OrdinalIgnoreCase)) return;
                    if (!fresh.Items.Any(i => IsNewItem(i) && Identity(i) == id)) continue;
                    if (!await AddMissingAsync(fresh, item, required)) return;
                }
                done.Add(id);
            }
        }

        /// <summary>Adds what the project lacks. False if App Designer stayed busy, so the item should be tried again.</summary>
        private async Task<bool> AddMissingAsync(LiveProjectState snap, LiveProjectItem item, IReadOnlyList<RequiredItem> required)
        {
            string project = string.IsNullOrEmpty(snap.Name) ? "(new project)" : snap.Name;
            foreach (var need in required.Where(r => !RequiredItems.IsPresent(snap, r)))
            {
                if (disposed) return false;
                var result = await InsertAsync(need);
                if (result.Succeeded)
                {
                    Debug.Log($"ImprovedInsert: added {need.Description} to {project} for [{LiveProjectKeyText.Format(item.Keys)}]");
                    continue;
                }
                Debug.Log($"ImprovedInsert: couldn't add {need.Description} [{LiveProjectKeyText.Format(need.Keys)}]: {result.Status} {result.Error}" +
                          (result.Collateral.Count > 0
                              ? "; App Designer changed instead: " + string.Join(", ",
                                  result.Collateral.Select(c => $"type {c.ObjectType} [{LiveProjectKeyText.Format(c.Keys)}]"))
                              : ""));
                // The rest of this item's chain would likely fail the same way.
                return result.Status != LiveProjectStatus.Busy;
            }
            return true;
        }

        private async Task<ProjectOperationResult> InsertAsync(RequiredItem need)
        {
            for (int attempt = 1; ; attempt++)
            {
                var result = await appDesigner.RestoreProjectItemAsync(need.ObjectType, need.Keys);
                if (result.Status != LiveProjectStatus.Busy || attempt == 5 || disposed) return result;
                await Task.Delay(500);
            }
        }

        // An item marked for deletion on the Upgrade tab doesn't need its parents.
        private static bool IsNewItem(LiveProjectItem item) =>
            item.Status == LiveProjectItemStatus.AddedUnsaved && !(item.Attrs.Valid && item.Attrs.UpgradeAction == DeleteAction);

        private static string Identity(LiveProjectItem item) => item.ObjectType + "|" + string.Join("|",
            item.Keys.Take(LiveProjectItem.SignificantKeyCount(item.Keys)).Select(k => $"{k.ClassId}={k.Value}"));

        private async Task<LiveProjectState?> SnapshotAsync()
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var snap = appDesigner.GetLiveProjectState(out string? failure);
                if (snap == null)
                {
                    Debug.Log($"ImprovedInsert: snapshot failed - {failure}");
                    return null;
                }
                if (snap.Status == LiveProjectStatus.Ok) return snap;
                if (snap.Status != LiveProjectStatus.Busy) return null; // NoProject etc.
                await Task.Delay(200);
            }
            return null; // still busy; the operation's own change will trigger another pass
        }
    }
}
