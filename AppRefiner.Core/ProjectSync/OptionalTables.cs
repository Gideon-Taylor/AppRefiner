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
        private static readonly ConditionalWeakTable<IDataManager, ConcurrentDictionary<string, bool>> Known = new();

        /// <summary>
        /// False when PSRECDEFN doesn't list <paramref name="record"/> (a record name): the database doesn't have the table,
        /// so it holds nothing and isn't to be read. True when PSRECDEFN itself can't be read: the table is tried, and its
        /// own failure is the one reported.
        /// </summary>
        public static bool Listed(IDataManager dataManager, string record)
        {
            var known = Known.GetValue(dataManager, _ => new(StringComparer.OrdinalIgnoreCase));
            // No lock over the read: two threads that ask at once both read, and get the same answer.
            if (known.TryGetValue(record, out bool listed)) return listed;
            try
            {
                listed = DefinitionVersions.RowExists(dataManager, "PSRECDEFN", new[] { "RECNAME" }, new[] { record });
                if (!listed) Debug.Log($"ProjectSync: {record} isn't in this database (PSRECDEFN doesn't list it); it isn't read");
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectSync: looking {record} up in PSRECDEFN failed; it is read as if listed: {ex}");
                listed = true;
            }
            return known[record] = listed;
        }
    }
}
