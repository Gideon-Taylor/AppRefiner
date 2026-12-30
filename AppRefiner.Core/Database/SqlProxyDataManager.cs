using AppRefiner.Database.Models;
using AppRefiner.Database.SqlProxy;
using AppRefiner.Database.SqlProxyQueries;
using AppRefiner.ProjectSync.Catalog;
using AppRefiner.ProjectSync.Import;
using PeopleCodeTypeInfo.Contracts;
using PeopleCodeTypeInfo.Types;
using System.Data;
using System.Text;
using System.Text.RegularExpressions;

namespace AppRefiner.Database
{
    /// <summary>
    /// IDataManager over App Designer SAM via static Meta-SQL and <see cref="SqlProxyDbConnection"/>.
    /// </summary>
    public sealed class SqlProxyDataManager : IDataManager
    {
        private const int MultiChunkMaxRows = 10000;

        /// <summary>
        /// PeopleCode flavors covered by OpenTargetType.NonClassPeopleCode in Oracle's combined query.
        /// </summary>
        private static readonly OpenTargetType[] NonClassPeopleCodeFlavors =
        {
            OpenTargetType.PagePeopleCode,
            OpenTargetType.ComponentPeopleCode,
            OpenTargetType.ComponentRecordPeopleCode,
            OpenTargetType.ComponentRecFieldPeopleCode,
            OpenTargetType.RecordFieldPeopleCode,
            OpenTargetType.MenuPeopleCode,
            OpenTargetType.AppEnginePeopleCode,
            OpenTargetType.ComponentInterfacePeopleCode,
            OpenTargetType.MessagePeopleCode,
        };

        private readonly SqlProxyDbConnection connection;
        private readonly AppClassCatalogCache appClassCache = new();
        private Dictionary<string, RecordFieldCache> recordFieldCache = new();

        /// <summary>
        /// Component interface definitions by upper-cased name; each is valid for its PSBCDEFN.VERSION.
        /// </summary>
        private readonly ComponentInterfaceCache compIntfcCache = new();

        /// <summary>
        /// Creates a manager that owns <paramref name="connection"/>.
        /// </summary>
        public SqlProxyDataManager(SqlProxyDbConnection connection)
        {
            this.connection = connection ?? throw new ArgumentNullException(nameof(connection));
        }

        /// <summary>
        /// Gets the underlying database connection
        /// </summary>
        public IDbConnection Connection => connection;

        /// <summary>
        /// Gets whether the manager is connected
        /// </summary>
        public bool IsConnected => connection.State == ConnectionState.Open;

        public string? LastConnectionError { get; private set; }

        /// <summary>
        /// Connect to the database (attach SAM proxy and Ping). No schema ALTER — session is App Designer's.
        /// </summary>
        public bool Connect()
        {
            try
            {
                LastConnectionError = null;
                if (connection.State != ConnectionState.Open)
                {
                    connection.Open();
                    ClearRecordFieldCache();
                    appClassCache.Clear();
                    compIntfcCache.Clear();
                }
                return true;
            }
            catch (Exception ex)
            {
                LastConnectionError = ex.Message;
                Debug.LogError($"SqlProxyDataManager connect failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Disconnect from the database
        /// </summary>
        public void Disconnect()
        {
            if (connection.State != ConnectionState.Closed)
            {
                connection.Close();
            }
            ClearRecordFieldCache();
            appClassCache.Clear();
            compIntfcCache.Clear();
        }

        public void Dispose()
        {
            Disconnect();
            connection.Dispose();
        }

        public void ClearRecordFieldCache() => recordFieldCache.Clear();

        public void InvalidateAppClassCache(string? appClassPath = null) =>
            appClassCache.Invalidate(appClassPath);

        private void EnsureConnected()
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }
        }

        /// <summary>
        /// Execute static Meta-SQL with ordered positional binds (not Dictionary rewrite).
        /// </summary>
        /// <param name="asked">
        /// Result columns that show a row to be real, for a query with number columns: a key column and the value bound to it,
        /// or a column and null when no real row has it blank (<see cref="DropNoMatchRow"/>).
        /// </param>
        private DataTable Query(string sql, IReadOnlyList<SqlProxyBind>? binds = null, int? maxRows = null, params (string Column, string? Value)[] asked)
        {
            EnsureConnected();
            return DropNoMatchRow(DropBlankRows(connection.ExecuteQuery(sql, binds ?? Array.Empty<SqlProxyBind>(), maxRows)), asked);
        }

        /// <summary>A query for the rows whose <paramref name="keyColumn"/>, which is in the result, is <paramref name="key"/>: its only bind.</summary>
        private DataTable QueryByKey(string sql, string keyColumn, string key, int? maxRows = null) =>
            Query(sql, new[] { S(key) }, maxRows, (keyColumn, key));

        /// <summary>
        /// The proxy can hand back one row with every column empty when a query matches nothing
        /// (seen with SELECT * on PSOPRHDLR, PSPRSMATTR...). No real row has every column blank
        /// (keys never are), so such rows are removed and "no rows" means not found again.
        /// </summary>
        private static DataTable DropBlankRows(DataTable table)
        {
            for (int i = table.Rows.Count - 1; i >= 0; i--)
            {
                bool blank = table.Rows[i].ItemArray.All(v => v is null or DBNull || (v is string s && s.Trim().Length == 0));
                if (blank) table.Rows.RemoveAt(i);
            }
            return table;
        }

        /// <summary>
        /// The row for a query that matches nothing can also have zeros, in its number columns. A result's only row is removed
        /// when none of the <paramref name="asked"/> columns has a value (each is blank or 0) and at least one of them can't be
        /// so in a row that matched: it is blank and a value was asked for, or it is 0 and another number was. The other
        /// columns don't count, a row with any of its keys is kept, and so is one whose keys were asked for as blank or 0 or
        /// aren't in the result.
        /// </summary>
        private static DataTable DropNoMatchRow(DataTable table, IReadOnlyList<(string Column, string? Value)> asked)
        {
            if (table.Rows.Count != 1) return table;
            static bool Zero(string text) => decimal.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out decimal number) && number == 0;
            bool noMatch = false;
            foreach (var (column, value) in asked)
            {
                if (!table.Columns.Contains(column)) continue;
                string stored = Convert.ToString(table.Rows[0][column], System.Globalization.CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
                string? wanted = value?.Trim();
                if (stored.Length > 0 && !Zero(stored)) return table;
                noMatch |= stored.Length == 0 ? wanted?.Length != 0 : wanted?.Length > 0 && !Zero(wanted);
            }
            if (noMatch) table.Rows.RemoveAt(0);
            return table;
        }

        private static SqlProxyBind S(string? value) => SqlProxyBind.FromObject(value ?? string.Empty);
        private static SqlProxyBind I(int value) => SqlProxyBind.FromObject(value);

        /// <summary>
        /// Builds 14 ordered binds alternating I(objId), S(objVal) for 7 program field pairs.
        /// </summary>
        private static List<SqlProxyBind> BuildProgramFieldBinds(
            IReadOnlyList<Tuple<int, string>> programFields,
            string defaultObjVal = " ")
        {
            var binds = new List<SqlProxyBind>(14);
            for (int i = 0; i < 7; i++)
            {
                int objId = i < programFields.Count ? programFields[i].Item1 : 0;
                string objVal = i < programFields.Count ? programFields[i].Item2 : defaultObjVal;
                binds.Add(I(objId));
                binds.Add(S(objVal));
            }
            return binds;
        }

        public string GetToolsVersion()
        {
            DataTable result = Query(SqlProxyQueryCatalog.GetToolsVersion);
            if (result.Rows.Count == 0)
            {
                return string.Empty;
            }
            return result.Rows[0][0]?.ToString() ?? string.Empty;
        }

        public List<SqlDefinitionVariant> GetSqlDefinitionVariants(string sqlId, string sqlType)
        {
            DataTable result = Query(
                SqlProxyQueryCatalog.GetSqlDefinitionVariants,
                new[] { S(sqlId), S(sqlType) },
                MultiChunkMaxRows,
                ("MARKET", null), ("SQLTEXT", null));
            return SqlDefinitionVariant.Assemble(result);
        }

        public string? GetDefinitionLastUpdOprid(DefinitionOwnerType type, string name)
        {
            string sql = type switch
            {
                DefinitionOwnerType.Sql => SqlProxyQueryCatalog.GetDefinitionLastUpdOpridSql,
                DefinitionOwnerType.Html => SqlProxyQueryCatalog.GetDefinitionLastUpdOpridHtml,
                DefinitionOwnerType.Record => SqlProxyQueryCatalog.GetDefinitionLastUpdOpridRecord,
                DefinitionOwnerType.Field => SqlProxyQueryCatalog.GetDefinitionLastUpdOpridField,
                DefinitionOwnerType.Role => SqlProxyQueryCatalog.GetDefinitionLastUpdOpridRole,
                DefinitionOwnerType.PermissionList => SqlProxyQueryCatalog.GetDefinitionLastUpdOpridPermissionList,
                DefinitionOwnerType.AppEngine => SqlProxyQueryCatalog.GetDefinitionLastUpdOpridAppEngine,
                _ => throw new ArgumentOutOfRangeException(nameof(type)),
            };
            DataTable result = Query(sql, new[] { S(name) }, 1);
            return result.Rows.Count == 0 ? null : result.Rows[0]["LASTUPDOPRID"]?.ToString()?.Trim();
        }

        public string? GetPeopleCodeLastUpdOprid(IReadOnlyList<Tuple<int, string>> programFields)
        {
            DataTable result = Query(
                SqlProxyQueryCatalog.GetPeopleCodeLastUpdOprid,
                BuildProgramFieldBinds(programFields, defaultObjVal: " "),
                1);
            return result.Rows.Count == 0 ? null : result.Rows[0]["LASTUPDOPRID"]?.ToString()?.Trim();
        }

        public RecordDefinition? GetRecordDefinition(string recordName)
        {
            DataTable defn = QueryByKey(SqlProxyQueryCatalog.GetRecordDefinitionDefn, "RECNAME", recordName, 1);
            if (defn.Rows.Count == 0) return null;

            DataTable fields = QueryByKey(SqlProxyQueryCatalog.GetRecordDefinitionFields, "RECNAME", recordName, MultiChunkMaxRows);
            DataTable fieldTypes = Query(SqlProxyQueryCatalog.GetRecordDefinitionFieldTypes, new[] { S(recordName) }, MultiChunkMaxRows, ("FIELDNAME", null));
            DataTable indexes = QueryByKey(SqlProxyQueryCatalog.GetRecordDefinitionIndexes, "RECNAME", recordName, MultiChunkMaxRows);
            DataTable keys = QueryByKey(SqlProxyQueryCatalog.GetRecordDefinitionKeys, "RECNAME", recordName, MultiChunkMaxRows);
            DataTable peopleCode = Query(SqlProxyQueryCatalog.GetRecordDefinitionPeopleCode, new[] { S(recordName) }, MultiChunkMaxRows);
            return RecordDefinition.Assemble(defn, fields, fieldTypes, indexes, keys, peopleCode);
        }

        /// <summary>
        /// A record with its fields and their types and nothing else of it (no indexes, keys or PeopleCode): three of
        /// <see cref="GetRecordDefinition"/>'s six queries. Null when there's no such record.
        /// </summary>
        public RecordDefinition? GetRecordFields(string recordName, CancellationToken cancellation = default)
        {
            DataTable defn = QueryByKey(SqlProxyQueryCatalog.GetRecordDefinitionDefn, "RECNAME", recordName, 1);
            if (defn.Rows.Count == 0) return null;

            cancellation.ThrowIfCancellationRequested();
            DataTable fields = QueryByKey(SqlProxyQueryCatalog.GetRecordDefinitionFields, "RECNAME", recordName, MultiChunkMaxRows);
            cancellation.ThrowIfCancellationRequested();
            DataTable fieldTypes = Query(SqlProxyQueryCatalog.GetRecordDefinitionFieldTypes, new[] { S(recordName) }, MultiChunkMaxRows, ("FIELDNAME", null));
            return RecordDefinition.Assemble(defn, fields, fieldTypes, new DataTable(), new DataTable(), new DataTable());
        }

        public FieldDefinition? GetFieldDefinition(string fieldName)
        {
            DataTable defn = QueryByKey(SqlProxyQueryCatalog.GetFieldDefinitionDefn, "FIELDNAME", fieldName, 1);
            if (defn.Rows.Count == 0) return null;

            DataTable labels = QueryByKey(SqlProxyQueryCatalog.GetFieldDefinitionLabels, "FIELDNAME", fieldName, MultiChunkMaxRows);
            DataTable translates = Query(SqlProxyQueryCatalog.GetFieldDefinitionTranslates, new[] { S(fieldName) }, MultiChunkMaxRows);
            return FieldDefinition.Assemble(defn, labels, translates);
        }

        public RoleDefinition? GetRoleDefinition(string roleName)
        {
            DataTable defn = QueryByKey(SqlProxyQueryCatalog.GetRoleDefinitionDefn, "ROLENAME", roleName, 1);
            if (defn.Rows.Count == 0) return null;

            DataTable classes = Query(SqlProxyQueryCatalog.GetRoleDefinitionClasses, new[] { S(roleName) }, MultiChunkMaxRows);
            return RoleDefinition.Assemble(defn, classes);
        }

        public PermissionListDefinition? GetPermissionListDefinition(string classId)
        {
            DataTable defn = QueryByKey(SqlProxyQueryCatalog.GetPermissionListDefinitionDefn, "CLASSID", classId, 1);
            if (defn.Rows.Count == 0) return null;

            // A delivered list can have more grants than one query returns: each table is read whole, in ranges when it must be.
            DataTable Grants(string sql, string table, string pageColumn, string order) =>
                WholeRows(QueryByKey(sql, "CLASSID", classId, ImportProbe.RowCap), table, new[] { "CLASSID" }, new[] { classId }, pageColumn, false, order);
            DataTable items = Grants(SqlProxyQueryCatalog.GetPermissionListDefinitionItems, "PSAUTHITEM", "MENUNAME", "MENUNAME, BARNAME, BARITEMNAME, PNLITEMNAME");
            DataTable serviceOperations = Grants(SqlProxyQueryCatalog.GetPermissionListDefinitionServiceOperations, "PSAUTHWS", "IB_OPERATIONNAME", "IB_OPERATIONNAME");
            DataTable componentInterfaces = Grants(SqlProxyQueryCatalog.GetPermissionListDefinitionComponentInterfaces, "PSAUTHBUSCOMP", "BCNAME", "BCNAME, BCMETHOD");
            return PermissionListDefinition.Assemble(defn, items, serviceOperations, componentInterfaces);
        }

        /// <summary>
        /// A record's rows by key, all of them: <see cref="QueryRecordRows"/> when that is fewer than the proxy returns of one
        /// query (<see cref="ImportProbe.RowCap"/>), else in ranges of <paramref name="pageColumn"/> (see <see cref="WholeRows"/>).
        /// A blank key value is bound as one space, as it is stored. Throws when the rows can't be read whole.
        /// </summary>
        public DataTable QueryRecordRowsWhole(string recName, IReadOnlyList<string> keyColumns, IReadOnlyList<string> keyValues, string pageColumn, bool numericPage)
        {
            var values = keyValues.Select(v => v.Trim().Length == 0 ? " " : v).ToList();
            return WholeRows(QueryRecordRows(recName, string.Empty, keyColumns, values, ImportProbe.RowCap), recName, keyColumns, values, pageColumn, numericPage, pageColumn);
        }

        /// <summary>
        /// <paramref name="first"/> when it is shorter than the proxy's row limit: it is whole. Else the table's rows with
        /// these key values are counted and read again in ranges of <paramref name="pageColumn"/>, each in
        /// <paramref name="order"/> (which starts with the page column): a full range's last value may be cut, so its rows
        /// are left out and the next range starts at it. The read fails, and nothing is returned, when 10,000 rows or more
        /// have one value, when a value turns up in two ranges (the database sorts in another order than it compares), or
        /// when the rows read aren't as many as were counted. Names are fixed literals of the callers; values are bound.
        /// </summary>
        private DataTable WholeRows(DataTable first, string recName, IReadOnlyList<string> keyColumns, IReadOnlyList<string> keyValues,
            string pageColumn, bool numericPage, string order)
        {
            const int cap = ImportProbe.RowCap;
            if (first.Rows.Count < cap) return first;
            GenericDefinitionReader.RequireSafe(keyColumns.Append(recName).Append(pageColumn).ToArray());
            string owner = string.Join(".", keyValues.Select(v => v.Trim()).Where(v => v.Length > 0));
            string where = string.Join(" AND ", keyColumns.Select((column, i) => $"{column} = :{i + 1}"));
            var asked = keyColumns.Select((column, i) => (column, (string?)keyValues[i])).ToArray();
            static string Text(object? value) => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
            InvalidOperationException NotWhole(string why) =>
                new($"{owner} has {cap:N0} or more {recName} rows, more than one query returns, and they couldn't be read in ranges of {pageColumn}: {why}. Nothing is written for it.");

            DataTable counted = Query($"SELECT COUNT(*) AS DEFN_COUNT FROM %Table({recName}) WHERE {where}", keyValues.Select(S).ToList(), 1);
            if (counted.Rows.Count == 0 || !decimal.TryParse(Text(counted.Rows[0][0]), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out decimal count))
                throw NotWhole("its rows couldn't be counted");

            DataTable all = first.Clone();
            var done = new HashSet<string>(StringComparer.Ordinal);
            string? from = null;
            for (int range = 0; ; range++)
            {
                if (range > count + 2) throw NotWhole("the ranges didn't come to an end");
                var binds = keyValues.Select(S).ToList();
                string lower = string.Empty;
                if (from != null)
                {
                    if (!numericPage) binds.Add(S(from.Length == 0 ? " " : from));
                    else if (decimal.TryParse(from, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out decimal number)
                             && number == decimal.Truncate(number) && number >= int.MinValue && number <= int.MaxValue)
                        binds.Add(I((int)number));
                    else throw NotWhole($"'{from}' isn't a whole number");
                    lower = $" AND {pageColumn} >= :{binds.Count}";
                }
                DataTable rows = Query($"SELECT * FROM %Table({recName}) WHERE {where}{lower} ORDER BY {order}", binds, cap, asked);
                if (!rows.Columns.Contains(pageColumn)) throw NotWhole("the rows have no such column");
                bool full = rows.Rows.Count >= cap;
                string? last = full ? Text(rows.Rows[rows.Rows.Count - 1][pageColumn]) : null;
                var here = new HashSet<string>(StringComparer.Ordinal);
                foreach (DataRow row in rows.Rows)
                {
                    string value = Text(row[pageColumn]);
                    if (full && value == last) continue; // read again at the start of the next range, where it is whole
                    if (done.Contains(value)) throw NotWhole($"{pageColumn} '{value}' came back in two ranges");
                    here.Add(value);
                    all.ImportRow(row);
                }
                if (full && here.Count == 0) throw NotWhole($"{cap:N0} or more of them have {pageColumn} '{last}'");
                done.UnionWith(here);
                if (!full) break;
                from = last;
            }
            if (all.Rows.Count != (int)count) throw NotWhole($"{all.Rows.Count:N0} rows were read where {count:N0} were counted");
            return all;
        }

        public AppEngineDefinition? GetAppEngineDefinition(string aeId)
        {
            // A read as long as the proxy's limit may be cut: the program isn't built from part of its rows.
            DataTable Run(string sql, int maxRows = MultiChunkMaxRows)
            {
                DataTable rows = QueryByKey(sql, "AE_APPLID", aeId, maxRows);
                if (maxRows > 1 && rows.Rows.Count >= maxRows)
                    throw new InvalidOperationException($"{aeId} has {maxRows} or more {System.Text.RegularExpressions.Regex.Match(sql, @"%Table\((\w+)\)").Groups[1].Value} rows, more than AppRefiner reads");
                return rows;
            }

            DataTable defn = Run(SqlProxyQueryCatalog.GetAppEngineDefinitionDefn, 1);
            if (defn.Rows.Count == 0) return null;

            return AppEngineDefinition.Assemble(defn,
                Run(SqlProxyQueryCatalog.GetAppEngineDefinitionState),
                Run(SqlProxyQueryCatalog.GetAppEngineDefinitionTempTables),
                Run(SqlProxyQueryCatalog.GetAppEngineDefinitionSections),
                GetRecordsWithField("AE_APPLID").Any(r => r.RecName.Equals("PSAESECTDTLDEFN", StringComparison.OrdinalIgnoreCase))
                    ? Run(SqlProxyQueryCatalog.GetAppEngineDefinitionSectionDetails)
                    : new DataTable(),
                Run(SqlProxyQueryCatalog.GetAppEngineDefinitionSteps),
                Run(SqlProxyQueryCatalog.GetAppEngineDefinitionActions),
                QueryByKey(SqlProxyQueryCatalog.GetAppEngineDefinitionPeopleCode, "OBJECTVALUE1", aeId, MultiChunkMaxRows));
        }

        public List<(string RecName, string SqlTableName)> GetRecordsWithField(string fieldName)
        {
            DataTable result = Query(SqlProxyQueryCatalog.GetRecordsWithField, new[] { S(fieldName) }, MultiChunkMaxRows);
            return result.Rows.Cast<DataRow>()
                .Select(r => (r["RECNAME"]?.ToString()?.Trim() ?? string.Empty, r["SQLTABLENAME"]?.ToString()?.Trim() ?? string.Empty))
                .ToList();
        }

        public List<(string Name, string DbName)> GetTablespaces()
        {
            DataTable result = Query(SqlProxyQueryCatalog.GetTablespaces, null, MultiChunkMaxRows);
            return result.Rows.Cast<DataRow>()
                .Select(r => (r["DDLSPACENAME"]?.ToString()?.Trim() ?? string.Empty, r["DBNAME"]?.ToString()?.Trim() ?? string.Empty))
                .ToList();
        }

        public List<(string Field, string Event)> GetRecordFieldPrograms(string record, string? field, int maxRows)
        {
            DataTable result = field == null
                ? Query(SqlProxyQueryCatalog.GetRecordFieldPrograms, new[] { S(record) }, Math.Max(1, maxRows))
                : Query(SqlProxyQueryCatalog.GetRecordFieldProgramsForField, new[] { S(record), S(field) }, Math.Max(1, maxRows));
            return result.Rows.Cast<DataRow>()
                .Where(r => (r["OBJECTVALUE2"]?.ToString()?.Trim() ?? string.Empty).Length > 0) // the proxy's blank row for none
                .Select(r => (r["OBJECTVALUE2"]?.ToString()?.Trim() ?? string.Empty, r["OBJECTVALUE3"]?.ToString()?.Trim() ?? string.Empty))
                .ToList();
        }

        public DataTable QueryRecordRows(string recName, string sqlTableName, IReadOnlyList<string> keyColumns, IReadOnlyList<string> keyValues, int maxRows)
        {
            // Built from SqlProxyQueryCatalog.QueryRecordRowsTemplate: %Table resolves the table name.
            GenericDefinitionReader.RequireSafe(keyColumns.Append(recName).ToArray());
            string where = string.Join(" AND ", keyColumns.Select((column, i) => $"{column} = :{i + 1}"));
            string sql = SqlProxyQueryCatalog.QueryRecordRowsTemplate.Replace("{RECNAME}", recName).Replace("{WHERE}", where);
            return Query(sql, keyValues.Select(S).ToList(), maxRows, keyColumns.Select((column, i) => (column, (string?)keyValues[i])).ToArray());
        }

        public (int MaxVersion, DataTable Changed) GetDefinitionVersionChanges(string table, IReadOnlyList<string> keyColumns, int afterVersion, int maxRows)
        {
            // %Table resolves the record's table, as in QueryRecordRows. The proxy returns NULL as "".
            GenericDefinitionReader.RequireSafe(keyColumns.Append(table).ToArray());
            var max = Query($"SELECT MAX(VERSION) AS MAXVER FROM %Table({table})", null, 1);
            int maxVersion = max.Rows.Count > 0 && int.TryParse(max.Rows[0][0]?.ToString(), out int m) ? m : 0;
            if (afterVersion == int.MaxValue || maxVersion <= afterVersion)
                return (maxVersion, new DataTable());
            var changed = Query($"SELECT {string.Join(", ", keyColumns)} FROM %Table({table}) WHERE VERSION > :1",
                new[] { I(afterVersion) }, maxRows);
            return (maxVersion, changed);
        }

        public (int MaxSecond, DataTable Changed) GetDefinitionUpdateChanges(string table, IReadOnlyList<string> keyColumns, string updateColumn, int afterSecond, int maxRows)
        {
            // Platform-neutral meta-SQL: %DateTimeDiff gives the minutes between two date-times; x 60
            // keeps the units the same as the direct connections (seconds), just coarser.
            GenericDefinitionReader.RequireSafe(keyColumns.Append(table).Append(updateColumn).ToArray());
            const string epoch = "%DateTimeIn('2000-01-01-00.00.00.000000')";
            var max = Query($"SELECT %DateTimeDiff({epoch}, MAX({updateColumn})) AS MAXMIN FROM %Table({table})", null, 1);
            int maxSecond = max.Rows.Count > 0 && double.TryParse(max.Rows[0][0]?.ToString(),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double m) ? (int)Math.Floor(m) * 60 : 0;
            if (afterSecond == int.MaxValue || maxSecond <= afterSecond)
                return (maxSecond, new DataTable());
            var changed = Query($"SELECT {string.Join(", ", keyColumns)} FROM %Table({table}) WHERE %DateTimeDiff({epoch}, {updateColumn}) * 60 > :1",
                new[] { I(afterSecond) }, maxRows);
            return (maxSecond, changed);
        }

        // DEBUG-ONLY: source control experiment, used outside this repository. See docs/debug-only-code.md.
        /// <summary>
        /// The key values of a PeopleTools record's rows whose first key column starts with <paramref name="prefix"/>
        /// (LIKE, so _ and % in it match more: check again), at most the proxy's row limit. Upper-cased, as definition names are.
        /// </summary>
        public DataTable ListDefinitionKeys(string table, IReadOnlyList<string> keyColumns, string prefix)
        {
            GenericDefinitionReader.RequireSafe(keyColumns.Append(table).ToArray());
            string columns = string.Join(", ", keyColumns);
            return Query($"SELECT DISTINCT {columns} FROM %Table({table}) WHERE {keyColumns[0]} LIKE :1 ORDER BY {columns}",
                new[] { S(prefix.ToUpperInvariant() + "%") }, MultiChunkMaxRows,
                (keyColumns[0], prefix.Trim().Length > 0 ? prefix : null));
        }

        /// <summary>
        /// The query for a range of a catalog kind's rows: its key columns (a date through %DateOut, as YYYY-MM-DD), then
        /// its operator column if it has one, where from &lt;= page column &lt; to, in page column order. An end that is null
        /// is left out; <paramref name="fromExclusive"/> makes the lower end &gt;. A blank text value is bound as one space,
        /// and a numeric page column's value as a number. Every name must be a plain identifier.
        /// </summary>
        public static (string Sql, IReadOnlyList<SqlProxyBind> Binds) CatalogRangeQuery(CatalogKind kind, string? from, bool fromExclusive, string? to)
        {
            RequireCatalogNames(kind);
            string select = string.Join(", ", kind.KeyColumns.Select(c => kind.DateColumns.Contains(c) ? $"%DateOut({c}) AS {c}" : c));
            if (kind.OpridColumn != null) select += ", " + kind.OpridColumn;

            var where = new List<string>();
            var binds = new List<SqlProxyBind>();
            if (kind.Filter != null) where.Add(kind.Filter);
            void End(string? value, string comparison)
            {
                if (value == null) return;
                string text = value.Trim();
                if (!kind.NumericPage)
                    binds.Add(S(text.Length == 0 ? " " : text));
                else if (decimal.TryParse(text, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out decimal number)
                         && number == decimal.Truncate(number) && number >= int.MinValue && number <= int.MaxValue)
                    binds.Add(I((int)number));
                else
                    throw new ArgumentException($"'{value}' isn't a whole number, as {kind.PageColumn} is.");
                where.Add($"{kind.PageColumn} {comparison} :{binds.Count}");
            }
            End(from, fromExclusive ? ">" : ">=");
            End(to, "<");

            string condition = where.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", where);
            return ($"SELECT {select} FROM %Table({kind.Record}){condition} ORDER BY {kind.PageColumn}", binds);
        }

        /// <summary>The query for how many rows a catalog kind has, under its fixed filter.</summary>
        public static (string Sql, IReadOnlyList<SqlProxyBind> Binds) CatalogCountQuery(CatalogKind kind)
        {
            RequireCatalogNames(kind);
            return ($"SELECT COUNT(*) AS DEFN_COUNT FROM %Table({kind.Record}){(kind.Filter == null ? string.Empty : " WHERE " + kind.Filter)}", Array.Empty<SqlProxyBind>());
        }

        /// <summary>A catalog kind's names go into SQL text; its filter is a fixed literal of the kinds table.</summary>
        private static void RequireCatalogNames(CatalogKind kind) =>
            GenericDefinitionReader.RequireSafe(kind.KeyColumns.Concat(kind.DateColumns).Append(kind.Record).Append(kind.PageColumn)
                .Concat(kind.OpridColumn == null ? Array.Empty<string>() : new[] { kind.OpridColumn }).ToArray());

        /// <summary>
        /// A range of a catalog kind's rows (<see cref="CatalogRangeQuery"/>), at most the proxy's row limit
        /// (<see cref="ImportProbe.RowCap"/>): a result that long may have been cut off.
        /// </summary>
        public DataTable ListCatalogRange(CatalogKind kind, string? from, bool fromExclusive, string? to)
        {
            var (sql, binds) = CatalogRangeQuery(kind, from, fromExclusive, to);
            return Query(sql, binds, ImportProbe.RowCap);
        }

        /// <summary>How many rows a catalog kind has, under its fixed filter. Throws when the count can't be read.</summary>
        public int CountCatalog(CatalogKind kind)
        {
            var (sql, binds) = CatalogCountQuery(kind);
            DataTable result = Query(sql, binds, 1);
            string text = result.Rows.Count == 0 ? string.Empty : Convert.ToString(result.Rows[0][0], System.Globalization.CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
            return decimal.TryParse(text, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out decimal rows)
                ? (int)rows
                : throw new InvalidOperationException($"Counting {kind.Record} returned '{text}'.");
        }

        public string GetSqlDefinition(string objectName)
        {
            DataTable result = Query(
                SqlProxyQueryCatalog.GetSqlDefinition,
                new[] { S(objectName) },
                MultiChunkMaxRows);

            if (result.Rows.Count == 0)
            {
                return string.Empty;
            }

            StringBuilder sqlDef = new();
            foreach (DataRow row in result.Rows)
            {
                sqlDef.Append(row["SQLTEXT"]);
            }

            return sqlDef.ToString();
        }

        public Dictionary<string, string> GetAllSqlDefinitions()
        {
            Dictionary<string, string> definitions = new();

            DataTable namesResult = Query(SqlProxyQueryCatalog.GetAllSqlDefinitionNames);

            foreach (DataRow row in namesResult.Rows)
            {
                string? objectName = row["SQLID"].ToString();
                if (objectName != null)
                {
                    string definition = GetSqlDefinition(objectName);
                    definitions[objectName] = definition;
                }
            }

            return definitions;
        }

        public HtmlDefinition GetHtmlDefinition(string objectName)
        {
            DataTable result = Query(
                SqlProxyQueryCatalog.GetHtmlDefinition,
                new[] { S(objectName) },
                MultiChunkMaxRows);

            if (result.Rows.Count == 0)
            {
                return new HtmlDefinition(string.Empty, 0);
            }

            StringBuilder htmlContent = new();
            foreach (DataRow row in result.Rows)
            {
                if (row["CONTDATA"] is byte[] blob)
                {
                    htmlContent.Append(Encoding.Unicode.GetString(blob));
                }
            }

            string content = htmlContent.ToString();

            int maxBindNumber = 0;
            Regex bindRegex = new(@"%Bind\(:(\d+)\)", RegexOptions.IgnoreCase);
            MatchCollection matches = bindRegex.Matches(content);

            foreach (Match match in matches)
            {
                if (match.Groups.Count > 1 && int.TryParse(match.Groups[1].Value, out int bindNumber))
                {
                    maxBindNumber = Math.Max(maxBindNumber, bindNumber);
                }
            }

            return new HtmlDefinition(content, maxBindNumber);
        }

        public Dictionary<string, HtmlDefinition> GetAllHtmlDefinitions()
        {
            Dictionary<string, HtmlDefinition> definitions = new();

            DataTable namesResult = Query(SqlProxyQueryCatalog.GetAllHtmlDefinitionNames);

            foreach (DataRow row in namesResult.Rows)
            {
                string? objectName = row["CONTNAME"].ToString();
                if (objectName != null)
                {
                    HtmlDefinition definition = GetHtmlDefinition(objectName);
                    definitions[objectName] = definition;
                }
            }

            return definitions;
        }

        public List<PeopleCodeItem> GetPeopleCodeItemMetadataForProject(string projectName)
        {
            List<PeopleCodeItem> results = new();

            DataTable projectItems = Query(
                SqlProxyQueryCatalog.GetPeopleCodeItemMetadataForProject,
                new[] { S(projectName) },
                null,
                ("OBJECTVALUE1", null));

            foreach (DataRow row in projectItems.Rows)
            {
                int objectType = Convert.ToInt32(row["OBJECTTYPE"]);

                ProjectItem projectItem = new(
                    objectType,
                    Convert.ToInt32(row["OBJECTID1"]), row["OBJECTVALUE1"]?.ToString() ?? " ",
                    Convert.ToInt32(row["OBJECTID2"]), row["OBJECTVALUE2"]?.ToString() ?? " ",
                    Convert.ToInt32(row["OBJECTID3"]), row["OBJECTVALUE3"]?.ToString() ?? " ",
                    Convert.ToInt32(row["OBJECTID4"]), row["OBJECTVALUE4"]?.ToString() ?? " "
                );

                string path = projectItem.BuildPath();

                if (!string.IsNullOrEmpty(path))
                {
                    List<Tuple<int, string>> programFields = projectItem.ToProgramFields();

                    PeopleCodeItem peopleCodeItem = new(
                        new int[] {
                            programFields[0].Item1, programFields[1].Item1, programFields[2].Item1,
                            programFields[3].Item1, programFields[4].Item1, programFields[5].Item1,
                            programFields[6].Item1
                        },
                        new string[] {
                            programFields[0].Item2, programFields[1].Item2, programFields[2].Item2,
                            programFields[3].Item2, programFields[4].Item2, programFields[5].Item2,
                            programFields[6].Item2
                        },
                        Array.Empty<byte>(),
                        new List<NameReference>()
                    );

                    results.Add(peopleCodeItem);
                }
            }

            return results;
        }

        public bool LoadPeopleCodeItemContent(PeopleCodeItem item)
        {
            List<Tuple<int, string>> programFields = new();
            for (int i = 0; i < item.ObjectIDs.Length; i++)
            {
                programFields.Add(new Tuple<int, string>(item.ObjectIDs[i], item.ObjectValues[i]));
            }

            List<SqlProxyBind> progBinds = BuildProgramFieldBinds(programFields, defaultObjVal: " ");

            DataTable programData = Query(
                SqlProxyQueryCatalog.LoadPeopleCodeItemContent,
                progBinds,
                MultiChunkMaxRows);

            List<byte[]> progTextParts = new();
            foreach (DataRow progRow in programData.Rows)
            {
                if (progRow["PROGTXT"] is byte[] blobData)
                {
                    progTextParts.Add(blobData);
                }
            }

            byte[] combinedProgramText = CombineBinaryData(progTextParts);
            if (combinedProgramText.Length == 0)
            {
                return false;
            }

            List<NameReference> nameReferences = GetNameReferencesForProgram(programFields);

            item.SetProgramText(combinedProgramText);
            item.SetNameReferences(nameReferences);

            return true;
        }

        public List<PeopleCodeItem> GetPeopleCodeItemsForProject(string projectName)
        {
            List<PeopleCodeItem> results = GetPeopleCodeItemMetadataForProject(projectName);

            foreach (var item in results)
            {
                LoadPeopleCodeItemContent(item);
            }

            return results;
        }

        private static byte[] CombineBinaryData(List<byte[]> byteArrays)
        {
            if (byteArrays == null || byteArrays.Count == 0)
                return Array.Empty<byte>();

            int totalLength = 0;
            foreach (byte[] array in byteArrays)
            {
                totalLength += array.Length;
            }

            byte[] result = new byte[totalLength];
            int offset = 0;

            foreach (byte[] array in byteArrays)
            {
                Buffer.BlockCopy(array, 0, result, offset, array.Length);
                offset += array.Length;
            }

            return result;
        }

        private List<NameReference> GetNameReferencesForProgram(List<Tuple<int, string>> programFields)
        {
            List<NameReference> nameReferences = new();

            List<SqlProxyBind> binds = BuildProgramFieldBinds(programFields, defaultObjVal: "");

            DataTable nameData = Query(
                SqlProxyQueryCatalog.GetNameReferencesForProgram,
                binds,
                null,
                ("NAMENUM", null), ("RECNAME", null), ("REFNAME", null));

            foreach (DataRow row in nameData.Rows)
            {
                int nameNum = Convert.ToInt32(row["NAMENUM"]);
                string recName = row["RECNAME"]?.ToString() ?? string.Empty;
                string refName = row["REFNAME"]?.ToString() ?? string.Empty;

                nameReferences.Add(new NameReference(nameNum, recName, refName));
            }

            return nameReferences;
        }

        public bool CheckAppClassExists(string appClassPath)
        {
            if (appClassCache.TryGetExists(appClassPath, out bool cachedExists))
            {
                return cachedExists;
            }

            // Source already resolved implies existence.
            if (appClassCache.TryGetSource(appClassPath, out string? cachedSource))
            {
                return cachedSource != null;
            }

            bool exists = CheckAppClassExistsUncached(appClassPath);
            appClassCache.SetExists(appClassPath, exists);
            return exists;
        }

        private bool CheckAppClassExistsUncached(string appClassPath)
        {
            string[] parts = appClassPath.Split(':');

            if (parts.Length < 2)
            {
                return false;
            }

            var binds = new List<SqlProxyBind>(14);

            for (int i = 0; i < 7; i++)
            {
                int objId = 0;
                string objVal = " ";

                if (i < parts.Length)
                {
                    if (i == parts.Length - 1)
                    {
                        objId = 107;
                        objVal = parts[i].ToUpper();
                    }
                    else
                    {
                        objId = 104 + i;
                        objVal = parts[i].ToUpper();
                    }
                }
                else if (i == parts.Length)
                {
                    objId = 12;
                    objVal = "ONEXECUTE";
                }

                binds.Add(I(objId));
                binds.Add(S(objVal));
            }

            DataTable result = Query(SqlProxyQueryCatalog.CheckAppClassExists, binds);

            if (result.Rows.Count > 0 && result.Rows[0][0] is string exists)
            {
                return exists == "Y";
            }

            // SAM may return non-string column types; accept any first-cell "Y"
            if (result.Rows.Count > 0)
            {
                return string.Equals(result.Rows[0][0]?.ToString(), "Y", StringComparison.Ordinal);
            }

            return false;
        }

        public string? GetAppClassSourceByPath(string appClassPath)
        {
            if (appClassCache.TryGetSource(appClassPath, out string? cachedSource))
            {
                return cachedSource;
            }

            // Known missing — skip the load.
            if (appClassCache.TryGetExists(appClassPath, out bool exists) && !exists)
            {
                return null;
            }

            string? source = LoadAppClassSourceUncached(appClassPath);
            appClassCache.SetSource(appClassPath, source);
            return source;
        }

        /// <summary>
        /// Loads and decodes app class source without a separate existence query.
        /// Empty/missing program yields null (caller caches the miss).
        /// </summary>
        private string? LoadAppClassSourceUncached(string appClassPath)
        {
            string[] parts = appClassPath.Split(':');
            if (parts.Length < 2)
            {
                return null;
            }

            List<Tuple<int, string>> programFields = new();

            for (int i = 0; i < parts.Length; i++)
            {
                int objId;
                string objVal = parts[i];

                if (i == parts.Length - 1)
                {
                    objId = 107;
                }
                else
                {
                    objId = 104 + i;
                }

                programFields.Add(new Tuple<int, string>(objId, objVal));
            }

            programFields.Add(new Tuple<int, string>(12, "OnExecute"));

            int[] objectIDs = new int[7];
            string[] objectValues = new string[7];

            for (int i = 0; i < 7; i++)
            {
                if (i < programFields.Count)
                {
                    objectIDs[i] = programFields[i].Item1;
                    objectValues[i] = programFields[i].Item2;
                }
                else
                {
                    objectIDs[i] = 0;
                    objectValues[i] = " ";
                }
            }

            PeopleCodeItem item = new(
                objectIDs,
                objectValues,
                Array.Empty<byte>(),
                new List<NameReference>()
            );

            if (LoadPeopleCodeItemContent(item))
            {
                string text = item.GetProgramTextAsString();
                return string.IsNullOrEmpty(text) ? null : text;
            }

            return null;
        }

        public List<OpenTarget> GetFunctionDefiningPrograms()
        {
            var results = new List<OpenTarget>();

            try
            {
                DataTable result = Query(SqlProxyQueryCatalog.GetFunctionDefiningPrograms);

                foreach (DataRow row in result.Rows)
                {
                    var objectPairs = new List<(PSCLASSID ObjectID, string ObjectValue)>();

                    for (int i = 0; i < 7; i++)
                    {
                        int objIdIndex = i * 2;
                        int objValueIndex = objIdIndex + 1;

                        if (!row.IsNull(objIdIndex) && !row.IsNull(objValueIndex))
                        {
                            var objectId = (PSCLASSID)Convert.ToInt32(row[objIdIndex]);
                            var objectValue = row[objValueIndex].ToString() ?? string.Empty;

                            if (objectId != PSCLASSID.NONE && !string.IsNullOrEmpty(objectValue))
                            {
                                objectPairs.Add((objectId, objectValue));
                            }
                        }
                    }

                    if (objectPairs.Count > 0)
                    {
                        var name = BuildProgramName(objectPairs);
                        results.Add(new OpenTarget(
                            OpenTargetType.UNKNOWN,
                            name,
                            "PeopleCode Program",
                            objectPairs
                        ));
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"Error getting function defining programs: {ex.Message}");
            }

            return results;
        }

        private static string BuildProgramName(List<(PSCLASSID ObjectID, string ObjectValue)> objectPairs)
        {
            var values = objectPairs.Where(o => o.ObjectID != PSCLASSID.NONE).Select(p => p.ObjectValue).Where(v => !string.IsNullOrEmpty(v));
            return string.Join(".", values);
        }

        public string? GetPeopleCodeProgram(OpenTarget openTarget)
        {
            try
            {
                var item = new PeopleCodeItem(
                    [.. openTarget.ObjectIDs.Select(a => (int)a)],
                    [.. openTarget.ObjectValues.Select(a => a ?? " ")],
                    Array.Empty<byte>(),
                    new List<NameReference>()
                );

                if (LoadPeopleCodeItemContent(item))
                {
                    return item.GetProgramTextAsString();
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"Error getting PeopleCode program: {ex.Message}");
            }

            return null;
        }

        public List<(PSCLASSID[] ObjectIds, string[] ObjectValues)> GetProgramObjectIds(string[] objectValues)
        {
            if (!IsConnected)
            {
                return new List<(PSCLASSID[] ObjectIds, string[] ObjectValues)>();
            }

            string[] paddedValues = new string[7];
            for (int i = 0; i < 7; i++)
            {
                paddedValues[i] = i < objectValues.Length && !string.IsNullOrEmpty(objectValues[i])
                    ? objectValues[i]
                    : " ";
            }

            var results = new List<(PSCLASSID[] ObjectIds, string[] ObjectValues)>();

            try
            {
                var binds = new List<SqlProxyBind>(7)
                {
                    S(paddedValues[0]),
                    S(paddedValues[1]),
                    S(paddedValues[2]),
                    S(paddedValues[3]),
                    S(paddedValues[4]),
                    S(paddedValues[5]),
                    S(paddedValues[6]),
                };

                DataTable result = Query(SqlProxyQueryCatalog.GetProgramObjectIds, binds, null,
                    paddedValues.Select((value, i) => ($"OBJECTVALUE{i + 1}", (string?)value)).ToArray());

                foreach (DataRow row in result.Rows)
                {
                    var objectIds = new PSCLASSID[7];
                    var objectVals = new string[7];

                    for (int i = 0; i < 7; i++)
                    {
                        objectIds[i] = (PSCLASSID)Convert.ToInt32(row[$"OBJECTID{i + 1}"]);
                        objectVals[i] = row[$"OBJECTVALUE{i + 1}"]?.ToString() ?? " ";
                    }

                    results.Add((objectIds, objectVals));
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"Error querying PSPCMPROG for object IDs: {ex.Message}");
            }

            return results;
        }

        public List<RecordFieldInfo>? GetRecordFields(string recordName)
        {
            EnsureConnected();

            recordName = recordName.ToUpper();

            int recordVersion = GetRecordVersion(recordName);
            if (recordVersion < 0)
            {
                return null;
            }

            if (recordFieldCache.TryGetValue(recordName, out RecordFieldCache? cache))
            {
                if (cache.Version == recordVersion)
                {
                    return cache.Fields;
                }
                recordFieldCache.Remove(recordName);
            }

            List<RecordFieldInfo>? fields = FetchRecordFieldsFromDb(recordName);
            if (fields != null && fields.Count > 0)
            {
                recordFieldCache[recordName] = new RecordFieldCache(recordName, recordVersion, fields);
            }

            return fields;
        }

        /// <summary>
        /// Gets the VERSION field value from PSRECDEFN for a specific record.
        /// </summary>
        /// <returns>Version number or -1 if record doesn't exist</returns>
        private int GetRecordVersion(string recordName)
        {
            try
            {
                DataTable result = QueryByKey(SqlProxyQueryCatalog.GetRecordFieldsRecExists, "RECNAME", recordName, 1);

                if (result.Rows.Count == 0)
                {
                    return -1;
                }

                return Convert.ToInt32(result.Rows[0]["VERSION"]);
            }
            catch (Exception)
            {
                return -1;
            }
        }

        /// <summary>
        /// Fetches record field information directly from the database.
        /// </summary>
        private List<RecordFieldInfo>? FetchRecordFieldsFromDb(string recordName)
        {
            try
            {
                DataTable result = Query(
                    SqlProxyQueryCatalog.GetRecordFields,
                    new[] { S(recordName) },
                    null,
                    ("FIELDNAME", null));

                if (result.Rows.Count == 0)
                {
                    return null;
                }

                List<RecordFieldInfo> fields = new();
                foreach (DataRow row in result.Rows)
                {
                    fields.Add(new RecordFieldInfo(
                        row["FIELDNAME"].ToString() ?? string.Empty,
                        Convert.ToInt32(row["FIELDNUM"]),
                        Convert.ToInt32(row["FIELDTYPE"]),
                        Convert.ToInt32(row["LENGTH"]),
                        Convert.ToInt32(row["DECIMALPOS"]),
                        Convert.ToInt32(row["USEEDIT"])
                    ));
                }
                return fields;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public IReadOnlyCollection<string> CachedComponentInterfaces => compIntfcCache.Names;

        public void InvalidateComponentInterface(string? ciName) => compIntfcCache.Invalidate(ciName);

        public CompIntfcDefinition? GetComponentInterface(string ciName)
        {
            EnsureConnected();

            // Failures propagate: a failed lookup must never read as "doesn't exist".
            // LoadPeopleCodeItemContent throws on query failure.
            return compIntfcCache.Get(
                ciName,
                name => QueryByKey(SqlProxyQueryCatalog.GetComponentInterfaceDefn, "BCNAME", name, 1),
                ReadComponentInterfaceItems,
                LoadPeopleCodeItemContent);
        }

        /// <summary>
        /// Runs the items query capped at <see cref="MultiChunkMaxRows"/>. A result that reaches the
        /// cap may be truncated, so it throws rather than build a partial definition whose missing
        /// tail would read as "not a property" errors.
        /// </summary>
        private DataTable ReadComponentInterfaceItems(string ciName)
        {
            DataTable items = QueryByKey(SqlProxyQueryCatalog.GetComponentInterfaceItems, "BCNAME", ciName, MultiChunkMaxRows);

            if (items.Rows.Count >= MultiChunkMaxRows)
            {
                throw new InvalidOperationException(
                    $"Component interface {ciName} has {MultiChunkMaxRows} or more items; the SQL proxy result may be truncated.");
            }

            return items;
        }

        public PackageItems GetAppPackageItems(string packagePath)
        {
            EnsureConnected();

            List<string> subpackages = new();
            List<string> classes = new();

            string[] parts = packagePath.Split(':');
            string rootPackage = parts.Length > 0 ? parts[0] : string.Empty;

            int packageLevel = parts.Length - 1;
            if (packageLevel < 0) packageLevel = 0;

            string qualifyPath = ":";
            if (packageLevel > 0)
            {
                qualifyPath = string.Join(":", parts.Skip(1));
            }

            // Only root and first subpackage level can have subpackages (max depth 3).
            if (packageLevel < 2)
            {
                if (packageLevel == 0)
                {
                    DataTable subpackageResults = Query(
                        SqlProxyQueryCatalog.GetAppPackageItemsSubpackagesRoot,
                        new[] { S(rootPackage) });

                    foreach (DataRow row in subpackageResults.Rows)
                    {
                        string? subpackageName = row["PACKAGEID"].ToString();
                        if (!string.IsNullOrEmpty(subpackageName))
                        {
                            subpackages.Add(subpackageName);
                        }
                    }
                }
                else if (packageLevel == 1)
                {
                    DataTable subpackageResults = Query(
                        SqlProxyQueryCatalog.GetAppPackageItemsSubpackagesNested,
                        new[] { S(rootPackage), S(qualifyPath) });

                    foreach (DataRow row in subpackageResults.Rows)
                    {
                        string? subpackageName = row["PACKAGEID"].ToString();
                        if (!string.IsNullOrEmpty(subpackageName))
                        {
                            subpackages.Add(subpackageName);
                        }
                    }
                }
            }

            DataTable classResults = Query(
                SqlProxyQueryCatalog.GetAppPackageItemsClasses,
                new[] { S(rootPackage), S(qualifyPath) });

            foreach (DataRow row in classResults.Rows)
            {
                string? className = row["APPCLASSID"].ToString();
                if (!string.IsNullOrEmpty(className))
                {
                    classes.Add(className);
                }
            }

            return new PackageItems(packagePath, subpackages, classes);
        }

        public List<string> GetAllClassesForPackage(string packagePath)
        {
            var parts = packagePath.Split(':');
            if (parts.Length == 0)
            {
                return new();
            }

            var packageRoot = parts[0];
            var qualifyPath = parts.Length > 1 ? string.Join(":", parts.Skip(1)) : ":";

            try
            {
                DataTable result = Query(
                    SqlProxyQueryCatalog.GetAllClassesForPackage,
                    new[] { S(packageRoot), S(qualifyPath) });

                var classNames = new List<string>();
                foreach (DataRow row in result.Rows)
                {
                    classNames.Add(row["APPCLASSID"].ToString()!);
                }
                return classNames;
            }
            catch (Exception ex)
            {
                Debug.Log($"Error querying PSAPPCLASSDEFN for classes: {ex.Message}");
                return new();
            }
        }

        public List<string> GetPackagesForClass(string className)
        {
            var results = new List<string>();

            if (!IsConnected)
            {
                Debug.Log("Cannot query packages - database not connected");
                return results;
            }

            try
            {
                DataTable result = Query(
                    SqlProxyQueryCatalog.GetPackagesForClass,
                    new[] { S(className) });

                foreach (DataRow row in result.Rows)
                {
                    string packageRoot = row[0].ToString() ?? string.Empty;
                    string qualifyPath = row[1].ToString() ?? string.Empty;

                    if (string.IsNullOrEmpty(packageRoot))
                        continue;

                    string fullPath;
                    if (qualifyPath == ":")
                    {
                        fullPath = $"{packageRoot}:{className}";
                    }
                    else
                    {
                        fullPath = $"{packageRoot}:{qualifyPath}:{className}";
                    }

                    results.Add(fullPath);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"Error querying packages for class {className}: {ex.Message}");
            }

            return results;
        }

        public PeopleCodeType GetFieldType(string fieldName)
        {
            try
            {
                DataTable result = QueryByKey(SqlProxyQueryCatalog.GetFieldType, "FIELDNAME", fieldName, 1);

                if (result.Rows.Count == 0)
                {
                    return PeopleCodeType.Unknown;
                }

                int fieldType = Convert.ToInt32(result.Rows[0][0]);

                return fieldType switch
                {
                    0 => PeopleCodeType.String,
                    1 => PeopleCodeType.String,
                    2 => PeopleCodeType.Number,
                    3 => PeopleCodeType.Number,
                    4 => PeopleCodeType.Date,
                    5 => PeopleCodeType.Time,
                    6 => PeopleCodeType.DateTime,
                    8 => PeopleCodeType.Any,
                    9 => PeopleCodeType.Any,
                    _ => PeopleCodeType.Unknown,
                };
            }
            catch (Exception ex)
            {
                Debug.Log($"Error querying PSDBFIELD for field type: {ex.Message}");
            }

            return PeopleCodeType.Unknown;
        }

        public List<MessageSetInfo> GetMessageSets()
        {
            EnsureConnected();

            List<MessageSetInfo> sets = new();
            try
            {
                DataTable result = Query(SqlProxyQueryCatalog.GetMessageSets);
                foreach (DataRow row in result.Rows)
                {
                    sets.Add(new MessageSetInfo(
                        Convert.ToInt32(row["MESSAGE_SET_NBR"]),
                        row["DESCR"].ToString() ?? string.Empty));
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"GetMessageSets failed: {ex.Message}");
            }
            return sets;
        }

        /// <summary>A message with none of these isn't one: number 0, no severity and no text.</summary>
        private static readonly (string Column, string? Value)[] NoMessage = { ("MESSAGE_NBR", null), ("MSG_SEVERITY", null), ("MESSAGE_TEXT", null) };

        public List<MessageCatalogEntry> GetMessagesForSet(int setNumber)
        {
            EnsureConnected();

            List<MessageCatalogEntry> messages = new();
            try
            {
                DataTable result = Query(
                    SqlProxyQueryCatalog.GetMessagesForSet,
                    new[] { I(setNumber) },
                    null,
                    NoMessage);

                foreach (DataRow row in result.Rows)
                {
                    messages.Add(new MessageCatalogEntry(
                        setNumber,
                        Convert.ToInt32(row["MESSAGE_NBR"]),
                        row["MSG_SEVERITY"].ToString() ?? string.Empty,
                        row["MESSAGE_TEXT"].ToString() ?? string.Empty,
                        row["DESCRLONG"] == DBNull.Value ? string.Empty : row["DESCRLONG"].ToString() ?? string.Empty));
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"GetMessagesForSet({setNumber}) failed: {ex.Message}");
            }
            return messages;
        }

        public MessageCatalogEntry? GetMessageCatalogEntry(int setNumber, int messageNumber)
        {
            EnsureConnected();

            try
            {
                DataTable result = Query(
                    SqlProxyQueryCatalog.GetMessageCatalogEntry,
                    new[] { I(setNumber), I(messageNumber) },
                    maxRows: 1);

                if (result.Rows.Count == 0)
                {
                    return null;
                }

                DataRow row = result.Rows[0];
                return new MessageCatalogEntry(
                    setNumber,
                    messageNumber,
                    row["MSG_SEVERITY"].ToString() ?? string.Empty,
                    row["MESSAGE_TEXT"].ToString() ?? string.Empty,
                    row["DESCRLONG"] == DBNull.Value ? string.Empty : row["DESCRLONG"].ToString() ?? string.Empty);
            }
            catch (Exception ex)
            {
                Debug.Log($"GetMessageCatalogEntry({setNumber}, {messageNumber}) failed: {ex.Message}");
                return null;
            }
        }

        public List<MessageCatalogEntry> SearchMessageCatalog(
            string searchTerm, IReadOnlyCollection<int>? setNumbers, int limit)
        {
            EnsureConnected();

            // Static SQL only — no BuildMessageSetFilter / dynamic IN injection.
            // :1 and :2 bind the same uppercased %term% pattern (SAM positional).
            string pattern = $"%{searchTerm.ToUpperInvariant()}%";
            List<MessageCatalogEntry> messages = new();

            try
            {
                if (setNumbers == null || setNumbers.Count == 0)
                {
                    DataTable result = Query(
                        SqlProxyQueryCatalog.SearchMessageCatalog,
                        new[] { S(pattern), S(pattern) },
                        limit,
                        NoMessage);
                    AppendMessageCatalogRows(messages, result, limit);
                }
                else
                {
                    // One static SQL per set (MESSAGE_SET_NBR = :3); merge until limit.
                    foreach (int setNumber in setNumbers)
                    {
                        if (messages.Count >= limit)
                            break;

                        int remaining = limit - messages.Count;
                        DataTable result = Query(
                            SqlProxyQueryCatalog.SearchMessageCatalogInSet,
                            new[] { S(pattern), S(pattern), I(setNumber) },
                            remaining,
                            NoMessage);
                        AppendMessageCatalogRows(messages, result, limit);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"SearchMessageCatalog failed: {ex.Message}");
            }
            return messages;
        }

        public List<DefinitionSearchRow> SearchDefinitions(string kind, string namePattern, string descriptionText, int limit, string scope = "")
        {
            EnsureConnected();

            var spec = IDataManager.DefinitionSearchSource(kind);
            if (spec == null || (spec.DescrColumn == null && descriptionText.Trim().Length > 0) || (spec.ScopeColumn != null && scope.Trim().Length == 0))
            {
                return new List<DefinitionSearchRow>();
            }

            // Static template per shape (name, description, both); its column, record and filter slots come only from the
            // fixed map. %Table takes the record name: a PS_ table's record drops the PS_. EFFDT through %DateOut (YYYY-MM-DD).
            bool byName = namePattern.Length > 0;
            bool byDescription = descriptionText.Trim().Length > 0;
            // A scoped kind (a portal's entries) uses the template's scoped twin: the scope column = the last bind.
            bool scoped = spec.ScopeColumn != null;
            string template = byName && byDescription
                    ? (scoped ? SqlProxyQueryCatalog.SearchDefinitionsByNameAndDescriptionScopedTemplate : SqlProxyQueryCatalog.SearchDefinitionsByNameAndDescriptionTemplate)
                : byDescription
                    ? (scoped ? SqlProxyQueryCatalog.SearchDefinitionsByDescriptionScopedTemplate : SqlProxyQueryCatalog.SearchDefinitionsByDescriptionTemplate)
                    : (scoped ? SqlProxyQueryCatalog.SearchDefinitionsByNameScopedTemplate : SqlProxyQueryCatalog.SearchDefinitionsByNameTemplate);
            string select = string.Join(", ", spec.NameColumns.Select(c => c == "EFFDT" ? "%DateOut(EFFDT) AS EFFDT" : c)) + ", " + (spec.DescrColumn ?? "' '");
            string record = spec.Table.StartsWith("PS_", StringComparison.Ordinal) ? spec.Table[3..] : spec.Table;
            string filterClause = spec.Filter == null ? string.Empty : $" AND {spec.Filter}";
            string sql = string.Format(template, select, record, spec.MatchColumn, spec.DescrColumn, filterClause, spec.ScopeColumn);

            var binds = new List<SqlProxyBind>();
            if (byName || !byDescription) binds.Add(S(byName ? namePattern : "%"));
            if (byDescription) binds.Add(S(IDataManager.ContainsPattern(descriptionText)));
            if (scoped) binds.Add(S(scope.Trim()));

            return OraclePeopleSoftDataManager.DefinitionSearchRows(spec, Query(sql, binds, maxRows: Math.Max(1, limit)), limit);
        }

        public List<string> GetDefinitionNames(string keyword, string prefix, int limit)
        {
            EnsureConnected();

            var source = IDataManager.DefinitionNameSource(keyword);
            if (source == null)
            {
                return new List<string>();
            }

            // Table, key and filter come only from the fixed map; the prefix is always bound.
            var (table, key, filter) = source.Value;
            string filterClause = filter == null ? string.Empty : $" AND {filter}";
            string sql = string.Format(SqlProxyQueryCatalog.GetDefinitionNamesTemplate, key, table, filterClause);

            DataTable result = Query(sql, new[] { S(prefix + "%") }, maxRows: limit);
            List<string> names = new(result.Rows.Count);
            foreach (DataRow row in result.Rows)
            {
                if (names.Count >= limit)
                    break;
                names.Add(row[0]?.ToString()?.Trim() ?? string.Empty);
            }
            return names;
        }

        private static void AppendMessageCatalogRows(
            List<MessageCatalogEntry> messages, DataTable result, int limit)
        {
            foreach (DataRow row in result.Rows)
            {
                if (messages.Count >= limit)
                    break;

                messages.Add(new MessageCatalogEntry(
                    Convert.ToInt32(row["MESSAGE_SET_NBR"]),
                    Convert.ToInt32(row["MESSAGE_NBR"]),
                    row["MSG_SEVERITY"].ToString() ?? string.Empty,
                    row["MESSAGE_TEXT"].ToString() ?? string.Empty,
                    row["DESCRLONG"] == DBNull.Value ? string.Empty : row["DESCRLONG"].ToString() ?? string.Empty));
            }
        }

        public List<EventMapInfo> GetEventMapXrefs(string classPath)
        {
            EnsureConnected();

            var parts = classPath.Split(':');
            var root = parts[0];
            var className = parts[parts.Length - 1];
            var path = string.Join(":", parts.Skip(1).SkipLast(1));
            if (path == "")
            {
                path = ":";
            }

            // :1 root, :2 path, :3 class (SqlProxyQueryCatalog.GetEventMapXrefs)
            DataTable result = Query(
                SqlProxyQueryCatalog.GetEventMapXrefs,
                new[] { S(root), S(path), S(className) },
                null,
                ("PORTAL_OBJNAME", null));

            List<EventMapInfo> infos = new();
            foreach (DataRow row in result.Rows)
            {
                var info = new EventMapInfo();
                info.ContentReference = row["PORTAL_OBJNAME"].ToString()!.Trim() ?? string.Empty;
                info.Component = row["COMPONENT"].ToString()!.Trim() ?? string.Empty;
                info.Segment = row["SEGMENT"].ToString()!.Trim() ?? string.Empty;
                info.Record = row["RECORD"].ToString()!.Trim() ?? string.Empty;
                info.Field = row["FIELD"].ToString()!.Trim() ?? string.Empty;
                info.Page = row["PNLNAME"].ToString()!.Trim() ?? string.Empty;
                info.ComponentEvent = row["ptcs_cmpevent"].ToString()!.Trim() ?? string.Empty;
                info.ComponentRecordEvent = row["ptcs_cmprecevent"].ToString()!.Trim() ?? string.Empty;
                info.SequenceNumber = Convert.ToInt32(row["SEQNUM"]);

                var eventSeq = row["ptcs_procseq"].ToString() ?? string.Empty;
                switch (eventSeq)
                {
                    case "PRE":
                        info.Sequence = EventMapSequence.Pre;
                        break;
                    case "OVER":
                        info.Sequence = EventMapSequence.Replace;
                        break;
                    case "POST":
                        info.Sequence = EventMapSequence.Post;
                        break;
                    default:
                        break;
                }

                /* Determine the "type" */
                if (info.Component != string.Empty && info.Segment != string.Empty)
                {
                    info.Type = EventMapType.Component;
                }
                if (info.Component != string.Empty && info.Segment != string.Empty && info.Record != string.Empty)
                {
                    info.Type = EventMapType.ComponentRecord;
                }
                if (info.Component != string.Empty && info.Segment != string.Empty && info.Record != string.Empty && info.Field != string.Empty)
                {
                    info.Type = EventMapType.ComponentRecordField;
                }
                if (info.Page != string.Empty)
                {
                    info.Type = EventMapType.Page;
                }

                infos.Add(info);
            }

            return infos;
        }

        public List<EventMapItem> GetEventMapItems(EventMapInfo eventMapInfo)
        {
            EnsureConnected();

            string sql;
            List<SqlProxyBind> binds;
            List<EventMapItem> results = new();

            switch (eventMapInfo.Type)
            {
                case EventMapType.Component:
                    sql = SqlProxyQueryCatalog.GetEventMapItemsComponent;
                    binds = new List<SqlProxyBind>
                    {
                        S(eventMapInfo.Component),
                        S(eventMapInfo.Segment),
                        S(eventMapInfo.ComponentEvent),
                    };
                    break;

                case EventMapType.ComponentRecord:
                    sql = SqlProxyQueryCatalog.GetEventMapItemsComponentRecord;
                    binds = new List<SqlProxyBind>
                    {
                        S(eventMapInfo.Component),
                        S(eventMapInfo.Segment),
                        S(eventMapInfo.Record),
                        S(eventMapInfo.ComponentRecordEvent),
                    };
                    break;

                case EventMapType.ComponentRecordField:
                    sql = SqlProxyQueryCatalog.GetEventMapItemsComponentRecordField;
                    binds = new List<SqlProxyBind>
                    {
                        S(eventMapInfo.Component),
                        S(eventMapInfo.Segment),
                        S(eventMapInfo.Record),
                        S(eventMapInfo.Field),
                        S(eventMapInfo.ComponentRecordEvent),
                    };
                    break;

                case EventMapType.Page:
                    sql = SqlProxyQueryCatalog.GetEventMapItemsPage;
                    binds = new List<SqlProxyBind>
                    {
                        S(eventMapInfo.Page),
                        S(eventMapInfo.ComponentRecordEvent),
                    };
                    break;

                default:
                    return results;
            }

            try
            {
                DataTable result = Query(sql, binds, null, ("PORTAL_OBJNAME", null));

                foreach (DataRow row in result.Rows)
                {
                    EventMapSequence sequence;
                    string procSeq = row["ptcs_procseq"].ToString() ?? string.Empty;

                    if (procSeq.Equals("PRE", StringComparison.OrdinalIgnoreCase))
                        sequence = EventMapSequence.Pre;
                    else if (procSeq.Equals("OVER", StringComparison.OrdinalIgnoreCase))
                        sequence = EventMapSequence.Replace;
                    else // "POST" or any other value
                        sequence = EventMapSequence.Post;

                    string cref = row["PORTAL_OBJNAME"].ToString() ?? string.Empty;

                    string component = string.Empty;
                    string segment = string.Empty;

                    if (eventMapInfo.Type == EventMapType.Page)
                    {
                        component = row["PORTAL_URI_SEG2"].ToString() ?? string.Empty;
                        segment = row["PORTAL_URI_SEG3"].ToString() ?? string.Empty;
                    }
                    else
                    {
                        component = eventMapInfo.Component ?? string.Empty;
                        segment = eventMapInfo.Segment ?? string.Empty;
                    }

                    results.Add(new EventMapItem
                    {
                        ContentReference = cref,
                        Sequence = sequence,
                        SeqNumber = Convert.ToInt32(row["SEQNUM"]),
                        Component = component,
                        Segment = segment,
                        PackageRoot = row["packageroot"].ToString() ?? string.Empty,
                        PackagePath = row["qualifypath"].ToString() ?? string.Empty,
                        ClassName = row["appclassid"].ToString() ?? string.Empty
                    });
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"GetEventMapItems failed: {ex.Message}");
            }

            return results;
        }

        public List<OpenTarget> GetOpenTargets(OpenTargetSearchOptions options)
        {
            EnsureConnected();

            var results = new List<OpenTarget>();

            string idRaw = options.IDSearchTerm?.Trim() ?? string.Empty;
            string descrRaw = options.DescriptionSearchTerm?.Trim() ?? string.Empty;

            // Oracle required at least one non-empty search term (LENGTH > 0 guards).
            if (idRaw.Length == 0 && descrRaw.Length == 0)
            {
                return results;
            }

            bool idEmpty = idRaw.Length == 0;
            bool descrEmpty = descrRaw.Length == 0;

            string escapedId = EscapeLike(idRaw);
            string escapedDescr = EscapeLike(descrRaw);

            // Default ID pattern: prefix-style term% (ApplicationClass uses contains — built per type).
            string idPrefixPattern = idEmpty ? "%" : escapedId + "%";
            string idContainsPattern = idEmpty ? "%" : "%" + escapedId + "%";
            string descrPattern = descrEmpty ? "%" : "%" + escapedDescr + "%";

            string idEmptyFlag = idEmpty ? "Y" : "N";
            string descrEmptyFlag = descrEmpty ? "Y" : "N";

            int maxPerType = options.MaxRowsPerType > 0 ? options.MaxRowsPerType : 50;

            // Expand NonClassPeopleCode parent flag to concrete flavors; dedupe with any explicit flavors.
            var typesToQuery = new HashSet<OpenTargetType>();
            foreach (OpenTargetType type in options.EnabledTypes)
            {
                if (type == OpenTargetType.NonClassPeopleCode)
                {
                    foreach (OpenTargetType flavor in NonClassPeopleCodeFlavors)
                    {
                        typesToQuery.Add(flavor);
                    }
                }
                else if (type != OpenTargetType.UNKNOWN)
                {
                    typesToQuery.Add(type);
                }
            }

            try
            {
                foreach (OpenTargetType type in typesToQuery)
                {
                    string? sql = SqlProxyOpenTargetQueries.ForType(type);
                    if (sql == null)
                    {
                        continue;
                    }

                    // ApplicationClass: contains on ID; all others: prefix on ID (per meta docs).
                    string idPattern = type == OpenTargetType.ApplicationClass
                        ? idContainsPattern
                        : idPrefixPattern;

                    SqlProxyBind[] binds =
                    {
                        S(idEmptyFlag),
                        S(idPattern),
                        S(descrEmptyFlag),
                        S(descrPattern),
                    };

                    DataTable data = Query(sql, binds, maxRows: maxPerType);

                    foreach (DataRow row in data.Rows)
                    {
                        string defnType = row["DEFN_TYPE"]?.ToString() ?? string.Empty;
                        string id = row["ID"]?.ToString() ?? string.Empty;
                        string description = row["DESCR"]?.ToString() ?? string.Empty;

                        if (IDataManager.TryMapStringToTargetType(defnType, out OpenTargetType targetType))
                        {
                            var objectPairs = IDataManager.CreateObjectPairs(targetType, id, description);

                            var target = new OpenTarget(
                                targetType,
                                id,
                                description,
                                objectPairs);

                            if (targetType is OpenTargetType.NonClassPeopleCode)
                            {
                                target.DisplayTargetType = defnType;
                            }

                            results.Add(target);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"Error retrieving open targets: {ex.Message}");
            }

            return results;
        }

        /// <summary>
        /// Escapes LIKE wildcards the same way Oracle GetOpenTargets did (underscore only).
        /// </summary>
        private static string EscapeLike(string value)
            => value.Replace("_", "\\_");
    }
}
