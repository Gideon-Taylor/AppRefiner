using AppRefiner.Database;
using AppRefiner.ProjectSync.Import;
using System.Data;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// A definition's rows of one of its tables, read by key for its file. A read that comes back as long as its limit may
    /// have been cut (the SQL proxy returns at most <see cref="ImportProbe.RowCap"/> rows of a query, whatever is asked
    /// for), and a file made from part of a definition's rows reads as the whole definition: so the read throws, sync
    /// reports the definition as failed, and nothing is written for it. As <see cref="RecordSyncHandler.ReadOwn"/> does.
    /// </summary>
    internal static class OwnRows
    {
        /// <summary>The most rows read of one table for one definition: what one query returns through the SQL proxy.</summary>
        public const int Limit = ImportProbe.RowCap;

        /// <summary>The rows of <paramref name="table"/> with these key values. Throws when there are <paramref name="limit"/> or more.</summary>
        public static DataTable Read(IDataManager dataManager, string table, IReadOnlyList<string> keyColumns, IReadOnlyList<string> keyValues, int limit = Limit)
        {
            DataTable rows = dataManager.QueryRecordRows(table, string.Empty, keyColumns, keyValues, limit);
            if (rows.Rows.Count >= limit) throw new InvalidOperationException(TooMany(keyValues, table, limit));
            return rows;
        }

        /// <summary>
        /// The rows of <paramref name="table"/> with these key values, however many: through the SQL proxy in ranges of
        /// <paramref name="pageColumn"/> when one query doesn't return them all
        /// (<see cref="SqlProxyDataManager.QueryRecordRowsWhole"/>, which throws when it can't), and on a direct connection
        /// in one read of at most <paramref name="directLimit"/> rows, which throws when it is that long.
        /// </summary>
        public static DataTable Whole(IDataManager dataManager, string table, IReadOnlyList<string> keyColumns, IReadOnlyList<string> keyValues,
            string pageColumn, bool numericPage, int directLimit) =>
            dataManager is SqlProxyDataManager proxy
                ? proxy.QueryRecordRowsWhole(table, keyColumns, keyValues, pageColumn, numericPage)
                : Read(dataManager, table, keyColumns, keyValues, directLimit);

        public static string TooMany(IReadOnlyList<string> keyValues, string table, int limit) =>
            $"{string.Join(".", keyValues.Select(v => v.Trim()).Where(v => v.Length > 0))} has {limit} or more {table} rows, more than AppRefiner reads: " +
            "its file would be missing some of them, so it isn't written";
    }
}
