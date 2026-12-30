using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.LiveProject;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// SQL objects (SQLTYPE 0) as <c>sql/&lt;NAME&gt;.sql</c>, laid out by <see cref="Shared.SQL.SqlTextFormatter"/>
    /// (as Format SQL shows it; view and App Engine SQL too), so every reader sees one layout. Other variants get suffixes:
    /// a non-GBL market adds <c>.&lt;MKT&gt;</c>, a platform-specific one adds <c>.&lt;PLATFORM&gt;</c>,
    /// e.g. <c>sql/MY_SQL.ORACLE.sql</c>. View text (SQLTYPE 2) belongs with its record and
    /// App Engine statements (SQLTYPE 1) with their program, so they're left to those handlers.
    /// </summary>
    public sealed class SqlSyncHandler : IProjectSyncHandler
    {
        private const string SqlObjectType = "0";

        public string Kind => "SQL";

        public bool CanHandle(LiveProjectItem item) =>
            item.ObjectType == ProjectObjectType.Sql && SqlId(item).Length > 0 && SqlType(item) == SqlObjectType;

        public SyncSubject Subject(LiveProjectItem item) =>
            SyncSubject.Definition(DefinitionOwnerType.Sql, SqlId(item));

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager) =>
            ExportSql(SqlId(item), dataManager);

        /// <summary>A SQL object's files by name; empty if it doesn't exist.</summary>
        internal static IReadOnlyList<SyncFile> ExportSql(string sqlId, IDataManager dataManager)
        {
            var files = new List<SyncFile>();
            foreach (var variant in dataManager.GetSqlDefinitionVariants(sqlId, SqlObjectType))
                files.Add(new SyncFile(SyncPaths.Path("sql", VariantFileName(new[] { sqlId }, variant)), Shared.SQL.SqlTextFormatter.TryFormat(variant.Text)));
            return files;
        }

        /// <summary>
        /// <c>NAME[.MKT][.PLATFORM].sql</c>: market suffix unless GBL, platform suffix unless generic. A finished name
        /// (<see cref="SyncPaths.Joined"/>); <paramref name="name"/> is the values before the suffixes.
        /// </summary>
        internal static string VariantFileName(IEnumerable<string> name, SqlDefinitionVariant variant, string extension = ".sql")
        {
            var parts = name.ToList();
            string market = variant.Market.Trim();
            if (market.Length > 0 && !market.Equals("GBL", StringComparison.OrdinalIgnoreCase)) parts.Add(market);
            if (!variant.IsGenericPlatform) parts.Add(PlatformName(variant.DbType));
            return SyncPaths.Joined(parts, extension);
        }

        private static string SqlId(LiveProjectItem item) =>
            item.Keys.FirstOrDefault(k => k.ClassId == (int)PSCLASSID.SQL).Value?.Trim() ?? string.Empty;

        /// <summary>The SQLTYPE key; a SQL item without one is taken to be a SQL object.</summary>
        private static string SqlType(LiveProjectItem item)
        {
            var key = item.Keys.FirstOrDefault(k => k.ClassId == (int)PSCLASSID.SQLTYPE);
            string value = key.Value?.Trim() ?? string.Empty;
            return key.ClassId == 0 || value.Length == 0 ? SqlObjectType : value;
        }

        /// <summary>PSSQLTEXTDEFN.DBTYPE codes.</summary>
        public static string PlatformName(string dbType) => dbType.Trim() switch
        {
            "0" => "SQLBASE",
            "1" => "DB2",
            "2" => "ORACLE",
            "3" => "INFORMIX",
            "4" => "DB2UNIX",
            "5" => "ALLBASE",
            "6" => "SYBASE",
            "7" => "MSSQL",
            "8" => "DB2400",
            var other => "DBTYPE" + other,
        };
    }
}
