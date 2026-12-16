using AppRefiner.ProjectSync;
using System.Text.Json;

namespace AppRefiner.CodeAssist
{
    /// <summary>Where a change is in review.</summary>
    public enum ReviewStatus
    {
        /// <summary>Not handled yet.</summary>
        Pending,
        /// <summary>Put into an App Designer editor (unsaved); saving it there reads it back.</summary>
        Applied,
        /// <summary>From before Mark Done settled changes at once (review had a Finish step): handle it again.</summary>
        Done,
    }

    /// <summary>
    /// Review progress kept in .apprefiner/review-state.json, so applied / done marks survive closing
    /// the review window, ending the session, or a crash. Each mark records the hash of the agent's file
    /// at the time: if the agent changes the file again, the mark no longer applies and it's pending.
    /// A change leaves review once it's settled: read back after a save or by Mark Done (see ReviewResolver), or rejected.
    /// </summary>
    public sealed class ReviewState
    {
        public const string FileName = SyncPaths.MetaDir + "/review-state.json";

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        public Dictionary<string, ReviewMark> Marks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public static ReviewState Load(string root)
        {
            try
            {
                string path = SyncPaths.Absolute(root, FileName);
                if (!File.Exists(path)) return new ReviewState();
                var state = JsonSerializer.Deserialize<ReviewState>(File.ReadAllText(path), JsonOptions) ?? new ReviewState();
                state.Marks = new Dictionary<string, ReviewMark>(state.Marks, StringComparer.OrdinalIgnoreCase);
                return state;
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: couldn't read review state: {ex.Message}");
                return new ReviewState();
            }
        }

        public void Save(string root)
        {
            string path = SyncPaths.Absolute(root, FileName);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
        }

        /// <summary>The file's status: its mark, if the file is still what was marked.</summary>
        public ReviewStatus StatusOf(string root, string relativePath)
        {
            if (!Marks.TryGetValue(relativePath, out var mark)) return ReviewStatus.Pending;
            string hash;
            // The agent is writing it again: it isn't the version that was marked (any more), so it's pending.
            try { hash = HashOf(root, relativePath); }
            catch (AgentFileBusyException) { return ReviewStatus.Pending; }
            return mark.Sha256 == hash ? mark.Status : ReviewStatus.Pending;
        }

        public void Mark(string root, string relativePath, ReviewStatus status)
        {
            if (status == ReviewStatus.Pending) Marks.Remove(relativePath);
            else Marks[relativePath] = new ReviewMark { Status = status, Sha256 = HashOf(root, relativePath), AtUtc = DateTime.UtcNow };
        }

        /// <summary>
        /// Applied, and saved in App Designer since (the definition's version moved): what the database has
        /// now is the developer's decision even if it equals the baseline. A save point alone doesn't count:
        /// App Designer sets one when it loads a program into the editor.
        /// </summary>
        public bool AppliedAndSavedSince(string root, string relativePath, Database.IDataManager dataManager) =>
            StatusOf(root, relativePath) == ReviewStatus.Applied &&
            Marks.TryGetValue(relativePath, out var mark) && mark.Stamp?.SavedSince(dataManager) == true;

        /// <summary>Drops marks for files that aren't changes any more.</summary>
        public void Prune(IEnumerable<string> changedPaths)
        {
            var keep = new HashSet<string>(changedPaths, StringComparer.OrdinalIgnoreCase);
            foreach (var path in Marks.Keys.Where(p => !keep.Contains(p)).ToList()) Marks.Remove(path);
        }

        /// <summary>
        /// Content hash, or "deleted" for a file that isn't there (the agent deleted it). Throws
        /// <see cref="AgentFileBusyException"/> while the agent is still writing it.
        /// </summary>
        public static string HashOf(string root, string relativePath) =>
            AgentFiles.ReadBytes(SyncPaths.Absolute(root, relativePath)) is { } bytes ? SyncManifest.Hash(bytes) : "deleted";
    }

    public sealed class ReviewMark
    {
        public ReviewStatus Status { get; set; }
        public string Sha256 { get; set; } = string.Empty;
        public DateTime AtUtc { get; set; }

        /// <summary>Applied: the definition's version in the database at the time.</summary>
        public DefinitionStamp? Stamp { get; set; }
    }
}
