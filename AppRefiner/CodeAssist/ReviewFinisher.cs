using AppRefiner.Commands.BuiltIn;
using AppRefiner.ProjectSync;
using System.Text;

namespace AppRefiner.CodeAssist
{
    /// <summary>
    /// Finish Review: what was applied or done is replaced by what the database now has, so the
    /// baseline is the truth rather than the agent's files. The handled code and definition files are
    /// put back as synced and the project is synced again (incremental: what was saved is re-read;
    /// sync leaves the still-pending files alone), then everything but the pending files is committed.
    /// A handled file the database shows no change for (applied, but App Designer closed without
    /// saving) gets the agent's version back and is pending again, so no work is lost.
    /// Notes and other files that aren't definitions are kept as the agent left them.
    /// </summary>
    public static class ReviewFinisher
    {
        public sealed class Outcome
        {
            public int Saved { get; set; }
            public List<string> SavedDifferently { get; } = new();
            public List<string> NotSaved { get; } = new();
            public int Kept { get; set; }
            public SyncReport? Sync { get; set; }
            public bool Cancelled { get; set; }

            public string Summary()
            {
                if (Cancelled) return "Cancelled: the handled files were put back as the agent left them; nothing was committed.";
                var sb = new StringBuilder();
                sb.AppendLine($"Read back from the database: {Saved} file(s).");
                if (SavedDifferently.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("Saved with differences from the agent's version (the saved version is kept):");
                    foreach (var p in SavedDifferently) sb.AppendLine($"  {p}");
                }
                if (NotSaved.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("No change in the database, so these are pending again with the agent's version " +
                                  "(not saved in App Designer, or not in the project so sync doesn't read them):");
                    foreach (var p in NotSaved) sb.AppendLine($"  {p}");
                }
                if (Kept > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine($"Kept as the agent wrote them (notes and other files): {Kept}.");
                }
                if (Sync != null && (Sync.Errors.Count > 0 || Sync.Missing.Count > 0))
                {
                    sb.AppendLine();
                    sb.AppendLine($"The sync reported problems: see {SyncPaths.LastSyncReportFile}.");
                }
                return sb.ToString().TrimEnd();
            }
        }

        /// <summary>Runs off the UI thread (inside the progress dialog).</summary>
        public static Outcome Finish(CodeAssistSession session, IReadOnlyList<ReviewItem> items,
            IProgress<SyncProgress>? progress, CancellationToken cancellationToken)
        {
            var outcome = new Outcome();
            var target = SyncTarget.Resolve(session.AppDesigner, out string? problem)
                         ?? throw new InvalidOperationException(problem ?? "No sync folder is set.");
            if (!string.Equals(Path.GetFullPath(target.Root), Path.GetFullPath(session.Root), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"App Designer has a different project open now ({target.State.Name}). Open {session.ProjectName} to finish its review.");

            var repository = session.Repository;
            var resync = items.Where(i => i.IsHandled && i.Category != ReviewCategory.Other).ToList();
            var keep = items.Where(i => i.IsHandled && i.Category == ReviewCategory.Other).ToList();
            var pending = items.Where(i => !i.IsHandled).Select(i => i.Path).ToList();

            // The agent's versions, to give back what the database doesn't have.
            var agentVersions = resync.ToDictionary(i => i.Path, i => ReadBytes(session.Root, i.Path), StringComparer.OrdinalIgnoreCase);

            progress?.Report(new SyncProgress("Putting handled files back as synced", 0, resync.Count, ""));
            foreach (var item in resync) repository.Revert(item.Path);

            SyncReport sync;
            try
            {
                sync = new ProjectSyncEngine().Sync(target.State, target.DataManager, target.Context, progress, cancellationToken);
            }
            catch
            {
                foreach (var (path, bytes) in agentVersions) WriteBytes(session.Root, path, bytes);
                throw;
            }
            outcome.Sync = sync;
            if (sync.Cancelled)
            {
                foreach (var (path, bytes) in agentVersions) WriteBytes(session.Root, path, bytes);
                outcome.Cancelled = true;
                return outcome;
            }

            var state = ReviewState.Load(session.Root);
            foreach (var item in resync)
            {
                byte[]? now = ReadBytes(session.Root, item.Path);
                byte[]? baseline = repository.BaselineContent(item.Path);
                byte[]? agent = agentVersions[item.Path];
                if (SameBytes(now, baseline))
                {
                    WriteBytes(session.Root, item.Path, agent);
                    state.Mark(session.Root, item.Path, ReviewStatus.Pending);
                    outcome.NotSaved.Add(item.Path);
                    pending.Add(item.Path);
                    continue;
                }
                outcome.Saved++;
                if (now == null || agent == null || !SameText(now, agent)) outcome.SavedDifferently.Add(item.Path);
            }
            outcome.Kept = keep.Count;

            progress?.Report(new SyncProgress("Recording the new baseline", 0, 0, "git commit in the session folder"));
            repository.CommitAllExcept(pending, $"Review finished: {outcome.Saved} read back from the database, {keep.Count} kept, " +
                                                $"{outcome.NotSaved.Count} not saved ({DateTime.Now:yyyy-MM-dd HH:mm})");
            state.Prune(repository.Changes().Select(c => c.Path));
            state.Save(session.Root);
            Debug.Log($"CodeAssist: review finished for {session.ProjectName}: {outcome.Saved} saved " +
                      $"({outcome.SavedDifferently.Count} different), {outcome.NotSaved.Count} not saved, {keep.Count} kept; sync {sync.Mode}");
            return outcome;
        }

        private static byte[]? ReadBytes(string root, string path)
        {
            string full = SyncPaths.Absolute(root, path);
            return File.Exists(full) ? File.ReadAllBytes(full) : null;
        }

        private static void WriteBytes(string root, string path, byte[]? bytes)
        {
            string full = SyncPaths.Absolute(root, path);
            if (bytes == null)
            {
                if (File.Exists(full)) File.Delete(full);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
        }

        private static bool SameBytes(byte[]? a, byte[]? b) =>
            a == null ? b == null : b != null && a.AsSpan().SequenceEqual(b);

        /// <summary>Line endings and trailing whitespace don't count.</summary>
        private static bool SameText(byte[] a, byte[] b) => Canonical(a) == Canonical(b);

        private static string Canonical(byte[] bytes) =>
            string.Join("\n", ReviewPlanner.Decode(bytes).Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd())).TrimEnd();
    }
}
