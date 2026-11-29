using System.Text;

namespace AppRefiner.ProjectSync
{
    public enum SyncFileAction
    {
        Created,
        Updated,
        Unchanged,
        /// <summary>Owned file changed since the last sync; left as is (database version not written).</summary>
        KeptLocalChanges,
        /// <summary>Owned file was deleted since the last sync; not recreated.</summary>
        KeptLocalDelete,
        /// <summary>A file sync didn't write is in the way; left as is.</summary>
        KeptUnownedFile,
        /// <summary>The definition left the project; its file moved under .refs/.</summary>
        MovedToReferences,
        /// <summary>The definition no longer produces this file (e.g. a SQL variant was deleted).</summary>
        RemovedStale,
        /// <summary>Stale file with local changes; left in place and no longer tracked.</summary>
        KeptStaleLocalChanges,
    }

    public sealed record SyncFileResult(SyncFileAction Action, string Path, string? Detail = null);

    public sealed class SyncReport
    {
        public string Root { get; init; } = string.Empty;
        public List<SyncFileResult> Files { get; } = new();
        public string Filter { get; init; } = string.Empty;
        public List<string> Unsupported { get; } = new();
        /// <summary>Skipped by <see cref="SyncFilter"/> (prefix or PeopleTools).</summary>
        public List<string> Filtered { get; } = new();
        public List<string> Missing { get; } = new();
        public List<string> Errors { get; } = new();
        public List<string> Warnings { get; } = new();
        public int DefinitionsSynced { get; set; }

        /// <summary>Definitions not re-read because nothing about them was saved since the last sync.</summary>
        public int DefinitionsUnchanged { get; set; }

        /// <summary>How this sync decided what to read, e.g. "incremental: 3 definitions saved since the last sync".</summary>
        public string Mode { get; set; } = string.Empty;
        public TimeSpan Elapsed { get; set; }

        /// <summary>The user cancelled part way; what's listed is what was done.</summary>
        public bool Cancelled { get; set; }

        public void Add(SyncFileAction action, string path, string? detail = null) =>
            Files.Add(new SyncFileResult(action, path, detail));

        public string ToText()
        {
            var sb = new StringBuilder();
            if (Cancelled) sb.AppendLine("CANCELLED   : stopped part way; the rest wasn't synced");
            sb.AppendLine($"Folder      : {Root}");
            if (Filter.Length > 0) sb.AppendLine($"Filter      : {Filter}");
            if (Mode.Length > 0) sb.AppendLine($"Mode        : {Mode}");
            sb.AppendLine($"Definitions : {DefinitionsSynced} synced, {DefinitionsUnchanged} unchanged, {Filtered.Count} skipped by filter, {Unsupported.Count} unsupported, " +
                          $"{Missing.Count} not found, {Errors.Count} failed   ({Elapsed.TotalSeconds:F1} s)");

            var counts = Files.GroupBy(f => f.Action).OrderBy(g => g.Key)
                .Select(g => $"{g.Key} {g.Count()}");
            sb.AppendLine($"Files       : {string.Join(", ", counts)}");

            Section(sb, "Errors", Errors);
            Section(sb, "Warnings", Warnings);

            // Everything except unchanged files, grouped by what happened.
            foreach (var group in Files.Where(f => f.Action != SyncFileAction.Unchanged).GroupBy(f => f.Action).OrderBy(g => g.Key))
            {
                sb.AppendLine();
                sb.AppendLine($"== {group.Key} ({group.Count()}) ==");
                foreach (var f in group.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
                    sb.AppendLine(f.Detail == null ? $"  {f.Path}" : $"  {f.Path}   ({f.Detail})");
            }

            Section(sb, "Skipped by filter", Filtered);
            Section(sb, "Not found in the database", Missing);
            Section(sb, "Not supported yet", Unsupported);
            return sb.ToString();
        }

        private static void Section(StringBuilder sb, string title, List<string> lines)
        {
            if (lines.Count == 0) return;
            sb.AppendLine();
            sb.AppendLine($"== {title} ({lines.Count}) ==");
            foreach (var line in lines) sb.AppendLine($"  {line}");
        }
    }
}
