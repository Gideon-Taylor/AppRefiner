using AppRefiner.Database;
using AppRefiner.LiveProject;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.References;

namespace AppRefiner.CodeAssist
{
    /// <summary>What re-reading one project definition did (get_definition on a definition that's in the project).</summary>
    public sealed class RefreshedDefinition
    {
        /// <summary>Files now as the database has them (written, or already the same).</summary>
        public List<string> Files { get; } = new();

        /// <summary>Files the agent changed, left as the agent has them (the database has the synced version).</summary>
        public List<string> KeptYourChanges { get; } = new();

        /// <summary>Files the agent changed that were also changed in the database: the agent's version kept, not merged.</summary>
        public List<string> Conflicts { get; } = new();

        public string? Note { get; set; }
    }

    /// <summary>
    /// Re-reads definitions that are in the project into the session folder (not .refs/), the way a save in
    /// App Designer is read back: a file the agent changed is never overwritten. What was written becomes the
    /// baseline; the agent's pending changes stay pending.
    /// </summary>
    public static class ProjectRefresh
    {
        /// <summary>The caller holds the resync lock. Throws on query failures.</summary>
        public static RefreshedDefinition Refresh(CodeAssistSession session, DefinitionReference reference, LiveProjectState? state,
            IDataManager dataManager)
        {
            var result = new RefreshedDefinition();
            var manifest = SyncManifest.Load(session.Root, out string? problem)
                           ?? throw new InvalidOperationException(problem ?? "The session folder has no sync manifest.");
            var items = ReferenceLoader.ProjectItemsFor(reference, manifest, state);
            if (items.Count == 0)
            {
                result.Note = "in the project, but AppRefiner couldn't tell which project item it is: use sync_project";
                return result;
            }

            ReadBack(session, items, dataManager, result, $"get_definition {reference.Label}");
            return result;
        }

        /// <summary>
        /// Re-reads the synced definitions that wrote <paramref name="paths"/> (after an Apply changed them as a side effect:
        /// a new operation is listed by its service). Files the agent changed are kept. Paths no synced definition wrote are skipped.
        /// The caller holds the resync lock. Throws on query failures.
        /// </summary>
        public static RefreshedDefinition RefreshFiles(CodeAssistSession session, IEnumerable<string> paths, IDataManager dataManager, string why)
        {
            var result = new RefreshedDefinition();
            var manifest = SyncManifest.Load(session.Root, out string? problem)
                           ?? throw new InvalidOperationException(problem ?? "The session folder has no sync manifest.");
            var wanted = new HashSet<string>(paths.Select(p => p.Replace('\\', '/')), StringComparer.OrdinalIgnoreCase);
            var items = manifest.Definitions
                .Where(d => d.Files.Any(f => wanted.Contains(f.Path)))
                .Select(d => new LiveProjectItem
                {
                    ObjectType = d.ObjectType,
                    ObjectTypeName = d.TypeName,
                    Keys = d.Keys.Select(x => new LiveProjectKey(x.ClassId, x.Value)).ToList(),
                })
                .ToList();
            // A file the agent made (applied but never synced from the project, e.g. a document whose read-only
            // `messages` a message Apply changed) isn't in the manifest: the managed type names its definition.
            var known = new HashSet<string>(manifest.Definitions.SelectMany(d => d.Files).Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
            foreach (string path in wanted.Where(p => !known.Contains(p)))
                if (Managed.ManagedDefinitions.For(path)?.ItemFor(path) is { } item &&
                    !items.Any(i => i.ObjectType == item.ObjectType && i.Keys.SequenceEqual(item.Keys)))
                    items.Add(item);
            if (items.Count > 0) ReadBack(session, items, dataManager, result, why);
            return result;
        }

        private static void ReadBack(CodeAssistSession session, List<LiveProjectItem> items, IDataManager dataManager, RefreshedDefinition result, string why)
        {
            var repository = session.Repository;
            var pending = new HashSet<string>(repository.Changes().Select(c => c.Path), StringComparer.OrdinalIgnoreCase);
            var engine = new ProjectSyncEngine();
            foreach (var item in items)
            {
                var files = engine.ExportDefinition(item, dataManager);
                if (files == null)
                {
                    result.Note = "AppRefiner can't sync that kind of definition yet";
                    continue;
                }
                if (files.Count == 0)
                {
                    result.Note = "not found in the database (in the project, but not saved yet?)";
                    continue;
                }
                var keepLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in files)
                {
                    if (!pending.Contains(file.RelativePath))
                    {
                        result.Files.Add(file.RelativePath);
                        continue;
                    }
                    keepLocal.Add(file.RelativePath);
                    byte[]? baseline = repository.BaselineContent(file.RelativePath);
                    if (baseline != null && file.ToBytes().AsSpan().SequenceEqual(baseline)) result.KeptYourChanges.Add(file.RelativePath);
                    else result.Conflicts.Add(file.RelativePath);
                }
                ProjectSyncEngine.RecordDefinition(session.Root, item, files, keepLocal);
            }

            // Everything written becomes the baseline; the agent's own changes stay pending.
            repository.CommitAllExcept(pending.ToList(), $"Re-read for the agent ({why}) ({DateTime.Now:yyyy-MM-dd HH:mm})");
        }
    }
}
