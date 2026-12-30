using AppRefiner.Database;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace AppRefiner.ProjectSync
{
    /// <summary>
    /// Tables that a PeopleTools release may not have. Reading one to see whether it is there makes Application Designer show
    /// the developer an SQL error dialog, so PSRECDEFN is asked before the first read, once for each table and connection.
    /// </summary>
    public static class OptionalTables
    {
        private sealed class Connection
        {
            /// <summary>Whether PSRECDEFN lists the record: only answers that are certain.</summary>
            public ConcurrentDictionary<string, bool> Listed { get; } = new(StringComparer.OrdinalIgnoreCase);

            /// <summary>Tables whose content files are missing, and whether <see cref="TakeWarnings"/> has given them.</summary>
            public ConcurrentDictionary<string, bool> LeftOut { get; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private static readonly ConditionalWeakTable<IDataManager, Connection> Connections = new();

        /// <summary>
        /// False when PSRECDEFN doesn't list <paramref name="record"/> (a record name): the database doesn't have the table,
        /// so it holds nothing and isn't to be read. True when PSRECDEFN can't be read, or doesn't list itself either (a
        /// fetch that fails can come back as no row): the table is tried, its own failure is the one reported, and the next
        /// call asks again.
        /// </summary>
        public static bool Listed(IDataManager dataManager, string record)
        {
            bool ask = true;
            return Listed(dataManager, record, ref ask);
        }

        /// <summary>
        /// <see cref="Listed(IDataManager, string)"/> for one of many tables: <paramref name="ask"/> becomes false when a lookup
        /// fails, and then PSRECDEFN isn't asked. What is already known about a table still holds; any other counts as listed.
        /// </summary>
        public static bool Listed(IDataManager dataManager, string record, ref bool ask)
        {
            // No lock over the read: two threads that ask at once both read, and get the same answer.
            var known = Connections.GetOrCreateValue(dataManager).Listed;
            if (known.TryGetValue(record, out bool listed)) return listed;
            if (!ask) return true;
            try
            {
                if (InRecDefn(dataManager, record)) return known[record] = true;
                if (InRecDefn(dataManager, "PSRECDEFN"))
                {
                    Debug.Log($"ProjectSync: {record} isn't in this database (PSRECDEFN doesn't list it); it isn't read");
                    return known[record] = false;
                }
                Debug.Log($"ProjectSync: PSRECDEFN gave no row for {record}, nor for itself; {record} is read as if listed");
            }
            catch (Exception ex)
            {
                ask = false;
                Debug.Log($"ProjectSync: looking {record} up in PSRECDEFN failed; it is read as if listed: {ex}");
            }
            return true;
        }

        private static bool InRecDefn(IDataManager dataManager, string record) =>
            DefinitionVersions.RowExists(dataManager, "PSRECDEFN", new[] { "RECNAME" }, new[] { record });

        /// <summary><see cref="Listed"/>, for a table whose content goes in files: one that isn't there is given by <see cref="TakeWarnings"/>.</summary>
        public static bool ListedForFiles(IDataManager dataManager, string record)
        {
            if (Listed(dataManager, record)) return true;
            Connections.GetOrCreateValue(dataManager).LeftOut.TryAdd(record, false);
            return false;
        }

        /// <summary>
        /// A warning for each table that <see cref="ListedForFiles"/> found missing, once for each connection. Only for a
        /// caller that shows them with the files it writes.
        /// </summary>
        public static IReadOnlyList<string> TakeWarnings(IDataManager dataManager)
        {
            var leftOut = Connections.GetOrCreateValue(dataManager).LeftOut;
            return leftOut.Keys.OrderBy(record => record, StringComparer.Ordinal).Where(record => leftOut.TryUpdate(record, true, false))
                .Select(record => $"{record} isn't in this database (PeopleTools release); its content isn't in the files.").ToList();
        }

        /// <summary>
        /// Looks <paramref name="records"/> up with one query, for the records that have <paramref name="field"/>. It only finds
        /// records that are there: <see cref="Listed"/> asks about each of the others, and about all of them when the query fails.
        /// </summary>
        public static void LookUp(IDataManager dataManager, IEnumerable<string> records, string field)
        {
            var known = Connections.GetOrCreateValue(dataManager).Listed;
            var wanted = records.Where(record => !known.ContainsKey(record)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (wanted.Count == 0) return;
            try
            {
                foreach (var (record, _) in dataManager.GetRecordsWithField(field) ?? new())
                    if (wanted.Contains(record)) known[record] = true;
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectSync: looking up the records with {field} failed: {ex}");
            }
        }
    }
}
