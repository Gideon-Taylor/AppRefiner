using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.LiveProject;
using System.Data;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// Trees (project type 12, keys SETID, SETCNTRLVALUE, TREE_NAME, EFFDT) as
    /// <c>trees/[&lt;SETID&gt;/][&lt;SETCNTRLVALUE&gt;/]&lt;TREE&gt;.&lt;EFFDT&gt;.yaml</c>: the tree's settings and its
    /// nodes nested under their parents (PSTREEDEFN, PSTREENODE, PSTREELEAF, PSTREELEVEL).
    /// <para>
    /// Query access group trees (structure ACCESS_GROUP) store access groups and records alike as
    /// nodes (TREE_NODE_TYPE G / R), never as leaves; they're written as groups with their records
    /// and sub-groups. A query can use a record only if one of the user's permission lists is granted
    /// a group holding it: the grants (PS_SCRTY_ACC_GRP) are the permission lists', and a group's
    /// description (ACCESS_GRP_TBL) the group's, so neither is read or written here.
    /// </para>
    /// </summary>
    public sealed class TreeSyncHandler : IProjectSyncHandler
    {
        public const string AccessGroupStructure = "ACCESS_GROUP";

        /// <summary>
        /// The most rows read of one of a tree's tables on a direct connection, in one read (department trees run to
        /// thousands of nodes). Through the SQL proxy a query returns at most 10,000 rows, and a tree with more is read in
        /// ranges of its node numbers (<see cref="OwnRows.Whole"/>). Either way a tree that can't be read whole throws:
        /// sync reports it as failed and writes no file for it.
        /// </summary>
        internal const int MaxNodes = 200000;

        public string Kind => "Tree";

        public bool CanHandle(LiveProjectItem item) => item.ObjectType == ProjectObjectType.Tree && Keys(item).Tree.Length > 0;

        public SyncSubject Subject(LiveProjectItem item) => SubjectFor(Keys(item));

        internal static SyncSubject SubjectFor(TreeKeys keys) =>
            new(keys.Tree, PrefixRule.Name, dm => Definition(dm, keys) is DataRow row ? DbValue.Text(row, "LASTUPDOPRID") : null);

        public IReadOnlyList<string> TakeWarnings() => Array.Empty<string>();

        internal readonly record struct TreeKeys(string SetId, string SetCntrlValue, string Tree, string EffDt);

        internal static string PathFor(TreeKeys keys)
        {
            var path = new List<string> { "trees" };
            // A set control value without a SetID is under _ (a blank value), so it isn't read as a SetID.
            if (keys.SetId.Length > 0 || keys.SetCntrlValue.Length > 0) path.Add(SyncPaths.Segment(keys.SetId));
            if (keys.SetCntrlValue.Length > 0) path.Add(SyncPaths.Segment(keys.SetCntrlValue));
            path.Add(SyncPaths.Joined(keys.EffDt.Length > 0 ? new[] { keys.Tree, keys.EffDt } : new[] { keys.Tree }, ".yaml"));
            return SyncPaths.Path(path.ToArray());
        }

        /// <summary>A tree with no SetID: <c>trees/&lt;TREE&gt;.&lt;EFFDT&gt;.yaml</c>.</summary>
        public static string PathFor(string tree, string effDt) => PathFor(new TreeKeys(string.Empty, string.Empty, tree, effDt));

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager) => Export(Keys(item), dataManager);

        internal IReadOnlyList<SyncFile> Export(TreeKeys keys, IDataManager dataManager) => Export(keys, dataManager, out _);

        /// <param name="effDt">The effective date exported: the one asked for, or the latest when none was ("" if there's no such tree).</param>
        internal IReadOnlyList<SyncFile> Export(TreeKeys keys, IDataManager dataManager, out string effDt)
        {
            effDt = string.Empty;
            if (Definition(dataManager, keys) is not DataRow d) return Array.Empty<SyncFile>();
            keys = keys with { EffDt = DbValue.Date(d, "EFFDT") };
            effDt = keys.EffDt;
            string structure = DbValue.Text(d, "TREE_STRCT_ID");
            bool accessGroups = structure.Equals(AccessGroupStructure, StringComparison.OrdinalIgnoreCase);

            var nodes = Rows(dataManager, "PSTREENODE", keys, "TREE_NODE_NUM").OrderBy(r => DbValue.Int(r, "TREE_NODE_NUM")).ToList();
            var leaves = Rows(dataManager, "PSTREELEAF", keys, "TREE_NODE_NUM").ToLookup(r => DbValue.Int(r, "TREE_NODE_NUM"));
            var levels = Rows(dataManager, "PSTREELEVEL", keys, "TREE_LEVEL_NUM").OrderBy(r => DbValue.Int(r, "TREE_LEVEL_NUM")).ToList();
            var children = nodes.ToLookup(r => DbValue.Int(r, "PARENT_NODE_NUM"));
            var numbers = nodes.Select(r => DbValue.Int(r, "TREE_NODE_NUM")).ToHashSet();
            var roots = nodes.Where(r => !numbers.Contains(DbValue.Int(r, "PARENT_NODE_NUM"))).ToList();

            YamlMap Group(DataRow node)
            {
                var kids = children[DbValue.Int(node, "TREE_NODE_NUM")].ToList();
                return new YamlMap()
                    .Set("access_group", DbValue.Text(node, "TREE_NODE"))
                    .Set("records", RecordsUnder(kids))
                    .Set("groups", kids.Where(k => DbValue.Text(k, "TREE_NODE_TYPE") != "R").Select(Group).ToList());
            }

            // A record node is its name, or `record:` with its own `records:` when records sit under it.
            List<object> RecordsUnder(IEnumerable<DataRow> kids) =>
                kids.Where(k => DbValue.Text(k, "TREE_NODE_TYPE") == "R").Select(k =>
                {
                    var under = RecordsUnder(children[DbValue.Int(k, "TREE_NODE_NUM")]);
                    return under.Count == 0
                        ? (object)DbValue.Text(k, "TREE_NODE")
                        : new YamlMap().Set("record", DbValue.Text(k, "TREE_NODE")).Set("records", under);
                }).ToList();

            YamlMap Node(DataRow node)
            {
                int number = DbValue.Int(node, "TREE_NODE_NUM");
                return new YamlMap()
                    .Set("node", DbValue.Text(node, "TREE_NODE"))
                    .Set("level", Positive(DbValue.Int(node, "TREE_LEVEL_NUM")))
                    // By range: the rows have no order of their own, and the order the database gives them in isn't the file's.
                    .Set("leaves", leaves[number]
                        .OrderBy(l => DbValue.Text(l, "RANGE_FROM"), StringComparer.Ordinal).ThenBy(l => DbValue.Text(l, "RANGE_TO"), StringComparer.Ordinal)
                        .Select(l =>
                    {
                        string from = DbValue.Text(l, "RANGE_FROM"), to = DbValue.Text(l, "RANGE_TO");
                        return (object)(to.Length == 0 || to == from ? from : $"{from} - {to}");
                    }).ToList())
                    .Set("nodes", children[number].Select(Node).ToList());
            }

            var doc = new YamlMap()
                .Set("tree", keys.Tree)
                .Set("setid", keys.SetId)
                .Set("set_control_value", keys.SetCntrlValue)
                .Set("effective_date", keys.EffDt)
                .Set("status", DbValue.Text(d, "EFF_STATUS") switch { "A" => "active", "I" => "inactive", var s => s })
                .Set("description", DbValue.Text(d, "DESCR"))
                .Set("structure", structure)
                .Set("category", DbValue.Text(d, "TREE_CATEGORY"))
                .Set("valid", DbValue.Text(d, "VALID_TREE") == "N" ? false : null)
                .Set("use_levels", DbValue.Text(d, "USE_LEVELS") switch { "S" => "strict", "L" => "loose", "N" => null, var s => s })
                .Set("all_values", DbValue.Text(d, "ALL_VALUES") == "Y" ? true : null)
                .Set("allow_duplicate_leaves", DbValue.Text(d, "DUPLICATE_LEAF") == "Y" ? true : null)
                .Set("has_ranges", DbValue.Text(d, "TREE_HAS_RANGES") == "Y" ? true : null)
                .Set("levels", levels.Select(l => DbValue.Text(l, "TREE_LEVEL")).Where(l => l.Length > 0).ToList());
            if (accessGroups)
                doc.Set("groups", roots.Select(Group).ToList());
            else
                doc.Set("nodes", roots.Select(Node).ToList());

            string yaml =
                "# Generated by AppRefiner project sync from the tree definition (PSTREEDEFN, PSTREENODE, PSTREELEAF).\n" +
                (accessGroups
                    ? "# A query access group tree: a query can use a record only if one of the user's permission lists is granted\n" +
                      "# a group holding it. Who is granted a group isn't here: a permission list's own file has its grants\n" +
                      "# (query_access), and find_usages access_group:<GROUP> lists them. That none is listed here doesn't mean\n" +
                      "# nobody is granted it. Record and group descriptions are in records/ and access_groups/.\n"
                    : string.Empty) +
                SyncYaml.Serializer.Serialize(doc);
            return new[] { new SyncFile(PathFor(keys), yaml) };
        }


        private static object? Positive(int value) => value > 0 ? value : null;

        /// <summary>The key columns every tree table is read by: the tree's own, without its effective date.</summary>
        private static readonly string[] KeyColumns = { "SETID", "SETCNTRLVALUE", "TREE_NAME" };

        /// <summary>The values of <see cref="KeyColumns"/>; a blank one as the one space it is stored as.</summary>
        private static string[] KeyValues(TreeKeys keys) =>
            new[] { keys.SetId, keys.SetCntrlValue, keys.Tree }.Select(v => v.Trim().Length == 0 ? " " : v).ToArray();

        /// <summary>
        /// The tree's rows in a node table, all of them: read by SetID, set control value and tree name (never another
        /// SetID's tree of the same name), then narrowed to the effective date. <paramref name="pageColumn"/> is the number
        /// column the SQL proxy reads it in ranges of when the tree's dates together have more rows than one query returns.
        /// </summary>
        private static IEnumerable<DataRow> Rows(IDataManager dataManager, string table, TreeKeys keys, string pageColumn) =>
            OwnRows.Whole(dataManager, table, KeyColumns, KeyValues(keys), pageColumn, numericPage: true, MaxNodes)
                .Rows.Cast<DataRow>()
                .Where(r => Matches(r, keys));

        private static bool Matches(DataRow r, TreeKeys keys) =>
            DbValue.Text(r, "SETID").Equals(keys.SetId, StringComparison.OrdinalIgnoreCase)
            && DbValue.Text(r, "SETCNTRLVALUE").Equals(keys.SetCntrlValue, StringComparison.OrdinalIgnoreCase)
            && (keys.EffDt.Length == 0 || DbValue.Date(r, "EFFDT") == keys.EffDt);

        /// <summary>The PSTREEDEFN row; with no effective date given, the latest one.</summary>
        private static DataRow? Definition(IDataManager dataManager, TreeKeys keys) =>
            OwnRows.Read(dataManager, "PSTREEDEFN", KeyColumns, KeyValues(keys))
                .Rows.Cast<DataRow>()
                .Where(r => Matches(r, keys))
                .OrderByDescending(r => DbValue.Date(r, "EFFDT"), StringComparer.Ordinal)
                .FirstOrDefault();

        /// <summary>The tree's latest effective date in the database, whatever date <paramref name="keys"/> names; "" when there's no such tree.</summary>
        internal static string LatestEffDt(IDataManager dataManager, TreeKeys keys) =>
            Definition(dataManager, keys with { EffDt = string.Empty }) is DataRow d ? DbValue.Date(d, "EFFDT") : string.Empty;

        private static TreeKeys Keys(LiveProjectItem item)
        {
            string Key(PSCLASSID id) => item.Keys.FirstOrDefault(k => k.ClassId == (int)id).Value?.Trim() ?? string.Empty;
            string effdt = Key(PSCLASSID.EFFDT);
            if (effdt.Length > 10) effdt = effdt[..10];
            return new TreeKeys(Key(PSCLASSID.SETID), Key(PSCLASSID.SETCNTRLVALUE), Key(PSCLASSID.TREE_NAME), effdt);
        }
    }

    /// <summary>
    /// Query access groups (project type 13, key ACCESS_GROUP) as <c>access_groups/&lt;GROUP&gt;.yaml</c>:
    /// the group's own row (ACCESS_GRP_TBL). Where it sits in a tree is the tree's (PSTREENODE) and who is
    /// granted it a permission list's (PS_SCRTY_ACC_GRP), so neither is read or written here.
    /// </summary>
    public sealed class AccessGroupSyncHandler : IProjectSyncHandler
    {
        public string Kind => "Access Group";

        public bool CanHandle(LiveProjectItem item) => item.ObjectType == ProjectObjectType.AccessGroup && Name(item).Length > 0;

        public SyncSubject Subject(LiveProjectItem item) => SubjectFor(Name(item));

        internal static SyncSubject SubjectFor(string group) => new(group, PrefixRule.Name, _ => null);

        public IReadOnlyList<string> TakeWarnings() => Array.Empty<string>();

        public static string PathFor(string group) => SyncPaths.Relative("access_groups", group + ".yaml");

        internal static DataRow? Definition(IDataManager dataManager, string group)
        {
            var rows = dataManager.QueryRecordRows("ACCESS_GRP_TBL", string.Empty, new[] { "ACCESS_GROUP" }, new[] { group }, 1);
            return rows.Rows.Count > 0 ? rows.Rows[0] : null;
        }

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager) => Export(Name(item), dataManager);

        internal IReadOnlyList<SyncFile> Export(string group, IDataManager dataManager)
        {
            if (Definition(dataManager, group) is not DataRow d) return Array.Empty<SyncFile>();

            var doc = new YamlMap()
                .Set("access_group", group)
                .Set("description", DbValue.Text(d, "DESCR"))
                .Set("long_description", DbValue.LongText(d, "DESCRLONG"));
            string yaml =
                "# Generated by AppRefiner project sync from the access group (ACCESS_GRP_TBL).\n" +
                "# The trees the group is in, what is under it there and who is granted it aren't here: a tree's own file has\n" +
                "# its groups, and a permission list's its grants (query_access). find_usages access_group:" + group + " lists them.\n" +
                SyncYaml.Serializer.Serialize(doc);
            return new[] { new SyncFile(PathFor(group), yaml) };
        }

        private static string Name(LiveProjectItem item)
        {
            var key = item.Keys.FirstOrDefault(k => k.ClassId == (int)PSCLASSID.ACCESS_GROUP);
            if (key.ClassId == 0 && item.Keys.Count > 0) key = item.Keys[0];
            return key.Value?.Trim() ?? string.Empty;
        }
    }

    /// <summary>
    /// Tree structures (project type 11, key TREE_STRCT_ID) as <c>tree_structures/&lt;ID&gt;.yaml</c>
    /// (PSTREESTRCT): which records hold the levels, nodes and details of trees built on it, and
    /// the pages that maintain them.
    /// </summary>
    public sealed class TreeStructureSyncHandler : IProjectSyncHandler
    {
        public string Kind => "Tree Structure";

        public bool CanHandle(LiveProjectItem item) => item.ObjectType == ProjectObjectType.TreeStructure && Name(item).Length > 0;

        public SyncSubject Subject(LiveProjectItem item)
        {
            string id = Name(item);
            return new SyncSubject(id, PrefixRule.Name, dm => Definition(dm, id) is DataRow row ? DbValue.Text(row, "LASTUPDOPRID") : null);
        }

        public IReadOnlyList<string> TakeWarnings() => Array.Empty<string>();

        public static string PathFor(string id) => SyncPaths.Relative("tree_structures", id + ".yaml");

        private static DataRow? Definition(IDataManager dataManager, string id)
        {
            var rows = dataManager.QueryRecordRows("PSTREESTRCT", string.Empty, new[] { "TREE_STRCT_ID" }, new[] { id }, 1);
            return rows.Rows.Count > 0 ? rows.Rows[0] : null;
        }

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager)
        {
            string id = Name(item);
            if (Definition(dataManager, id) is not DataRow d) return Array.Empty<SyncFile>();
            string T(string column) => DbValue.Text(d, column);
            YamlMap Part(string prefix, bool hasField) => new YamlMap()
                .Set("record", T(prefix + "_RECNAME"))
                .Set("field", hasField ? T(prefix + "_FIELDNAME") : null)
                .Set("component", T(prefix + "_PNLGRPNAME"))
                .Set("page", T(prefix + "_PNLNAME"))
                .Set("menu", T(prefix + "_MENUNAME"))
                .Set("bar", T(prefix + "_BARNAME"))
                .Set("item", T(prefix + "_ITEMNAME"));

            var doc = new YamlMap()
                .Set("tree_structure", id)
                .Set("description", T("DESCR"))
                .Set("type", T("TREE_STRCT_TYPE") switch { "D" => "detail", "S" => "summary", var s => s })
                .Set("set_control", T("SETCNTRL_IND") switch { "B" => "business_unit", "S" => "setid_indirection", "U" => "user_defined", "N" => null, var s => s })
                .Set("set_control_field", T("SETCNTRLFLD"))
                .Set("dynamic_ranges", T("DYNAMIC_RANGE") == "Y" ? true : null)
                .Set("levels", Part("LEVEL", false))
                .Set("nodes", Part("NODE", true))
                .Set("details", Part("DTL", true))
                .Set("summary_of", T("DTL_TREE_NAME") is { Length: > 0 } detailTree
                    ? new YamlMap().Set("setid", T("DTL_SETID")).Set("tree", detailTree).Set("level", DbValue.Int(d, "DTL_TREE_LEVEL_NUM") > 0 ? DbValue.Int(d, "DTL_TREE_LEVEL_NUM") : null)
                    : null);
            string yaml =
                "# Generated by AppRefiner project sync from the tree structure (PSTREESTRCT).\n" +
                SyncYaml.Serializer.Serialize(doc);
            return new[] { new SyncFile(PathFor(id), yaml) };
        }

        private static string Name(LiveProjectItem item)
        {
            var key = item.Keys.FirstOrDefault(k => k.ClassId == (int)PSCLASSID.TREE_STRCT_ID);
            if (key.ClassId == 0 && item.Keys.Count > 0) key = item.Keys[0];
            return key.Value?.Trim() ?? string.Empty;
        }
    }
}
