using AppRefiner.ProjectSync;
using System.Text.Json;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// The programs a cycle Apply (<see cref="CycleApplier"/>) has saved as a stub and not yet saved in full or put back, kept
    /// in the session folder (<c>.apprefiner/stub-journal.json</c>). An entry is written before each stub save and removed
    /// after that program's full save or restore, so one left behind means the Apply was interrupted (AppRefiner or App
    /// Designer closed, a crash) with the stub live in the database. Review warns about it (<see cref="Warning"/>), a new
    /// program left as a stub isn't refused as "already exists", and the stub isn't taken for a change someone made in the
    /// database: applying it again saves it in full.
    /// </summary>
    public static class StubJournal
    {
        public const string FileName = SyncPaths.MetaDir + "/stub-journal.json";

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        private static readonly object Gate = new();

        /// <summary>
        /// One stubbed program: its file, display name, its database text before the stub (null: it had none, or it couldn't be
        /// read), whether it had no program before, and the stub's text.
        /// </summary>
        public sealed record Entry(string Path, string Program, string? DatabaseText, bool NoProgramBefore, string StubText);

        public static List<Entry> Load(string root)
        {
            lock (Gate)
            {
                try
                {
                    string path = SyncPaths.Absolute(root, FileName);
                    if (!File.Exists(path)) return new List<Entry>();
                    return JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path), JsonOptions) ?? new List<Entry>();
                }
                catch (Exception ex)
                {
                    Debug.Log($"CodeAssist: couldn't read the stub journal: {ex.Message}");
                    return new List<Entry>();
                }
            }
        }

        public static Entry? Find(string root, string path) =>
            Load(root).FirstOrDefault(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase));

        /// <summary>Records (or replaces) <paramref name="entry"/>. Throws if it can't be written: a stub isn't saved unrecorded.</summary>
        public static void Add(string root, Entry entry)
        {
            lock (Gate)
            {
                var entries = Load(root).Where(e => !string.Equals(e.Path, entry.Path, StringComparison.OrdinalIgnoreCase)).ToList();
                // The first entry keeps the text from before any stub: a second stub over a stub mustn't lose it.
                if (Find(root, entry.Path) is { } earlier) entry = entry with { DatabaseText = earlier.DatabaseText, NoProgramBefore = earlier.NoProgramBefore };
                entries.Add(entry);
                Save(root, entries);
            }
        }

        /// <summary>Forgets <paramref name="path"/>'s entry (saved in full, or put back). Never throws.</summary>
        public static void Remove(string root, string path)
        {
            lock (Gate)
            {
                try
                {
                    var entries = Load(root);
                    if (entries.RemoveAll(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase)) > 0) Save(root, entries);
                }
                catch (Exception ex)
                {
                    Debug.Log($"CodeAssist: couldn't update the stub journal for {path}: {ex.Message}");
                }
            }
        }

        private static void Save(string root, List<Entry> entries)
        {
            string path = SyncPaths.Absolute(root, FileName);
            if (entries.Count == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(entries, JsonOptions));
        }

        /// <summary>A program text that is one of AppRefiner's function stubs (<see cref="FunctionStub"/>).</summary>
        public static bool LooksLikeStub(string? text) =>
            text != null && text.Contains("Local any &arStub;", StringComparison.OrdinalIgnoreCase) &&
            text.Contains("Return &arStub;", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Whether <paramref name="databaseText"/> (the program's text in the database now) is still the stub
        /// <paramref name="entry"/> recorded: a function stub by its shape (<see cref="LooksLikeStub"/>), any stub by its text
        /// (line endings and trailing blanks aside). Null (no program) or anything else isn't: someone saved over it, or it
        /// was deleted, and the entry is stale.
        /// </summary>
        public static bool IsStillStub(Entry entry, string? databaseText)
        {
            if (string.IsNullOrEmpty(databaseText)) return false;
            static string Norm(string t) => t.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();
            return LooksLikeStub(databaseText) || Norm(databaseText) == Norm(entry.StubText);
        }

        /// <summary>What a journal entry says about the program now (<see cref="Check"/>).</summary>
        public enum StubState
        {
            /// <summary>The database still has the stub: warn.</summary>
            Stub,
            /// <summary>Someone saved over it or deleted it: the entry is stale and can go.</summary>
            Stale,
            /// <summary>The program couldn't be read: keep the entry and look again next time.</summary>
            Unknown,
        }

        /// <summary>
        /// <paramref name="entry"/> against the program's database text as <see cref="DeclaredFunctions.ReadProgram"/> read it: a read
        /// that failed says nothing (Unknown), so a transient failure doesn't drop a valid entry.
        /// </summary>
        public static StubState Check(Entry entry, (bool Known, string? Text) database) =>
            !database.Known ? StubState.Unknown : IsStillStub(entry, database.Text) ? StubState.Stub : StubState.Stale;

        /// <summary>The review warning for a program an interrupted Apply left as a stub.</summary>
        public static string Warning(Entry entry) =>
            $"{entry.Program} was left as a stub in the database by an interrupted Apply (its declarations or function headers only, " +
            "with empty bodies): code that calls it gets nothing back until it's saved in full. Apply it again to save it in full" +
            (entry.DatabaseText != null ? "; to put the earlier version back instead, reject the change and restore it from the synced file in App Designer."
                : entry.NoProgramBefore ? "; it had no program before, so rejecting it leaves the stub: delete the program in App Designer then."
                : ".");
    }
}
