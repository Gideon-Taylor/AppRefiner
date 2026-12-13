using AppRefiner.LiveProject;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;

namespace AppRefiner.CodeAssist
{
    /// <summary>How Mark Done settles a change.</summary>
    public enum ResolveMode
    {
        /// <summary>Read back from the database: the file becomes what was saved.</summary>
        ReadBack,
        /// <summary>Nothing to read back (a note, a definition sync doesn't own): the agent's file becomes the baseline as it is.</summary>
        Accept,
    }

    public sealed record ResolveResult(bool Resolved, string Message);

    /// <summary>
    /// Mark Done in review: settles one change at the moment the developer says it's handled, so
    /// review needs no finishing step. Code and definitions are read back from the database (what
    /// was saved, fixes included) and that becomes the baseline; if the database shows no change yet,
    /// nothing moves and the change stays pending. Notes, and files AppRefiner can't map to a
    /// definition, are accepted as the agent wrote them. Applied code needs none of this: saving it
    /// in App Designer reads it back (<see cref="SaveResync"/>).
    /// </summary>
    public static class ReviewResolver
    {
        public static ResolveMode ModeOf(CodeAssistSession session, ReviewItem item)
        {
            if (item.IsReference) return ResolveMode.Accept;
            if (Managed.ManagedDefinitions.For(item.Path) != null) return ResolveMode.ReadBack;
            if (item.Category == ReviewCategory.Code && item.Target != null) return ResolveMode.ReadBack;
            // A definition file, or code AppRefiner can't open (an App Engine statement App Designer doesn't have yet) that sync wrote.
            if (item.Category != ReviewCategory.Other && OwningDefinition(session.Root, item.Path) != null) return ResolveMode.ReadBack;
            return ResolveMode.Accept;
        }

        /// <summary>Runs off the UI thread.</summary>
        public static async Task<ResolveResult> MarkDoneAsync(CodeAssistSession session, ReviewItem item)
        {
            await session.ResyncLock.WaitAsync().ConfigureAwait(false);
            try
            {
                return ModeOf(session, item) == ResolveMode.Accept ? Accept(session, item) : ReadBack(session, item);
            }
            finally
            {
                session.ResyncLock.Release();
            }
        }

        /// <summary>
        /// Mark Done on several changes: the ones kept as the agent wrote them in one commit, the rest read
        /// back one at a time. Runs off the UI thread; <paramref name="progress"/> gets (done, total, path).
        /// </summary>
        public static async Task<List<(ReviewItem Item, ResolveResult Result)>> MarkDoneManyAsync(CodeAssistSession session,
            IReadOnlyList<ReviewItem> items, IProgress<(int Done, int Total, string Path)>? progress = null)
        {
            var results = new List<(ReviewItem, ResolveResult)>();
            var accept = items.Where(i => ModeOf(session, i) == ResolveMode.Accept).ToList();
            var readBack = items.Where(i => ModeOf(session, i) == ResolveMode.ReadBack).ToList();

            await session.ResyncLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (accept.Count > 0)
                {
                    progress?.Report((0, items.Count, $"{accept.Count} kept as written"));
                    SessionHistory.CommitSettled(session, accept.Select(i => i.Path).ToList(), _ => TicketOutcome.Accepted,
                        $"Accepted in review as the agent wrote them: {accept.Count} file(s) ({DateTime.Now:yyyy-MM-dd HH:mm})");
                    PruneMarks(session);
                    foreach (var item in accept)
                    {
                        session.Tickets.Settle(item.Path, TicketOutcome.Accepted, "marked done in review, kept as you wrote it");
                        results.Add((item, new ResolveResult(true, $"Done: {item.Path} kept as the agent wrote it.")));
                    }
                    Debug.Log($"CodeAssist: review accepted {accept.Count} file(s) as the agent wrote them");
                }
                for (int i = 0; i < readBack.Count; i++)
                {
                    var item = readBack[i];
                    progress?.Report((accept.Count + i, items.Count, item.Path));
                    ResolveResult result;
                    try { result = ReadBack(session, item); }
                    catch (Exception ex)
                    {
                        Debug.Log($"CodeAssist: marking {item.Path} done failed: {ex}");
                        result = new ResolveResult(false, $"Couldn't mark {item.Path} done: {ex.Message}");
                    }
                    results.Add((item, result));
                }
            }
            finally
            {
                session.ResyncLock.Release();
            }
            return results;
        }

        private static ResolveResult Accept(CodeAssistSession session, ReviewItem item)
        {
            SessionHistory.CommitSettled(session, new[] { item.Path }, _ => TicketOutcome.Accepted, $"Accepted in review as the agent wrote it: {item.Path} ({DateTime.Now:yyyy-MM-dd HH:mm})");
            PruneMarks(session);
            session.Tickets.Settle(item.Path, TicketOutcome.Accepted, "marked done in review, kept as you wrote it");
            Debug.Log($"CodeAssist: review accepted {item.Path} as the agent wrote it");
            return new ResolveResult(true, $"Done: {item.Path} kept as the agent wrote it.");
        }

        private static ResolveResult ReadBack(CodeAssistSession session, ReviewItem item)
        {
            var dataManager = session.AppDesigner.DataManager;
            if (dataManager?.IsConnected != true)
                return new ResolveResult(false, "No database connection, so AppRefiner can't read it back. Connect, then mark it done again.");

            if (item.Program != null) return ReadBackProgram(session, item, dataManager);

            // A view or App Engine SQL or style sheet, or a definition file (SQL objects and HTML included): read the definition back.
            if (DefinitionOf(session, item) is not { } definition)
                return new ResolveResult(false, $"AppRefiner can't tell which definition {item.Path} belongs to.");
            return ReadBackDefinition(session, item, dataManager, definition.Item, definition.Display);
        }

        /// <summary>The definition a (non-program) item's file belongs to, and its display name; null when AppRefiner can't tell.</summary>
        private static (LiveProjectItem Item, string Display)? DefinitionOf(CodeAssistSession session, ReviewItem item)
        {
            var owner = OwningDefinition(session.Root, item.Path);
            if (owner != null)
            {
                var liveItem = new LiveProjectItem
                {
                    ObjectType = owner.ObjectType,
                    ObjectTypeName = owner.TypeName,
                    Keys = owner.Keys.Select(k => new LiveProjectKey(k.ClassId, k.Value)).ToList(),
                };
                return (liveItem, item.TextDefinition?.Display ?? owner.Identity);
            }
            // One the agent created: not synced before, so build its item from the path.
            if (item.TextDefinition != null) return (item.TextDefinition.ToItem(), item.TextDefinition.Display);
            // A definition the agent created (record.yaml...): not synced before.
            if (Managed.ManagedDefinitions.For(item.Path)?.ItemFor(item.Path) is { } managed) return (managed, item.Managed?.Display ?? item.Path);
            return null;
        }

        /// <summary>
        /// After an Apply whose self-committing save went through but a later step failed (<see cref="Managed.ManagedApplyResult.SelfCommitted"/>):
        /// re-reads the item's definition from the database (the sync export) and makes that its baseline, keeping the agent's
        /// version, so the item is re-planned against the definition as it now is. Runs off the UI thread.
        /// </summary>
        public static async Task<ResolveResult> RebaselineAsync(CodeAssistSession session, ReviewItem item)
        {
            await session.ResyncLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var dataManager = session.AppDesigner.DataManager;
                if (dataManager?.IsConnected != true)
                    return new ResolveResult(false, $"No database connection, so AppRefiner couldn't re-read {item.Path}: get it again (get_definition) before applying again.");
                if (item.Program != null || DefinitionOf(session, item) is not { } definition)
                    return new ResolveResult(false, $"AppRefiner can't tell which definition {item.Path} belongs to: get it again (get_definition) before applying again.");
                var files = new ProjectSyncEngine().ExportDefinition(definition.Item, dataManager);
                if (files == null) return new ResolveResult(false, $"AppRefiner can't read {definition.Display} back (no sync for its type).");
                return Rebaseline(session, item, definition.Item, files);
            }
            finally
            {
                session.ResyncLock.Release();
            }
        }

        /// <summary>
        /// Makes <paramref name="files"/> (the definition as the database has it, exported the way sync writes it) the baseline of
        /// the definition's files, through the session repository and the sync manifest like any read-back: the agent's pending
        /// files stay on disk as they are (now changes against the fresh baseline), files the agent didn't change are written
        /// as the database has them. No files (the definition is gone) takes the item's file out of the baseline. When the new
        /// baseline is the agent's file (both absent, or equal) the save did everything: the item is settled (ticket included)
        /// and leaves review. The caller holds <c>session.ResyncLock</c>.
        /// </summary>
        public static ResolveResult Rebaseline(CodeAssistSession session, ReviewItem item, LiveProjectItem liveItem, IReadOnlyList<SyncFile> files)
        {
            var repository = session.Repository;
            var pending = new HashSet<string>(repository.Changes().Select(c => c.Path), StringComparer.OrdinalIgnoreCase) { item.Path };
            var baselines = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
            if (files.Count > 0)
            {
                var manifest = SyncManifest.Load(session.Root, out _);
                string identity = SyncedDefinition.IdentityOf(liveItem.ObjectType, liveItem.Keys);
                var previous = manifest?.Definitions.FirstOrDefault(d => d.Identity == identity)?.Files.Select(f => f.Path).ToList() ?? new List<string>();
                var keepLocal = new HashSet<string>(files.Select(f => f.RelativePath).Where(pending.Contains), StringComparer.OrdinalIgnoreCase);
                ProjectSyncEngine.RecordDefinition(session.Root, liveItem, files, keepLocal);
                foreach (var file in files) baselines[file.RelativePath] = file.ToBytes();
                // Files the definition no longer has: RecordDefinition removed them from disk, so they leave the baseline too.
                foreach (var stale in previous.Where(p => !baselines.ContainsKey(p))) baselines[stale] = null;
            }
            if (!baselines.ContainsKey(item.Path)) baselines[item.Path] = null; // the database has no such file (now)
            string? before = repository.BaselineId;
            bool moved = repository.CommitContent(baselines,
                $"Re-read after a save that committed before the Apply failed: {item.Path} ({DateTime.Now:yyyy-MM-dd HH:mm})");
            Debug.Log($"CodeAssist: re-baselined {item.Path} from the database ({files.Count} file(s); baseline {(moved ? "moved" : "unchanged")})");

            // The save did everything (a check after it failed): the agent's file is the new baseline, so the item leaves review.
            // Settle it like Mark Done would, rather than let it vanish with its ticket open.
            string full = SyncPaths.Absolute(session.Root, item.Path);
            byte[]? disk;
            bool busy = false;
            // The agent is writing it again: don't settle now (the baseline already moved); review plans it again.
            try { disk = AgentFiles.ReadBytesWaiting(full, AgentFiles.SaveReadWait); }
            catch (AgentFileBusyException) { disk = null; busy = true; }
            byte[]? now = baselines[item.Path];
            if (!busy && (disk == null ? now == null : now != null && disk.AsSpan().SequenceEqual(now)))
            {
                PruneMarks(session);
                // Before the ticket is settled: the history takes the open ticket. Ends the item's hold and counts too.
                SessionHistory.Settled(session, item.Path, before, TicketOutcome.Accepted);
                session.Tickets.Settle(item.Path, TicketOutcome.Accepted, "saved; a check after the save failed, the read-back matches your version");
                return new ResolveResult(true, disk == null
                    ? $"Read {item.Path} back: it's deleted in the database too, so there's nothing left to apply."
                    : $"Read {item.Path} back: the database has the agent's version in full, so there's nothing left to apply.");
            }
            return new ResolveResult(true, moved
                ? $"Re-read {item.Path} from the database as its new baseline (the agent's version is kept): applying again only does what's still missing."
                : $"{item.Path}'s baseline already matches the database (the agent's version is kept).");
        }

        /// <summary>
        /// What the database has now for the item's file, exported the way sync writes it: Known is false
        /// when AppRefiner can't tell (a note, an unknown definition); Content is null when the database
        /// has no such file (a program or definition that doesn't exist yet). Throws on query failures.
        /// </summary>
        public static (bool Known, byte[]? Content) DatabaseFile(CodeAssistSession session, ReviewItem item, Database.IDataManager dataManager)
        {
            IReadOnlyList<SyncFile>? files;
            if (item.Program != null)
            {
                var programItem = new ProgramPaths(session.Root).ItemFor(item.Path);
                files = programItem != null
                    ? new ProjectSyncEngine().ExportDefinition(programItem, dataManager) ?? Array.Empty<SyncFile>()
                    : PeopleCodeSyncHandler.ExportProgram(item.Program.Pairs.Select(p => Tuple.Create((int)p.Id, p.Value)).ToList(), dataManager);
            }
            else
            {
                var owner = OwningDefinition(session.Root, item.Path);
                LiveProjectItem? liveItem = owner != null
                    ? new LiveProjectItem
                    {
                        ObjectType = owner.ObjectType,
                        ObjectTypeName = owner.TypeName,
                        Keys = owner.Keys.Select(k => new LiveProjectKey(k.ClassId, k.Value)).ToList(),
                    }
                    : item.TextDefinition?.ToItem() ?? Managed.ManagedDefinitions.For(item.Path)?.ItemFor(item.Path);
                if (liveItem == null) return (false, null);
                files = new ProjectSyncEngine().ExportDefinition(liveItem, dataManager);
                if (files == null) return (false, null);
            }
            var file = files.FirstOrDefault(f => string.Equals(f.RelativePath, item.Path, StringComparison.OrdinalIgnoreCase));
            return (true, file?.ToBytes());
        }

        private static ResolveResult ReadBackProgram(CodeAssistSession session, ReviewItem item, Database.IDataManager dataManager)
        {
            var program = item.Program!;
            var liveItem = new ProgramPaths(session.Root).ItemFor(item.Path);
            var files = liveItem != null
                ? new ProjectSyncEngine().ExportDefinition(liveItem, dataManager) ?? Array.Empty<SyncFile>()
                : PeopleCodeSyncHandler.ExportProgram(program.Pairs.Select(p => Tuple.Create((int)p.Id, p.Value)).ToList(), dataManager);
            var file = files.FirstOrDefault(f => string.Equals(f.RelativePath, item.Path, StringComparison.OrdinalIgnoreCase));
            byte[]? baseline = session.Repository.BaselineContent(item.Path);

            if (file == null)
            {
                // The database has no program here: the agent's delete was done, or a new program wasn't saved yet.
                if (item.File.Change != FileChange.Deleted)
                    return NotSaved(program.Display, "the database has no program there yet");
                return Settle(session, new[] { new ResyncedFile(item.Path, ResyncKind.AgentVersionSaved) },
                    $"Done: {program.Display} is deleted in the database too.");
            }

            byte[] database = file.ToBytes();
            // An applied change saved as the baseline was undone in the editor before saving: that's the decision.
            if (baseline != null && database.AsSpan().SequenceEqual(baseline) &&
                !ReviewState.Load(session.Root).AppliedAndSavedSince(session.Root, item.Path, dataManager))
                return NotSaved(program.Display, item.File.Change == FileChange.Deleted ? "it's still in the database" : "the database has no change for it");

            var classified = SaveResync.ClassifyFile(session.Root, item.Path, baseline, database);
            if (liveItem != null)
                ProjectSyncEngine.RecordDefinition(session.Root, liveItem, files);
            else
            {
                string full = SyncPaths.Absolute(session.Root, item.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, database);
            }
            return Settle(session, new[] { classified }, Described(program.Display, classified));
        }

        private static ResolveResult ReadBackDefinition(CodeAssistSession session, ReviewItem item, Database.IDataManager dataManager,
            LiveProjectItem liveItem, string display)
        {
            var files = new ProjectSyncEngine().ExportDefinition(liveItem, dataManager);
            if (files == null) return new ResolveResult(false, $"AppRefiner can't read {display} back (no sync for its type).");
            if (files.Count == 0)
            {
                // Gone from the database: settles an agent delete; anything else waits.
                if (item.File.Change != FileChange.Deleted) return NotSaved(display, "the database doesn't have it");
                return Settle(session, new[] { new ResyncedFile(item.Path, ResyncKind.AgentVersionSaved) }, $"Done: {display} is deleted in the database too.");
            }

            var repository = session.Repository;
            var changed = new List<ResyncedFile>();
            var keepLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                byte[] database = file.ToBytes();
                byte[]? baseline = repository.BaselineContent(file.RelativePath);
                // An applied change saved as the baseline was undone in the editor before saving: that's the decision.
                bool appliedHere = string.Equals(file.RelativePath, item.Path, StringComparison.OrdinalIgnoreCase) &&
                                   ReviewState.Load(session.Root).AppliedAndSavedSince(session.Root, item.Path, dataManager);
                if (baseline != null && database.AsSpan().SequenceEqual(baseline) && !appliedHere)
                {
                    keepLocal.Add(file.RelativePath); // not changed in the database: a pending edit there stays
                    continue;
                }
                changed.Add(SaveResync.ClassifyFile(session.Root, file.RelativePath, baseline, database));
            }
            var mine = changed.FirstOrDefault(c => string.Equals(c.Path, item.Path, StringComparison.OrdinalIgnoreCase));
            if (mine == null && DeletedFileGone(item.File.Change, files.Select(f => f.RelativePath), item.Path))
            {
                // The definition is still there but no longer has this file (a SQL object's removed variant): the delete is done.
                ProjectSyncEngine.RecordDefinition(session.Root, liveItem, files, keepLocal);
                changed.Add(new ResyncedFile(item.Path, ResyncKind.AgentVersionSaved));
                return Settle(session, changed, $"Done: {item.Path} is deleted in the database too ({display} itself is still there)." +
                    (changed.Count > 1 ? $" ({changed.Count - 1} other file(s) of it read back too)" : ""));
            }
            if (mine == null)
            {
                // Other files of the definition may have changed; read those back anyway, but this one waits.
                if (changed.Count > 0)
                {
                    ProjectSyncEngine.RecordDefinition(session.Root, liveItem, files, keepLocal);
                    SaveResync.Commit(session, changed.Select(c => c.Path).ToList(), Result(changed));
                }
                return NotSaved(display, "the database has no change in this file");
            }
            ProjectSyncEngine.RecordDefinition(session.Root, liveItem, files, keepLocal);
            return Settle(session, changed, Described(display, mine) +
                (changed.Count > 1 ? $" ({changed.Count - 1} other file(s) of it read back too)" : ""));
        }

        /// <summary>
        /// An agent-deleted file of a definition that still exists (exports some files) but no longer exports this one: the
        /// delete is done in the database too. Only for SQL objects (a removed variant): another kind's export can leave a file
        /// out for other reasons, and its unapplied delete mustn't settle. False for an edit, or when the definition exports
        /// nothing (handled as gone).
        /// </summary>
        public static bool DeletedFileGone(FileChange change, IEnumerable<string> exportedPaths, string path)
        {
            if (change != FileChange.Deleted || Managed.ManagedDefinitions.For(path) is not Managed.SqlObjectChanges) return false;
            var paths = exportedPaths.ToList();
            return paths.Count > 0 && !paths.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        }

        private static ResolveResult Settle(CodeAssistSession session, IReadOnlyList<ResyncedFile> files, string message)
        {
            SaveResync.Commit(session, files.Select(f => f.Path).ToList(), Result(files));
            return new ResolveResult(true, message);
        }

        private static ResyncResult Result(IEnumerable<ResyncedFile> files)
        {
            var result = new ResyncResult();
            result.Files.AddRange(files);
            return result;
        }

        private static ResolveResult NotSaved(string display, string why) =>
            new(false, $"Not done: {why} ({display}). Save it in App Designer, then mark it done again.");

        private static string Described(string display, ResyncedFile file) => file.Kind switch
        {
            ResyncKind.AgentVersionSaved when SaveResync.FilledInNote(file) is { } filledIn => $"Done: {display} read back, saved as the agent wrote it ({filledIn}).",
            ResyncKind.AgentVersionSaved => $"Done: {display} read back, saved as the agent wrote it.",
            ResyncKind.SavedDifferently => $"Done: {display} read back, saved with differences from the agent's version (the saved one is kept).",
            _ => $"Done: {display} read back from the database.",
        };

        private static SyncedDefinition? OwningDefinition(string root, string path)
        {
            var manifest = SyncManifest.Load(root, out _);
            return manifest?.Definitions.FirstOrDefault(d => d.Files.Any(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)));
        }

        private static void PruneMarks(CodeAssistSession session)
        {
            var state = ReviewState.Load(session.Root);
            int marks = state.Marks.Count;
            state.Prune(session.Repository.Changes().Select(c => c.Path));
            if (state.Marks.Count != marks) state.Save(session.Root);
        }
    }
}
