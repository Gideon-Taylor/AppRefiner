using System.Diagnostics;
using System.Text.Json;

namespace AppRefiner.LiveProject.Recovery
{
    /// <summary>
    /// Recovery snapshots on disk: one JSON file per App Designer session, under
    /// <c>%AppData%\AppRefiner\ProjectRecovery\&lt;DB&gt;\&lt;OPRID&gt;\&lt;pid&gt;-&lt;start&gt;.json</c>.
    /// A file exists only while its session has unsaved project changes (or until the user
    /// restores or discards them after the session is gone).
    /// </summary>
    public static class RecoveryStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        private static readonly object Sync = new();

        public static string Root { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AppRefiner", "ProjectRecovery");

        public static string FolderFor(string database, string oprid) =>
            Path.Combine(Root, SafeName(database), SafeName(oprid));

        public static string PathFor(RecoverySnapshot snapshot) =>
            Path.Combine(FolderFor(snapshot.Database, snapshot.Oprid), snapshot.SessionKey + ".json");

        /// <summary>Writes the snapshot (replacing the session's previous one). Never throws.</summary>
        public static void Save(RecoverySnapshot snapshot)
        {
            string path = PathFor(snapshot);
            try
            {
                lock (Sync)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    string temp = path + ".tmp";
                    File.WriteAllText(temp, JsonSerializer.Serialize(snapshot, JsonOptions));
                    File.Move(temp, path, overwrite: true);
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectRecovery: couldn't write {path}: {ex.Message}");
            }
        }

        /// <summary>Removes the session's snapshot, if any. Never throws.</summary>
        public static void Delete(RecoverySnapshot snapshot)
        {
            string path = PathFor(snapshot);
            try
            {
                lock (Sync)
                {
                    if (File.Exists(path)) File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectRecovery: couldn't delete {path}: {ex.Message}");
            }
        }

        /// <summary>Every readable snapshot for a database and operator, newest first.</summary>
        public static List<RecoverySnapshot> Load(string database, string oprid)
        {
            var result = new List<RecoverySnapshot>();
            string folder = FolderFor(database, oprid);
            lock (Sync)
            {
                if (!Directory.Exists(folder)) return result;
                foreach (string file in Directory.EnumerateFiles(folder, "*.json"))
                {
                    if (TryRead(file) is RecoverySnapshot s) result.Add(s);
                }
            }
            return result.OrderByDescending(s => s.TakenUtc).ToList();
        }

        /// <summary>
        /// Records how a session ended on whichever snapshot it left (any database/operator).
        /// Only a snapshot still marked Running changes, so the first report wins.
        /// </summary>
        public static void MarkEnded(int processId, DateTime processStartUtc, RecoverySessionEnd end, int? exitCode)
        {
            try
            {
                lock (Sync)
                {
                    if (!Directory.Exists(Root)) return;
                    string fileName = new RecoverySnapshot { ProcessId = processId, ProcessStartUtc = processStartUtc }.SessionKey + ".json";
                    foreach (string file in Directory.EnumerateFiles(Root, fileName, SearchOption.AllDirectories))
                    {
                        if (TryRead(file) is not RecoverySnapshot s || s.End != RecoverySessionEnd.Running) continue;
                        s.End = end;
                        s.ExitCode = exitCode;
                        File.WriteAllText(file, JsonSerializer.Serialize(s, JsonOptions));
                        Debug.Log($"ProjectRecovery: session {s.SessionKey} ({s.Database}/{s.Oprid}) ended: {s.End}, exit code {exitCode?.ToString() ?? "unknown"}");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectRecovery: couldn't record the end of process {processId}: {ex.Message}");
            }
        }

        /// <summary>Snapshots from crashed (or unseen) sessions are kept at least this long.</summary>
        public const int MinimumUnclosedRetentionDays = 30;

        /// <summary>
        /// Deletes snapshots of sessions that are gone and old enough: closed normally and last
        /// changed more than <paramref name="closedDays"/> ago, or crashed/unseen and older than
        /// <see cref="MinimumUnclosedRetentionDays"/> (or <paramref name="closedDays"/> if longer).
        /// Never throws.
        /// </summary>
        public static void Sweep(int closedDays)
        {
            try
            {
                lock (Sync)
                {
                    if (!Directory.Exists(Root)) return;
                    DateTime now = DateTime.UtcNow;
                    foreach (string file in Directory.EnumerateFiles(Root, "*.json", SearchOption.AllDirectories).ToList())
                    {
                        if (TryRead(file) is not RecoverySnapshot s || IsSessionAlive(s)) continue;
                        int days = s.End == RecoverySessionEnd.Closed ? closedDays : Math.Max(closedDays, MinimumUnclosedRetentionDays);
                        if ((now - s.TakenUtc).TotalDays <= days) continue;
                        File.Delete(file);
                        Debug.Log($"ProjectRecovery: removed expired snapshot {file} ({s.End}, last changed {s.TakenUtc:u})");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectRecovery: sweep failed: {ex.Message}");
            }
        }

        /// <summary>Whether the snapshot's App Designer process is still running (same id and start time).</summary>
        public static bool IsSessionAlive(RecoverySnapshot snapshot)
        {
            try
            {
                using var process = Process.GetProcessById(snapshot.ProcessId);
                return Math.Abs((process.StartTime.ToUniversalTime() - snapshot.ProcessStartUtc).TotalSeconds) < 2;
            }
            catch
            {
                return false;   // not running (or not ours to inspect)
            }
        }

        private static RecoverySnapshot? TryRead(string file)
        {
            try
            {
                var s = JsonSerializer.Deserialize<RecoverySnapshot>(File.ReadAllText(file));
                return s is { Version: RecoverySnapshot.CurrentVersion } ? s : null;
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectRecovery: skipping unreadable {file}: {ex.Message}");
                return null;
            }
        }

        private static string SafeName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            string safe = new(name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
            return safe.Length == 0 ? "_" : safe.ToUpperInvariant();
        }
    }
}
