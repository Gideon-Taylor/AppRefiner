using AppRefiner.Database.Models;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// A <see cref="GenericDefinition"/> as a curated format reads it: rows by table, with every
    /// column read recorded so <see cref="Unused"/> can say what the format left out.
    /// </summary>
    internal sealed class DefinitionRows
    {
        private readonly GenericDefinition definition;
        private readonly HashSet<string> readTables = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<RowView> views = new();

        public DefinitionRows(GenericDefinition definition)
        {
            this.definition = definition;
        }

        public IReadOnlyList<RowView> Rows(string table)
        {
            readTables.Add(table);
            var rows = definition.Tables.FirstOrDefault(t => t.RecName.Equals(table, StringComparison.OrdinalIgnoreCase));
            if (rows == null) return Array.Empty<RowView>();
            var result = rows.Rows.Select(r => new RowView(table, r)).ToList();
            views.AddRange(result);
            return result;
        }

        public RowView? Row(string table) => Rows(table).FirstOrDefault();

        /// <summary>Chunked or compressed text of a table (see <see cref="GenericTableRows.Text"/>).</summary>
        public GenericTableRows? Table(string table)
        {
            readTables.Add(table);
            return definition.Tables.FirstOrDefault(t => t.RecName.Equals(table, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// What the format didn't put in the file: tables with rows it never asked for, and
        /// columns with a non-default value (not blank, 0 or N) it never read.
        /// </summary>
        public List<string> Unused()
        {
            var notes = new List<string>();
            foreach (var table in definition.Tables.Where(t => !readTables.Contains(t.RecName) && (t.Rows.Count > 0 || t.Text != null)))
                notes.Add($"{table.RecName}: {(table.Text != null ? "text" : table.Rows.Count + " row(s)")} not in the file");

            foreach (var group in views.GroupBy(v => v.Table, StringComparer.OrdinalIgnoreCase))
            {
                var columns = group.SelectMany(v => v.UnreadValues()).Select(kv => kv.Key)
                    .Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal).ToList();
                if (columns.Count > 0) notes.Add($"{group.Key}: {string.Join(", ", columns)} not in the file");
            }
            return notes;
        }
    }

    /// <summary>One row's columns (lowercased names), remembering which were read.</summary>
    internal sealed class RowView
    {
        private readonly SortedDictionary<string, string> values;
        private readonly HashSet<string> read = new(StringComparer.Ordinal);

        public RowView(string table, SortedDictionary<string, string> values)
        {
            Table = table;
            this.values = values;
        }

        public string Table { get; }

        /// <summary>The column's value, or null if it's blank (or not in this release).</summary>
        public string? Text(string column)
        {
            read.Add(column);
            return values.TryGetValue(column, out var value) && value.Trim().Length > 0 ? value : null;
        }

        public int? Int(string column) => int.TryParse(Text(column), out int value) ? value : null;

        /// <summary>Y/N or 1/0 as a bool; null if blank or anything else.</summary>
        public bool? Flag(string column) => Text(column)?.Trim().ToUpperInvariant() switch
        {
            "Y" or "1" => true,
            "N" or "0" => false,
            _ => null,
        };

        /// <summary>Only when set: true, or null (so the YAML leaves it out).</summary>
        public bool? FlagIfSet(string column) => Flag(column) == true ? true : null;

        /// <summary>Marks columns as deliberately left out (derived, volatile, or shown elsewhere).</summary>
        public void Skip(params string[] columns)
        {
            foreach (var column in columns) read.Add(column);
        }

        public IEnumerable<KeyValuePair<string, string>> UnreadValues() =>
            values.Where(kv => !read.Contains(kv.Key) && !IsDefault(kv.Value));

        private static bool IsDefault(string value) => value.Trim() is "" or "0" or "N";
    }
}
