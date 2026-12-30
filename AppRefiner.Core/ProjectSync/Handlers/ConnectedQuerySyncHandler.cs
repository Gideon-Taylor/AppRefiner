using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.LiveProject;
using System.Data;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// Connected queries (project type 91, keys CONQRSNAME + OPRID) as <c>connected_queries/&lt;NAME&gt;.yaml</c>:
    /// the definition (PSCONQRSDEFN), the queries it joins in SEQNUM order (PSCONQRSMAP), each with its
    /// parent and the fields that relate them (PSCONQRSFLDREL), and its properties (PSCONQRSPROP).
    /// Only public definitions (OPRID one space) are synced; Connected Query Manager stores private ones
    /// under the user's OPRID and none is delivered.
    /// <para>
    /// The file shows the rows as stored: SEQNUM / SELCOUNT numbers aren't written (a map row's place is
    /// its SEQNUM order), a parent that isn't in the map is written as it is, relation names keep their
    /// stored case (Metadata-Research §22.2). The root's blank relation row (SELCOUNT 0) isn't written.
    /// Language rows, XSLT rows and the temp-table settings aren't shown; <c>has:</c> lists them.
    /// </para>
    /// </summary>
    public sealed class ConnectedQuerySyncHandler : IProjectSyncHandler
    {
        private readonly List<string> warnings = new();

        public string Kind => "Connected Query";

        public bool CanHandle(LiveProjectItem item)
        {
            if (item.ObjectType != ProjectObjectType.ConnectedQuery) return false;
            var (name, owner) = Keys(item);
            return name.Length > 0 && owner.Length == 0;
        }

        public SyncSubject Subject(LiveProjectItem item) => SubjectFor(Keys(item).Name);

        internal static SyncSubject SubjectFor(string name) =>
            new(name, PrefixRule.Name, dm => Definition(dm, name) is DataRow row ? DbValue.Text(row, "LASTUPDOPRID") : null);

        public IReadOnlyList<string> TakeWarnings()
        {
            var taken = warnings.ToList();
            warnings.Clear();
            return taken;
        }

        public static string PathFor(string name) => SyncPaths.Relative("connected_queries", name + ".yaml");

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager)
        {
            var (name, owner) = Keys(item);
            return owner.Length > 0 ? Array.Empty<SyncFile>() : Export(name, dataManager);
        }

        internal IReadOnlyList<SyncFile> Export(string name, IDataManager dataManager)
        {
            warnings.Clear();
            if (Definition(dataManager, name) is not DataRow defn) return Array.Empty<SyncFile>();

            var maps = Rows(dataManager, "PSCONQRSMAP", name).OrderBy(r => DbValue.Int(r, "SEQNUM")).ToList();
            var relations = Rows(dataManager, "PSCONQRSFLDREL", name)
                .GroupBy(r => DbValue.Int(r, "SEQNUM"))
                .ToDictionary(g => g.Key, g => g.OrderBy(r => DbValue.Int(r, "SELCOUNT")).ToList());
            var props = Rows(dataManager, "PSCONQRSPROP", name)
                .OrderBy(r => DbValue.Text(r, "PROPNAME"), StringComparer.Ordinal)
                .ToList();

            var has = new List<string>();
            if (HasRows(dataManager, "PSCONQRSDEFNLAN", name)) has.Add("language_rows");
            if (HasRows(dataManager, "PSCONQRSXFORM", name)) has.Add("xslt");
            if (DbValue.Text(defn, "AE_APPLID").Length > 0 || DbValue.Int(defn, "TEMPTBLINSTANCES") != 0
                || DbValue.Text(defn, "AE_ACTIVE_STATUS") == "A" || maps.Any(m => DbValue.Text(m, "RECNAME").Length > 0))
                has.Add("temp_tables");
            if (has.Count > 0)
            {
                var labels = has.Select(h => HasLabels[h]).ToList();
                string list = labels.Count == 1 ? labels[0] : string.Join(", ", labels.Take(labels.Count - 1)) + " and " + labels[^1];
                warnings.Add($"{name}: the file doesn't show the connected query's {list}; an update keeps them as stored (has: lists them)");
            }

            YamlMap? properties = null;
            if (props.Count > 0)
            {
                properties = new YamlMap();
                foreach (var p in props)
                {
                    string value = DbValue.Text(p, "PROPVALUEOPTION");
                    properties[DbValue.Text(p, "PROPNAME")] = value switch { "TRUE" => true, "FLSE" => false, _ => value };
                }
            }

            var queries = maps.Select(m =>
            {
                int seq = DbValue.Int(m, "SEQNUM");
                var rels = (relations.TryGetValue(seq, out var list) ? list : new List<DataRow>())
                    .Where(r => DbValue.Text(r, "QRYFLDNAMEPAR").Length > 0 || DbValue.Text(r, "QRYFLDNAMECHILD").Length > 0)
                    .Select(r => new YamlMap
                    {
                        ["parent"] = DbValue.Text(r, "QRYFLDNAMEPAR"),
                        ["child"] = DbValue.Text(r, "QRYFLDNAMECHILD"),
                    })
                    .ToList();
                string effdt = DbValue.Text(m, "EFFDTCONDTYPE");
                return new YamlMap()
                    .Set("query", DbValue.Text(m, "QRYNAMECHILD"))
                    .Set("parent", DbValue.Text(m, "QRYNAMEPARENT"))
                    .Set("effective_date", effdt.Length > 0 ? EffectiveDateWord(effdt) : null)
                    .Set("order_by", DbValue.Int(m, "CQ_SUPPORTSORDERBY") != 0 ? true : null)
                    .Set("relations", rels);
            }).ToList();

            string status = DbValue.Text(defn, "PT_REPORT_STATUS");
            var doc = new YamlMap()
                .Set("connected_query", name)
                .Set("description", DbValue.Text(defn, "DESCR"))
                .Set("long_description", DbValue.LongText(defn, "DESCRLONG"))
                .Set("status", status == "A" ? null : StatusWord(status))
                .Set("owner_id", DbValue.Text(defn, "OBJECTOWNERID"))
                .Set("properties", properties)
                .Set("queries", queries)
                .Set("has", has);
            string yaml =
                "# Generated by AppRefiner project sync from the connected query (PSCONQRSDEFN, PSCONQRSMAP, PSCONQRSFLDREL, PSCONQRSPROP).\n" +
                SyncYaml.Serializer.Serialize(doc);
            return new[] { new SyncFile(PathFor(name), yaml) };
        }

        private static readonly Dictionary<string, string> HasLabels = new()
        {
            ["language_rows"] = "language rows",
            ["xslt"] = "XSLT",
            ["temp_tables"] = "temp tables",
        };

        /// <summary>The public definition row (OPRID one space).</summary>
        private static DataRow? Definition(IDataManager dataManager, string name)
        {
            var rows = dataManager.QueryRecordRows("PSCONQRSDEFN", string.Empty, new[] { "OPRID", "CONQRSNAME" }, new[] { " ", name }, 1);
            return rows.Rows.Cast<DataRow>().FirstOrDefault(r => Names(r, name));
        }

        /// <summary>
        /// The definition's rows of a child table. Rows whose CONQRSNAME isn't the name are dropped: the SQL proxy
        /// answers a query that matches nothing with one blank row. A read that reaches the row limit
        /// (<see cref="GenericDefinitionReader.MaxRowsPerTable"/>) is warned about: the file may be incomplete.
        /// </summary>
        private List<DataRow> Rows(IDataManager dataManager, string table, string name)
        {
            var rows = dataManager
                .QueryRecordRows(table, string.Empty, new[] { "OPRID", "CONQRSNAME" }, new[] { " ", name }, GenericDefinitionReader.MaxRowsPerTable)
                .Rows.Cast<DataRow>().ToList();
            if (rows.Count >= GenericDefinitionReader.MaxRowsPerTable)
                warnings.Add($"{name}: {table}: {GenericDefinitionReader.MaxRowsPerTable} rows read, the most a sync reads: the file may be incomplete");
            return rows.Where(r => Names(r, name)).ToList();
        }

        /// <summary>Whether the definition has a row in <paramref name="table"/>; a table the release doesn't have has none, and a read that fails is warned about and counts as none.</summary>
        private bool HasRows(IDataManager dataManager, string table, string name)
        {
            if (!OptionalTables.ListedForFiles(dataManager, table)) return false;
            try
            {
                return dataManager.QueryRecordRows(table, string.Empty, new[] { "OPRID", "CONQRSNAME" }, new[] { " ", name }, 1)
                    .Rows.Cast<DataRow>().Any(r => Names(r, name));
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectSync: reading {table} for connected query {name} failed: {ex}");
                warnings.Add($"{name}: couldn't read {table} to tell whether the connected query has rows there: {ex.Message}");
                return false;
            }
        }

        private static bool Names(DataRow row, string name) =>
            !row.Table.Columns.Contains("CONQRSNAME") || string.Equals(DbValue.Text(row, "CONQRSNAME"), name.Trim(), StringComparison.OrdinalIgnoreCase);

        private static (string Name, string Owner) Keys(LiveProjectItem item)
        {
            string name = item.Keys.FirstOrDefault(k => k.ClassId == (int)PSCLASSID.CONQRSNAME).Value?.Trim() ?? string.Empty;
            string owner = item.Keys.FirstOrDefault(k => k.ClassId == (int)PSCLASSID.OPRID).Value?.Trim() ?? string.Empty;
            if (name.Length == 0 && item.Keys.Count > 0) name = item.Keys[0].Value?.Trim() ?? string.Empty;
            return (name, owner);
        }

        // ------------------------------------------------------------------ codes

        private static readonly (string Code, string Word)[] Statuses =
        {
            ("A", "active"), ("I", "inactive"), ("P", "in_progress"),
        };

        private static readonly (string Code, string Word)[] EffectiveDates =
        {
            ("EQU", "equal_to"), ("EDLE", "not_greater_than"), ("EDLT", "less_than"), ("EDGE", "not_less_than"), ("EDGT", "greater_than"),
        };

        /// <summary>PT_REPORT_STATUS as its word (A active, I inactive, P in_progress); another code as given.</summary>
        public static string StatusWord(string code) => Statuses.FirstOrDefault(s => s.Code == code).Word ?? code;

        /// <summary>The PT_REPORT_STATUS code of a status word; another word as given.</summary>
        public static string StatusCode(string word) => Statuses.FirstOrDefault(s => s.Word == word).Code ?? word;

        /// <summary>EFFDTCONDTYPE as its word (EQU equal_to, EDLE not_greater_than, ...); another code as given.</summary>
        public static string EffectiveDateWord(string code) => EffectiveDates.FirstOrDefault(s => s.Code == code).Word ?? code;

        /// <summary>The EFFDTCONDTYPE code of an effective-date word; another word as given.</summary>
        public static string EffectiveDateCode(string word) => EffectiveDates.FirstOrDefault(s => s.Word == word).Code ?? word;
    }
}
