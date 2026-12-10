using AppRefiner.Database;
using AppRefiner.ProjectSync;
using System.Data;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>Lookups and YAML reading shared by the managed types.</summary>
    internal static class ManagedSql
    {
        /// <summary>
        /// Rows of <paramref name="table"/> whose <paramref name="columns"/> equal <paramref name="values"/>. The SQL proxy can
        /// return one empty row when nothing matches, so only rows whose key columns really match are kept.
        /// </summary>
        public static List<DataRow> Rows(IDataManager dm, string table, string[] columns, string[] values, int max = 200)
        {
            var rows = dm.QueryRecordRows(table, string.Empty, columns, values, max);
            return rows.Rows.Cast<DataRow>().Where(row => columns.Select((c, i) =>
                string.Equals(row[c]?.ToString()?.Trim(), values[i].Trim(), StringComparison.OrdinalIgnoreCase)).All(m => m)).ToList();
        }

        public static bool Exists(IDataManager dm, string table, string[] columns, params string[] values) =>
            Rows(dm, table, columns, values, 1).Count > 0;

        public static string Text(DataRow row, string column) =>
            row.Table.Columns.Contains(column) ? row[column]?.ToString()?.Trim() ?? "" : "";

        /// <summary>Reads a synced YAML document, or says why it doesn't read.</summary>
        public static bool TryParse<T>(string yaml, out T? doc, out string? why) where T : class, new()
        {
            try
            {
                doc = SyncYaml.Deserializer.Deserialize<T>(yaml) ?? new T();
                why = null;
                return true;
            }
            catch (Exception ex)
            {
                doc = null;
                why = ex.InnerException?.Message ?? ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Parses the baseline and the agent's version and checks the agent's against its schema. Problems go on the plan;
        /// returns false if either doesn't read.
        /// </summary>
        public static bool ParseBoth<T>(ManagedPlan plan, ManagedContext context, string fileName, out T? before, out T? after) where T : class, new()
        {
            before = after = null;
            if (context.Baseline != null && !TryParse(context.Baseline, out before, out string? why))
                plan.Problems.Add($"The synced {fileName} doesn't read ({why}). Re-sync it.");
            if (context.Proposed != null)
            {
                if (SyncSchemas.SchemaFor(context.Path) is { } schema)
                    plan.Problems.AddRange(SyncSchemas.Check(context.Proposed, schema).Take(5).Select(p => $"{fileName}: {p}"));
                if (!TryParse(context.Proposed, out after, out string? why2))
                    plan.Problems.Add($"{fileName} doesn't read as YAML: {why2}");
            }
            return plan.Problems.Count == 0;
        }

        public static string Normalize(string? text) => (text ?? "").Replace("\r\n", "\n").Trim();

        /// <summary>Short descriptions (DESCR, CLASSDEFNDESC) hold 30 characters; %Metadata refuses a longer value at run time.</summary>
        public const int MaxDescription = 30;

        /// <summary>Refuses <paramref name="value"/> (normalized) when it's longer than the field holds.</summary>
        public static void CheckLength(ManagedPlan plan, string key, string? value, int max = MaxDescription)
        {
            string text = Normalize(value);
            if (text.Length > max)
                plan.Problems.Add($"{key}: \"{text}\" is {text.Length} characters; the field holds {max}. Shorten it.");
        }

        /// <summary>NAME from folder/NAME.yaml (one level), upper case, else null.</summary>
        public static string? NameIn(string path, params string[] folder)
        {
            var parts = path.Replace('\\', '/').Split('/');
            if (parts.Length != folder.Length + 1) return null;
            for (int i = 0; i < folder.Length; i++)
                if (!parts[i].Equals(folder[i], StringComparison.OrdinalIgnoreCase)) return null;
            string file = parts[^1];
            return file.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) && file.Length > 5 ? file[..^5].Trim().ToUpperInvariant() : null;
        }
    }
}
