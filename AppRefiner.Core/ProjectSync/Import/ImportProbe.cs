// DEBUG-ONLY: source control experiment. See docs/debug-only-code.md.
using AppRefiner.Database;
using AppRefiner.ProjectSync.Handlers;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace AppRefiner.ProjectSync.Import
{
    /// <summary>One kind of definition the probe lists and exports. The first key column is the name prefixes apply to.</summary>
    /// <param name="Include">Whether a listed row (its key values) is one to export.</param>
    public sealed record ProbeType(string Name, string Table, IReadOnlyList<string> KeyColumns,
        Func<string[], bool> Include, Func<string[], IDataManager, IReadOnlyList<SyncFile>> Export);

    /// <param name="CutOff">A listing reached the proxy's row limit, so there are more than <paramref name="Found"/>.</param>
    /// <param name="Empty">Listed, but the export found nothing.</param>
    public sealed record ProbeResult(string Type, int Found, bool CutOff, int Exported, int Empty,
        IReadOnlyList<string> Failures, long Bytes, TimeSpan ListTime, TimeSpan ExportTime, TimeSpan Slowest, string SlowestName);

    /// <summary>
    /// Times what importing a whole database would take: lists the definitions whose names start with given prefixes
    /// and exports a sample of them (or all) with the project sync handlers, keeping nothing.
    /// </summary>
    public static class ImportProbe
    {
        /// <summary>The most rows the hook's SQL proxy returns for one query (kMaxRows in SqlProxyProtocol.h).</summary>
        public const int RowCap = 10000;

        /// <summary>This many failed reads in a row mean the connection is gone, not that the definitions are bad.</summary>
        public const int FailuresToGiveUp = 20;

        private static ProbeType Named(string name, string table, string key, Func<string, IDataManager, IReadOnlyList<SyncFile>> export) =>
            new(name, table, new[] { key }, _ => true, (k, dm) => export(k[0], dm));

        public static IReadOnlyList<ProbeType> Types { get; } = new[]
        {
            Named("Record", "PSRECDEFN", "RECNAME", RecordSyncHandler.ExportRecord),
            Named("Field", "PSDBFIELD", "FIELDNAME", FieldSyncHandler.ExportField),
            Named("Page", "PSPNLDEFN", "PNLNAME", (name, dm) => new PageSyncHandler().Export(name, dm)),
            // Type 0 only: a view's SQL is in its record's files.
            new ProbeType("SQL", "PSSQLDEFN", new[] { "SQLID", "SQLTYPE" }, k => k[1] == "0", (k, dm) => SqlSyncHandler.ExportSql(k[0], dm)),
            Named("App Engine", "PSAEAPPLDEFN", "AE_APPLID", AppEngineLayout.ExportAll),
            new ProbeType("PeopleCode", "PSPCMPROG", new[]
            {
                "OBJECTVALUE1", "OBJECTID1", "OBJECTID2", "OBJECTVALUE2", "OBJECTID3", "OBJECTVALUE3", "OBJECTID4", "OBJECTVALUE4",
                "OBJECTID5", "OBJECTVALUE5", "OBJECTID6", "OBJECTVALUE6", "OBJECTID7", "OBJECTVALUE7",
            }, _ => true, (k, dm) => PeopleCodeSyncHandler.ExportProgram(ProgramFields(k), dm)),
        };

        /// <summary>A PeopleCode row's keys (in <see cref="Types"/>' column order) as program fields, without the unused pairs.</summary>
        public static List<Tuple<int, string>> ProgramFields(string[] row)
        {
            var fields = new List<Tuple<int, string>>();
            void Add(string id, string value)
            {
                if (int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n != 0) fields.Add(Tuple.Create(n, value));
            }
            Add(row[1], row[0]);
            for (int i = 2; i + 1 < row.Length; i += 2) Add(row[i], row[i + 1]);
            return fields;
        }

        /// <param name="list">Lists a type's key columns for one prefix, at most <see cref="RowCap"/> rows.</param>
        /// <param name="sample">The most definitions of each type to export, spread over the names; 0 = all.</param>
        /// <param name="token">Stops after the query or definition in hand; what was done so far is returned.</param>
        /// <param name="save">Given the results so far, at most every <paramref name="saveEvery"/> (15 s) and after each type.</param>
        /// <returns>What was done, and why it ended early (null when it didn't).</returns>
        public static (IReadOnlyList<ProbeResult> Results, string? Stopped) Run(IDataManager dataManager,
            Func<ProbeType, string, DataTable> list, IReadOnlyList<ProbeType> types, IReadOnlyList<string> prefixes,
            int sample, IProgress<SyncProgress>? progress, CancellationToken token,
            Action<IReadOnlyList<ProbeResult>>? save = null, TimeSpan? saveEvery = null)
        {
            const string StoppedEarly = "Stopped early";
            var results = new List<ProbeResult>();
            var sinceSave = Stopwatch.StartNew();
            var interval = saveEvery ?? TimeSpan.FromSeconds(15);
            int failedInARow = 0;
            foreach (var type in types)
            {
                if (token.IsCancellationRequested) return (results, StoppedEarly);
                bool allListed = true;
                var failures = new List<string>();
                var found = new List<string[]>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                bool cutOff = false;

                var clock = Stopwatch.StartNew();
                foreach (string prefix in prefixes)
                {
                    if (token.IsCancellationRequested) { allListed = false; break; }
                    progress?.Report(new SyncProgress($"Listing {type.Name}", found.Count, 0, prefix));
                    try
                    {
                        var rows = list(type, prefix);
                        cutOff |= rows.Rows.Count >= RowCap;
                        foreach (DataRow row in rows.Rows)
                        {
                            var key = row.ItemArray.Select(v => v?.ToString()?.Trim() ?? string.Empty).ToArray();
                            // LIKE takes _ as any character, so the prefix is checked again here.
                            if (key[0].StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && type.Include(key) && seen.Add(string.Join("\u001f", key)))
                                found.Add(key);
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.LogException(ex, $"ImportProbe: listing {type.Name} for {prefix} failed");
                        failures.Add($"listing {prefix}: {ex.Message}");
                    }
                }
                var listTime = clock.Elapsed;

                int count = sample > 0 ? Math.Min(sample, found.Count) : found.Count;
                int exported = 0, empty = 0;
                long bytes = 0;
                TimeSpan exportTime = TimeSpan.Zero, slowest = TimeSpan.Zero;
                string slowestName = string.Empty;
                int tried = 0;
                ProbeResult SoFar() => new(type.Name, found.Count, cutOff, exported, empty, failures.ToList(), bytes, listTime, exportTime, slowest, slowestName);
                for (int i = 0; i < count && !token.IsCancellationRequested && failedInARow < FailuresToGiveUp; i++)
                {
                    var key = found[(int)((long)i * found.Count / count)];
                    string name = string.Join(".", type.Name == "PeopleCode" ? ProgramFields(key).Select(f => f.Item2) : key.Take(1));
                    progress?.Report(new SyncProgress($"Reading {type.Name}", i, count, name));
                    clock.Restart();
                    tried++;
                    try
                    {
                        var files = type.Export(key, dataManager);
                        if (files.Count == 0) empty++;
                        else exported++;
                        bytes += files.Sum(f => (long)f.ToBytes().Length);
                        failedInARow = 0;
                        // Good reads only: one that fails at once would make the rest look quick.
                        exportTime += clock.Elapsed;
                    }
                    catch (Exception ex)
                    {
                        Debug.LogException(ex, $"ImportProbe: exporting {type.Name} {name} failed");
                        failures.Add($"{name}: {ex.Message}");
                        failedInARow++;
                    }
                    var took = clock.Elapsed;
                    if (took > slowest) (slowest, slowestName) = (took, name);
                    if (save != null && sinceSave.Elapsed >= interval)
                    {
                        save(results.Append(SoFar()).ToList());
                        sinceSave.Restart();
                    }
                }
                results.Add(SoFar());
                save?.Invoke(results.ToList());
                if (failedInARow >= FailuresToGiveUp)
                    return (results, $"Gave up after {FailuresToGiveUp} failed reads in a row (is App Designer still running and connected?)");
                if (token.IsCancellationRequested && (tried < count || !allListed)) return (results, StoppedEarly);
            }
            return (results, null);
        }

        public static string Report(IReadOnlyList<ProbeResult> results, string? stopped)
        {
            var text = new StringBuilder();
            if (stopped != null) text.Append($"{stopped}: not everything was read, so the estimate is too low.\r\n\r\n");
            double total = 0;
            bool anyUnknown = false;
            foreach (var r in results)
            {
                int attempted = r.Exported + r.Empty;
                double each = attempted == 0 ? 0 : r.ExportTime.TotalSeconds / attempted;
                double full = r.ListTime.TotalSeconds + each * r.Found;
                total += full;
                text.Append($"{r.Type}: {r.Found:N0} found{(r.CutOff ? $" (cut off at {RowCap:N0} rows; there are more)" : "")}, listed in {r.ListTime.TotalSeconds:F1} s\r\n");
                text.Append($"  {r.Exported:N0} exported, {r.Empty:N0} empty, {r.Failures.Count:N0} failed, {r.Bytes / 1024.0:N0} KB in {r.ExportTime.TotalSeconds:F1} s ({each * 1000:F0} ms each)\r\n");
                if (r.SlowestName.Length > 0) text.Append($"  slowest {r.Slowest.TotalSeconds:F1} s: {r.SlowestName}\r\n");
                bool unknown = attempted == 0 && r.Found > 0;
                anyUnknown |= unknown || r.Failures.Count > 0;
                text.Append(unknown ? "  none could be read, so this can't estimate the time\r\n" : $"  all of them: about {Duration(full)}\r\n");
                foreach (string failure in r.Failures) text.Append($"  FAILED {failure}\r\n");
            }
            text.Append($"\r\nEstimated full import: {Duration(total)}{(results.Any(r => r.CutOff) ? " or more (a type was cut off)" : anyUnknown ? " or more (some couldn't be read)" : "")} for these types\r\n");
            return text.ToString();
        }

        private static string Duration(double seconds) => seconds < 120 ? $"{seconds:F0} s" : $"{seconds / 60:F1} min";
    }
}
