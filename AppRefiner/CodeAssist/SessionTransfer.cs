using AppRefiner.ProjectSync;
using System.IO.Compression;
using System.Text.Json;
using Git = LibGit2Sharp;

namespace AppRefiner.CodeAssist
{
    /// <summary>What an exported zip was made from, kept in it as <see cref="SessionTransfer.MarkerFile"/>.</summary>
    public sealed class ExportMarker
    {
        public int Format { get; set; } = 1;
        public string Project { get; set; } = string.Empty;
        public string Database { get; set; } = string.Empty;
        public string Oprid { get; set; } = string.Empty;
        /// <summary>The baseline commit in the sync folder the zip was made from.</summary>
        public string Baseline { get; set; } = string.Empty;
        public DateTime ExportedUtc { get; set; }
    }

    /// <summary>One file the agent changed in an imported zip, and what importing does with it.</summary>
    public sealed record ImportedFile(string Path, FileChange Change, string? Conflict);

    /// <summary>What importing a zip would do; <see cref="SessionTransfer.Apply"/> does it.</summary>
    public sealed class ImportPlan
    {
        public required string ZipPath { get; init; }
        public required ExportMarker Marker { get; init; }
        /// <summary>Where the sync folder sits inside the zip ("" or "PROJECT/"), with a trailing slash.</summary>
        public required string Prefix { get; init; }
        /// <summary>Changes the agent made, conflicts included (those aren't imported).</summary>
        public List<ImportedFile> Files { get; } = new();
        /// <summary>Agent changes the folder already has (imported before): their paths.</summary>
        public List<string> AlreadyThereFiles { get; } = new();
        /// <summary>
        /// Of <see cref="AlreadyThereFiles"/>, those still a change (they differ from the folder's current baseline). One that
        /// was applied and saved identically since is in the baseline now: nothing is left to apply.
        /// </summary>
        public List<string> AlreadyTherePending { get; } = new();
        /// <summary>How many agent changes the folder already has.</summary>
        public int AlreadyThere => AlreadyThereFiles.Count;
        /// <summary>True when the folder's baseline moved on since the export (a newer sync).</summary>
        public bool BaselineMoved { get; set; }

        public IEnumerable<ImportedFile> ToImport => Files.Where(f => f.Conflict == null);
        public IEnumerable<ImportedFile> Conflicts => Files.Where(f => f.Conflict != null);
    }

    /// <summary>
    /// Moves a code assist session to a coding agent on another machine and back. Export zips the
    /// sync folder as synced, git repository included (the folder's own repository stays the record
    /// of the baseline), with a marker naming the baseline commit. Import takes the
    /// agent's changes relative to that commit and puts them into the folder as plain changes, which
    /// review then picks up as usual; anything in the returned zip's .git or .apprefiner is ignored.
    /// </summary>
    public static class SessionTransfer
    {
        public const string MarkerFile = SyncPaths.MetaDir + "/export.json";

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        /// <summary>
        /// Paths export leaves out of the zip (relative, forward slashes): review's own state, and git's
        /// lock files. The repository itself goes in, so the other machine sees a git folder whose commit
        /// is the baseline (and the agent can diff its own work against it).
        /// </summary>
        private static bool SkipOnExport(string path) =>
            (path.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) ||
            path.Equals(ReviewState.FileName, StringComparison.OrdinalIgnoreCase);

        private static readonly HashSet<string> JunkFiles = new(StringComparer.OrdinalIgnoreCase) { "Thumbs.db", "desktop.ini", ".DS_Store" };

        /// <summary>
        /// Paths import never takes from a zip: anything at the top level starting with a dot other than
        /// .docs/ and .refs/ (git, AppRefiner's bookkeeping, which sync rewrites and the agent is told not
        /// to edit, the .gitignore AppRefiner maintains, and tool folders such as .claude/ or .vscode/ the
        /// other machine adds) and files Windows or macOS drop into folders.
        /// </summary>
        private static bool SkipOnImport(string path) =>
            (path.StartsWith('.') &&
             !path.StartsWith(SyncPaths.NotesDir + "/", StringComparison.OrdinalIgnoreCase) &&
             !path.StartsWith(SyncPaths.ReferencesDir + "/", StringComparison.OrdinalIgnoreCase)) ||
            JunkFiles.Contains(path[(path.LastIndexOf('/') + 1)..]);

        /// <summary>
        /// Zips the folder next to it as &lt;project&gt;_&lt;DB&gt;_&lt;time&gt;.zip; returns the zip's path.
        /// The folder must have a baseline commit (and nothing changed since, which the caller checks).
        /// </summary>
        public static string Export(string root, ExportMarker marker, IProgress<SyncProgress>? progress = null)
        {
            var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Select(full => (Full: full, Relative: Path.GetRelativePath(root, full).Replace('\\', '/')))
                .Where(f => !SkipOnExport(f.Relative))
                .ToList();

            string name = $"{SyncPaths.Segment(marker.Project)}_{SyncPaths.Segment(marker.Database)}_{DateTime.Now:yyyyMMdd-HHmmss}.zip";
            string zipPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar))!, name);
            string temp = zipPath + ".partial";
            try
            {
                using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
                {
                    for (int i = 0; i < files.Count; i++)
                    {
                        progress?.Report(new SyncProgress("Writing the zip", i, files.Count, files[i].Relative));
                        zip.CreateEntryFromFile(files[i].Full, files[i].Relative, CompressionLevel.Optimal);
                    }
                    var entry = zip.CreateEntry(MarkerFile);
                    using var stream = entry.Open();
                    JsonSerializer.Serialize(stream, marker, JsonOptions);
                }
                File.Move(temp, zipPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            Debug.Log($"CodeAssist: exported {files.Count} files from {root} to {zipPath} (baseline {marker.Baseline})");
            return zipPath;
        }

        /// <summary>
        /// Reads a returned zip and works out what importing it would do. Throws
        /// <see cref="InvalidDataException"/> with a message for the user when the zip can't be imported here.
        /// </summary>
        public static ImportPlan Plan(string root, string zipPath, string project, string database, string oprid)
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var entries = zip.Entries
                .Where(e => !e.FullName.EndsWith("/") && !e.FullName.EndsWith("\\"))
                .Select(e => (Entry: e, Name: e.FullName.Replace('\\', '/')))
                .ToList();

            // The marker says where the folder is in the zip: zipping the folder itself adds its name in front.
            var markers = entries.Where(e => e.Name.Equals(MarkerFile, StringComparison.OrdinalIgnoreCase) ||
                                             e.Name.EndsWith("/" + MarkerFile, StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.Name.Length).ToList();
            if (markers.Count == 0)
                throw new InvalidDataException(
                    $"This zip has no {MarkerFile}, so it isn't one AppRefiner exported (or the hidden {SyncPaths.MetaDir} " +
                    "folder was left out when it was zipped again). Zip the whole folder, including the folders starting with a dot.");
            var markerEntry = markers[0];
            string prefix = markerEntry.Name[..^MarkerFile.Length];

            ExportMarker marker;
            using (var stream = markerEntry.Entry.Open())
                marker = JsonSerializer.Deserialize<ExportMarker>(stream, JsonOptions) ?? throw new InvalidDataException($"{MarkerFile} is empty.");

            if (!marker.Project.Equals(project, StringComparison.OrdinalIgnoreCase) ||
                !marker.Database.Equals(database, StringComparison.OrdinalIgnoreCase) ||
                !marker.Oprid.Equals(oprid, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"This zip was exported from project {marker.Project} in {marker.Database} as {marker.Oprid}, " +
                    $"but App Designer has {project} open in {database} as {oprid}. Open that project there, then import again.");

            if (!Git.Repository.IsValid(root))
                throw new InvalidDataException($"There's no code assist session in {root} to import into. Was the zip exported on another machine?");
            using var repo = new Git.Repository(root);
            Git.Commit? exported;
            try { exported = marker.Baseline.Length == 0 ? null : repo.Lookup(marker.Baseline) as Git.Commit; }
            catch (Exception ex) when (ex is ArgumentException or Git.LibGit2SharpException) { exported = null; }
            if (exported == null)
                throw new InvalidDataException(
                    $"The baseline this zip was exported from ({Short(marker.Baseline)}) isn't in {root}, so it wasn't exported " +
                    "from this folder (or the folder was recreated since). Nothing can be compared against.");
            var current = repo.Head.Tip;

            var plan = new ImportPlan
            {
                ZipPath = zipPath,
                Marker = marker,
                Prefix = prefix,
                BaselineMoved = current?.Sha != exported.Sha,
            };

            var inZip = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var (entry, name) in entries)
            {
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                string relative = name[prefix.Length..];
                if (relative.Length == 0 || SkipOnImport(relative)) continue;
                if (!IsSafe(relative)) throw new InvalidDataException($"The zip has a path that leaves the folder: {name}");
                inZip[relative] = entry;
            }

            var exportedFiles = TreeFiles(exported.Tree).Where(p => !SkipOnImport(p)).ToList();
            var paths = new SortedSet<string>(inZip.Keys, StringComparer.OrdinalIgnoreCase);
            paths.UnionWith(exportedFiles);

            foreach (string path in paths)
            {
                byte[]? before = Blob(exported, path);
                byte[]? after = inZip.TryGetValue(path, out var entry) ? Read(entry) : null;
                if (SameBytes(before, after)) continue; // the agent didn't touch it

                string full = SyncPaths.Absolute(root, path);
                byte[]? here = File.Exists(full) ? File.ReadAllBytes(full) : null;
                if (SameBytes(here, after))
                {
                    plan.AlreadyThereFiles.Add(path);
                    if (!SameBytes(here, current == null ? null : Blob(current, path))) plan.AlreadyTherePending.Add(path);
                    continue;
                }

                var change = before == null ? FileChange.Added : after == null ? FileChange.Deleted : FileChange.Modified;
                string? conflict = null;
                if (!SameBytes(here, before))
                {
                    // Something else changed the file since the export: a newer sync (the database changed), or
                    // a change still in the folder. Taking the agent's version would silently undo that.
                    conflict = current != null && !SameBytes(Blob(current, path), before)
                        ? "changed in the database since the export (a newer sync has it)"
                        : "changed in the folder since the export (an unreviewed change)";
                }
                plan.Files.Add(new ImportedFile(path, change, conflict));
            }
            return plan;
        }

        /// <summary>Writes (or deletes) the files the plan imports; conflicts are left alone.</summary>
        public static int Apply(string root, ImportPlan plan)
        {
            using var zip = ZipFile.OpenRead(plan.ZipPath);
            var byName = zip.Entries
                .GroupBy(e => e.FullName.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            int count = 0;
            foreach (var file in plan.ToImport)
            {
                string full = SyncPaths.Absolute(root, file.Path);
                if (file.Change == FileChange.Deleted)
                {
                    if (File.Exists(full)) File.Delete(full);
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    File.WriteAllBytes(full, Read(byName[plan.Prefix + file.Path]));
                }
                count++;
            }
            Debug.Log($"CodeAssist: imported {count} change(s) from {plan.ZipPath} into {root} " +
                      $"({plan.Conflicts.Count()} conflicts, {plan.AlreadyThere} already there)");
            return count;
        }

        public static string Short(string sha) => sha.Length > 8 ? sha[..8] : sha;

        private static bool IsSafe(string relative) =>
            !Path.IsPathRooted(relative) && !relative.Contains(':') &&
            !relative.Split('/').Any(part => part == ".." || part == ".");

        private static IEnumerable<string> TreeFiles(Git.Tree tree, string prefix = "")
        {
            foreach (var entry in tree)
            {
                string path = prefix + entry.Name;
                if (entry.TargetType == Git.TreeEntryTargetType.Tree)
                {
                    foreach (var child in TreeFiles((Git.Tree)entry.Target, path + "/")) yield return child;
                }
                else if (entry.TargetType == Git.TreeEntryTargetType.Blob)
                {
                    yield return path;
                }
            }
        }

        private static byte[]? Blob(Git.Commit commit, string path)
        {
            if (commit[path]?.Target is not Git.Blob blob) return null;
            using var stream = blob.GetContentStream();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return memory.ToArray();
        }

        private static byte[] Read(ZipArchiveEntry entry)
        {
            using var stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return memory.ToArray();
        }

        private static bool SameBytes(byte[]? a, byte[]? b) =>
            a == null ? b == null : b != null && a.AsSpan().SequenceEqual(b);
    }
}
