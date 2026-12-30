using System.Data;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace AppRefiner.Database.Models
{
    /// <summary>
    /// A table a definition's rows live in, keyed by the definition's key columns.
    /// <paramref name="TextSuffix"/>: for a chunked text table (CHUNKSEQUENCE + DATACHUNK), the
    /// suffix of the file its reassembled text is written to, e.g. ".xsd".
    /// </summary>
    public sealed record GenericTableSpec(string RecName, string? TextSuffix = null);

    /// <summary>
    /// How to read one kind of definition table by table: the key columns (in project-key order)
    /// and the tables expected to hold it. Only tables that exist and have every key column are
    /// read, so a table missing on some tools release is skipped rather than failing.
    /// <para>
    /// With <paramref name="DiscoverExcluding"/> set, every other table that has all the key
    /// columns is read too, except those whose names start with one of the given prefixes (and
    /// *LANG translation tables). For definitions whose tables aren't mapped yet.
    /// </para>
    /// </summary>
    public sealed record GenericDefinitionSpec(string Kind, IReadOnlyList<string> KeyColumns, IReadOnlyList<GenericTableSpec> Tables,
        IReadOnlyList<string>? DiscoverExcluding = null)
    {
        /// <summary>
        /// The definition's own table (first in <see cref="Tables"/>): no row there = not found.
        /// Discovering specs have none; there the definition is found if any table has a row.
        /// </summary>
        public string? MainRecName => DiscoverExcluding == null ? Tables[0].RecName : null;
    }

    /// <summary>
    /// One table's rows of a generic definition. A chunked text table has its chunks joined
    /// into <see cref="Text"/> (in CHUNKSEQUENCE order) instead of rows.
    /// </summary>
    public sealed record GenericTableRows(string RecName, List<SortedDictionary<string, string>> Rows, bool Truncated,
        string? Text = null, string? TextSuffix = null);

    /// <summary>A definition read table by table (see <see cref="GenericDefinitionReader"/>).</summary>
    public sealed class GenericDefinition
    {
        public List<GenericTableRows> Tables { get; } = new();
        /// <summary>LASTUPDOPRID of the main table's first row, if it has one.</summary>
        public string? LastUpdOprid { get; set; }
        /// <summary>Other tables that have every key column but aren't read (runtime data, or excluded / not yet listed).</summary>
        public List<string> OtherTables { get; } = new();
    }

    /// <summary>
    /// Reads <see cref="GenericDefinition"/>s through <see cref="IDataManager.GetRecordsWithField"/>
    /// and <see cref="IDataManager.QueryRecordRows"/>. Which tables have which key column is
    /// cached per data manager. Definitions are never kept between reads: every read goes to the
    /// database, so a read after a save (an apply's read-back, a save resync) sees the save.
    /// The one exception is opt-in: inside <see cref="ShareReads"/> a repeated read of the same
    /// definition is answered from the first, so sync's owner check and export share one read.
    /// </summary>
    public static class GenericDefinitionReader
    {
        public const int MaxRowsPerTable = 2000;

        /// <summary>
        /// The most rows <see cref="Read"/> takes of one table for one definition: what one query returns through the SQL
        /// proxy. A table with that many or more fails the read (it throws), so a definition is whole or isn't read.
        /// </summary>
        public const int MaxRowsRead = ProjectSync.Import.ImportProbe.RowCap;

        private static readonly Regex SafeName = new("^[A-Z0-9_#@$]+$", RegexOptions.Compiled);
        private static readonly ConditionalWeakTable<IDataManager, Dictionary<string, List<(string RecName, string SqlTableName)>>> FieldTables = new();
        private static readonly AsyncLocal<SharedRead?> Sharing = new();

        /// <summary>The last definition read inside one <see cref="ShareReads"/> scope.</summary>
        private sealed class SharedRead : IDisposable
        {
            private readonly SharedRead? outer;
            private bool closed;
            private (IDataManager DataManager, string Key, GenericDefinition? Definition)? last;

            public SharedRead(SharedRead? outer) => this.outer = outer;

            public bool TryGet(IDataManager dataManager, string key, out GenericDefinition? definition)
            {
                lock (this)
                {
                    bool hit = !closed && last is { } l && ReferenceEquals(l.DataManager, dataManager) && l.Key == key;
                    definition = hit ? last!.Value.Definition : null;
                    return hit;
                }
            }

            public void Set(IDataManager dataManager, string key, GenericDefinition? definition)
            {
                lock (this) if (!closed) last = (dataManager, key, definition);
            }

            public void Dispose()
            {
                // Closed as well as unhooked: a task started inside the scope still holds this object.
                lock (this) { closed = true; last = null; }
                if (ReferenceEquals(Sharing.Value, this)) Sharing.Value = outer;
            }
        }

        /// <summary>
        /// Until the result is disposed, a <see cref="Read"/> of the definition this scope read last is
        /// answered from that read instead of the database. For one item's owner check and export in a
        /// sync pass, which read the same definition back to back; nothing is kept once the scope ends.
        /// <para>
        /// Never hold one across a database write, or across anything that waits for App Designer to
        /// save: the read after it would get the rows from before. Outside a scope there is nothing to
        /// go stale, which is why the apply, read-back, re-baseline and save-resync reads need no
        /// invalidation.
        /// </para>
        /// </summary>
        public static IDisposable ShareReads()
        {
            var scope = new SharedRead(Sharing.Value);
            Sharing.Value = scope;
            return scope;
        }

        /// <summary>
        /// Null if the main table has no row for <paramref name="keyValues"/>. Read from the database
        /// every time, except a repeat inside <see cref="ShareReads"/>.
        /// </summary>
        public static GenericDefinition? Read(IDataManager dataManager, GenericDefinitionSpec spec, IReadOnlyList<string> keyValues)
        {
            var scope = Sharing.Value;
            if (scope == null) return ReadUncached(dataManager, spec, keyValues);

            string key = spec.Kind + "\u0001" + string.Join("\u0001", keyValues);
            if (scope.TryGet(dataManager, key, out var shared)) return shared;
            var definition = ReadUncached(dataManager, spec, keyValues);
            scope.Set(dataManager, key, definition);
            return definition;
        }

        private static GenericDefinition? ReadUncached(IDataManager dataManager, GenericDefinitionSpec spec, IReadOnlyList<string> keyValues)
        {
            foreach (string name in spec.KeyColumns.Concat(spec.Tables.Select(t => t.RecName)))
                if (!SafeName.IsMatch(name)) throw new ArgumentException($"Unsafe definition table or column name '{name}'.");

            // Tables that exist and carry every key column.
            Dictionary<string, string>? usable = null;
            foreach (string column in spec.KeyColumns)
            {
                var withColumn = TablesWithField(dataManager, column).ToDictionary(t => t.RecName, t => t.SqlTableName, StringComparer.OrdinalIgnoreCase);
                usable = usable == null
                    ? withColumn
                    : usable.Where(kv => withColumn.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            }
            usable ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // Tables to read, in order: the listed ones, then (discovering) the rest by name.
            var toRead = spec.Tables.Where(t => usable.ContainsKey(t.RecName)).ToList();
            if (spec.DiscoverExcluding is { } excluding)
            {
                var listed = new HashSet<string>(spec.Tables.Select(t => t.RecName), StringComparer.OrdinalIgnoreCase);
                toRead.AddRange(usable.Keys
                    .Where(r => !listed.Contains(r)
                                && !r.EndsWith("LANG", StringComparison.OrdinalIgnoreCase)
                                && !excluding.Any(p => r.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                    .OrderBy(r => r, StringComparer.Ordinal)
                    .Select(r => new GenericTableSpec(r)));
            }
            else if (!usable.ContainsKey(spec.MainRecName!))
            {
                throw new InvalidOperationException($"{spec.MainRecName} doesn't exist or has no {string.Join("/", spec.KeyColumns)} column in this database.");
            }

            var definition = new GenericDefinition();
            foreach (var table in toRead)
            {
                // As long as the limit, the read may have been cut: no definition is made from part of a table's rows.
                DataTable rows = dataManager.QueryRecordRows(table.RecName, usable[table.RecName], spec.KeyColumns, keyValues, MaxRowsRead);
                if (rows.Rows.Count >= MaxRowsRead)
                    throw new InvalidOperationException(
                        $"{string.Join(".", keyValues.Select(v => v.Trim()).Where(v => v.Length > 0))} has {MaxRowsRead} or more {table.RecName} rows, more than AppRefiner reads: " +
                        "its file would be missing some of them, so it isn't written");
                bool isMain = table.RecName.Equals(spec.MainRecName, StringComparison.OrdinalIgnoreCase);
                if (isMain && rows.Rows.Count == 0) return null;
                if (rows.Rows.Count == 0) continue;
                if (definition.LastUpdOprid == null && rows.Columns.Contains("LASTUPDOPRID"))
                    definition.LastUpdOprid = DbValue.Text(rows.Rows[0], "LASTUPDOPRID");
                definition.Tables.Add(ToRows(table, rows, spec.KeyColumns));
            }
            if (spec.MainRecName == null && definition.Tables.Count == 0) return null;

            var read = new HashSet<string>(toRead.Select(t => t.RecName), StringComparer.OrdinalIgnoreCase);
            // Tables keyed like this definition (all key columns) that weren't read.
            definition.OtherTables.AddRange(usable.Keys
                .Where(r => !read.Contains(r))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(r => r, StringComparer.Ordinal));
            return definition;
        }

        private static GenericTableRows ToRows(GenericTableSpec spec, DataTable table, IReadOnlyList<string> keyColumns)
        {
            const bool truncated = false; // Read throws at its limit: what is here is whole
            if (table.Columns.Contains("DATACHUNK") && table.Columns.Contains("CHUNKSEQUENCE"))
            {
                // Chunked text: join the chunks as stored (no trimming inside the text).
                string text = StoredText.FromChunkText(string.Concat(table.Rows.Cast<DataRow>()
                    .OrderBy(r => DbValue.Int(r, "CHUNKSEQUENCE"))
                    .Select(r => DbValue.Raw(r, "DATACHUNK"))));
                return new GenericTableRows(spec.RecName, new(), truncated, text,
                    spec.TextSuffix ?? "." + spec.RecName.ToLowerInvariant() + ".txt");
            }

            // Compressed binary in sequenced rows (PSIBMSGSCHEMA: DATASEQNO + IB_SCHEMADATA): one zlib
            // stream split across rows, so the bytes are joined before decompressing.
            if (spec.TextSuffix != null
                && (table.Columns.Contains("IB_SCHEMADATA") ? "IB_SCHEMADATA" : table.Columns.Contains("IB_ZIPDATA") ? "IB_ZIPDATA" : null) is string dataColumn
                && (table.Columns.Contains("DATASEQNO") ? "DATASEQNO" : table.Columns.Contains("SEQNO") ? "SEQNO" : null) is string seqColumn)
            {
                using var joined = new MemoryStream();
                foreach (var row in table.Rows.Cast<DataRow>().OrderBy(r => DbValue.Int(r, seqColumn)))
                {
                    byte[] part = row[dataColumn] switch
                    {
                        byte[] b => b,
                        string s when s.Length > 0 => TryBase64(s) ?? System.Text.Encoding.UTF8.GetBytes(s),
                        _ => Array.Empty<byte>(),
                    };
                    joined.Write(part, 0, part.Length);
                }
                return new GenericTableRows(spec.RecName, new(), truncated, StoredText.FromBytes(joined.ToArray()), spec.TextSuffix);
            }

            var rows = table.Rows.Cast<DataRow>().Select(r => DbValue.Properties(r, keyColumns.ToArray())).ToList();
            static string Joined(SortedDictionary<string, string> p) => string.Join("\n", p.Select(kv => kv.Key + "=" + kv.Value));
            rows.Sort((a, b) => string.CompareOrdinal(Joined(a), Joined(b)));
            return new GenericTableRows(spec.RecName, rows, truncated);
        }

        private static byte[]? TryBase64(string value)
        {
            try { return Convert.FromBase64String(value.Trim()); }
            catch (FormatException) { return null; }
        }

        private static List<(string RecName, string SqlTableName)> TablesWithField(IDataManager dataManager, string field)
        {
            var byField = FieldTables.GetOrCreateValue(dataManager);
            lock (byField)
            {
                if (!byField.TryGetValue(field, out var tables))
                {
                    tables = dataManager.GetRecordsWithField(field);
                    byField[field] = tables;
                }
                return tables;
            }
        }

        /// <summary>
        /// The database table of a record: SQLTABLENAME if set, else the record name itself for
        /// PeopleTools records (PS...), else PS_ + record name.
        /// </summary>
        public static string TableName(string recName, string sqlTableName)
        {
            if (sqlTableName.Trim().Length > 0) return sqlTableName.Trim();
            return recName.StartsWith("PS", StringComparison.OrdinalIgnoreCase) ? recName : "PS_" + recName;
        }

        /// <summary>Throws unless every name is a plain PeopleSoft identifier (they're put into SQL text).</summary>
        public static void RequireSafe(params string[] names)
        {
            foreach (string name in names)
                if (!SafeName.IsMatch(name)) throw new ArgumentException($"Unsafe table or column name '{name}'.");
        }
    }
}
