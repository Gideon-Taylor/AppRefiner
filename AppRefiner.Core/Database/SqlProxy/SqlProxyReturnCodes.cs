using System.Text;
using System.Text.RegularExpressions;

namespace AppRefiner.Database.SqlProxy
{
    /// <summary>
    /// Counts the return codes App Designer's SQL library gives, with a few example statements for each combination, in a
    /// text file. The codes aren't documented; the hook takes 0 for a row, 3 for no (more) rows and any other for a failure, from
    /// what this showed on one PeopleTools release. It shows whether that holds on another. Off unless <see cref="Start"/> was called. Bind values aren't written.
    /// </summary>
    public static class SqlProxyReturnCodes
    {
        private const int MaxExamples = 5, MaxSql = 400;
        private static readonly TimeSpan WriteEvery = TimeSpan.FromSeconds(30);

        private sealed class Tally
        {
            public int Count;
            public readonly List<string> Examples = new();
        }

        private static readonly object gate = new();
        private static readonly SortedDictionary<string, Tally> tallies = new(StringComparer.Ordinal);
        private static string? file;
        private static string heading = string.Empty;
        private static DateTime lastWrite;

        /// <summary>Starts counting afresh into <paramref name="path"/>; null stops.</summary>
        public static void Start(string? path, string title = "")
        {
            lock (gate)
            {
                file = path;
                heading = title;
                tallies.Clear();
                lastWrite = DateTime.MinValue;
            }
        }

        /// <summary>Counts one query's result. Never throws.</summary>
        internal static void Record(string sql, SqlProxyResult result)
        {
            if (file == null) return;
            try
            {
                string key = Describe(result);
                string example = Regex.Replace(sql, @"\s+", " ").Trim();
                if (example.Length > MaxSql) example = example[..MaxSql] + "...";
                lock (gate)
                {
                    if (file == null) return;
                    if (!tallies.TryGetValue(key, out var tally)) tallies[key] = tally = new Tally();
                    tally.Count++;
                    bool added = tally.Examples.Count < MaxExamples && !tally.Examples.Contains(example);
                    if (added) tally.Examples.Add(example);
                    // A new combination at once: App Designer may be about to close. Counts alone can wait.
                    if (!added && DateTime.UtcNow - lastWrite < WriteEvery) return;
                    lastWrite = DateTime.UtcNow;
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllText(file, Report());
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"SqlProxy: recording return codes failed: {ex.Message}");
            }
        }

        private static string Describe(SqlProxyResult result)
        {
            static string Code(int? code) => code?.ToString() ?? "-";
            string rows = result.RowCount switch
            {
                0 => "no rows",
                1 when Blank(result) => "one blank row",
                1 => "one row",
                _ => "more rows",
            };
            string codes = result.Codes is { } c ? $"exec {Code(c.Exec)}, first fetch {Code(c.First)}, last fetch {Code(c.Last)}" : $"old hook, code {result.SamReturnCode}";
            return $"{codes} | {rows} | {result.Status}{(result.ErrorMessage is { Length: > 0 } error ? $" ({error})" : "")}";
        }

        /// <summary>What the proxy gives when nothing matches: every column empty or 0.</summary>
        private static bool Blank(SqlProxyResult result) => result.Cells is { Count: > 0 } cells && cells.All(c =>
            string.IsNullOrWhiteSpace(c.StringValue) && c.IntValue == 0 && (c.Bytes == null || c.Bytes.Length == 0));

        private static string Report()
        {
            var text = new StringBuilder();
            text.Append(heading).Append("\r\nReturn codes of App Designer's SQL library, by combination (\"-\": that step didn't run). Counts can be up to 30 seconds behind.\r\n");
            foreach (var (key, tally) in tallies)
            {
                text.Append($"\r\n{key}: {tally.Count:N0}\r\n");
                foreach (string example in tally.Examples) text.Append($"    {example}\r\n");
            }
            return text.ToString();
        }
    }
}
