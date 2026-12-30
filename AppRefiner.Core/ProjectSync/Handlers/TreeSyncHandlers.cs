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
    /// and sub-groups, each group with the permission lists granted it (PS_SCRTY_ACC_GRP). A query
    /// can use a record only if one of the user's permission lists is granted a group holding it.
    /// </para>
    /// </summary>
    public sealed class TreeSyncHandler : IProjectSyncHandler
    {
        public const string AccessGroupStructure = "ACCESS_GROUP";

        /// <summary>Trees can be far larger than the generic per-table limit (department trees run to thousands of nodes).</summary>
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

            var nodes = Rows(dataManager, "PSTREENODE", keys).OrderBy(r => DbValue.Int(r, "TREE_NODE_NUM")).ToList();
            var leaves = Rows(dataManager, "PSTREELEAF", keys).ToLookup(r => DbValue.Int(r, "TREE_NODE_NUM"));
            var levels = Rows(dataManager, "PSTREELEVEL", keys).OrderBy(r => DbValue.Int(r, "TREE_LEVEL_NUM")).ToList();
            var children = nodes.ToLookup(r => DbValue.Int(r, "PARENT_NODE_NUM"));
            var numbers = nodes.Select(r => DbValue.Int(r, "TREE_NODE_NUM")).ToHashSet();
            var roots = nodes.Where(r => !numbers.Contains(DbValue.Int(r, "PARENT_NODE_NUM"))).ToList();

            Dictionary<string, string> groupDescriptions = new(StringComparer.OrdinalIgnoreCase);
            ILookup<string, string>? grants = null;
            if (accessGroups)
            {
                foreach (var group in nodes.Where(n => DbValue.Text(n, "TREE_NODE_TYPE") == "G"))
                {
                    string name = DbValue.Text(group, "TREE_NODE");
                    if (AccessGroupSyncHandler.Definition(dataManager, name) is DataRow g) groupDescriptions[name] = DbValue.Text(g, "DESCR");
                }
                grants = dataManager.QueryRecordRows("SCRTY_ACC_GRP", string.Empty, new[] { "TREE_NAME" }, new[] { keys.Tree }, GenericDefinitionReader.MaxRowsPerTable)
                    .Rows.Cast<DataRow>()
                    .OrderBy(r => DbValue.Text(r, "CLASSID"), StringComparer.Ordinal)
                    .ToLookup(r => DbValue.Text(r, "ACCESS_GROUP"), GrantedTo, StringComparer.OrdinalIgnoreCase);
            }

            YamlMap Group(DataRow node)
            {
                string name = DbValue.Text(node, "TREE_NODE");
                var kids = children[DbValue.Int(node, "TREE_NODE_NUM")].ToList();
                return new YamlMap()
                    .Set("access_group", name)
                    .Set("description", groupDescriptions.TryGetValue(name, out string? descr) ? descr : null)
                    .Set("granted_to", grants?[name].ToList())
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
                    .Set("leaves", leaves[number].Select(l =>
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
                      "# (granted_to) a group holding it. Record and group descriptions are in records/ and access_groups/.\n"
                    : string.Empty) +
                SyncYaml.Serializer.Serialize(doc);
            return new[] { new SyncFile(PathFor(keys), yaml) };
        }

        /// <summary>A PS_SCRTY_ACC_GRP row as a <c>granted_to</c> entry: the CLASSID, with " (not accessible)" when ACCESSIBLE is N.</summary>
        internal static string GrantedTo(DataRow grant) =>
            DbValue.Text(grant, "ACCESSIBLE") == "N" ? DbValue.Text(grant, "CLASSID") + " (not accessible)" : DbValue.Text(grant, "CLASSID");

        private static object? Positive(int value) => value > 0 ? value : null;

        /// <summary>The tree's rows in a node table: read by tree name, then narrowed to this SetID and effective date.</summary>
        private static IEnumerable<DataRow> Rows(IDataManager dataManager, string table, TreeKeys keys) =>
            dataManager.QueryRecordRows(table, string.Empty, new[] { "TREE_NAME" }, new[] { keys.Tree }, MaxNodes)
                .Rows.Cast<DataRow>()
                .Where(r => Matches(r, keys));

        private static bool Matches(DataRow r, TreeKeys keys) =>
            DbValue.Text(r, "SETID").Equals(keys.SetId, StringComparison.OrdinalIgnoreCase)
            && DbValue.Text(r, "SETCNTRLVALUE").Equals(keys.SetCntrlValue, StringComparison.OrdinalIgnoreCase)
            && (keys.EffDt.Length == 0 || DbValue.Date(r, "EFFDT") == keys.EffDt);

        /// <summary>The PSTREEDEFN row; with no effective date given, the latest one.</summary>
        private static DataRow? Definition(IDataManager dataManager, TreeKeys keys) =>
            dataManager.QueryRecordRows("PSTREEDEFN", string.Empty, new[] { "TREE_NAME" }, new[] { keys.Tree }, GenericDefinitionReader.MaxRowsPerTable)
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
    /// the group (ACCESS_GRP_TBL) and where it sits in each access group tree, with the records
    /// directly under it there and the permission lists granted it.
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

            var trees = new List<YamlMap>();
            var placements = dataManager.QueryRecordRows("PSTREENODE", string.Empty, new[] { "TREE_NODE" }, new[] { group }, GenericDefinitionReader.MaxRowsPerTable)
                .Rows.Cast<DataRow>()
                .Where(r => DbValue.Text(r, "TREE_NODE_TYPE") == "G")
                .OrderBy(r => DbValue.Text(r, "TREE_NAME"), StringComparer.Ordinal).ThenBy(r => DbValue.Date(r, "EFFDT"), StringComparer.Ordinal);
            foreach (var placement in placements)
            {
                string tree = DbValue.Text(placement, "TREE_NAME"), effdt = DbValue.Date(placement, "EFFDT");
                var nodes = dataManager.QueryRecordRows("PSTREENODE", string.Empty, new[] { "TREE_NAME" }, new[] { tree }, TreeSyncHandler.MaxNodes)
                    .Rows.Cast<DataRow>()
                    .Where(r => DbValue.Date(r, "EFFDT") == effdt && DbValue.Text(r, "SETID") == DbValue.Text(placement, "SETID"))
                    .ToList();
                int number = DbValue.Int(placement, "TREE_NODE_NUM");
                var kids = nodes.Where(r => DbValue.Int(r, "PARENT_NODE_NUM") == number).OrderBy(r => DbValue.Int(r, "TREE_NODE_NUM")).ToList();
                var grantedTo = dataManager.QueryRecordRows("SCRTY_ACC_GRP", string.Empty, new[] { "TREE_NAME", "ACCESS_GROUP" }, new[] { tree, group }, GenericDefinitionReader.MaxRowsPerTable)
                    .Rows.Cast<DataRow>()
                    .OrderBy(r => DbValue.Text(r, "CLASSID"), StringComparer.Ordinal)
                    .Select(TreeSyncHandler.GrantedTo)
                    .ToList();
                trees.Add(new YamlMap()
                    .Set("tree", tree)
                    .Set("effective_date", effdt)
                    .Set("parent", DbValue.Text(placement, "PARENT_NODE_NAME"))
                    .Set("granted_to", grantedTo)
                    .Set("records", kids.Where(k => DbValue.Text(k, "TREE_NODE_TYPE") == "R").Select(k => DbValue.Text(k, "TREE_NODE")).ToList())
                    .Set("groups", kids.Where(k => DbValue.Text(k, "TREE_NODE_TYPE") == "G").Select(k => DbValue.Text(k, "TREE_NODE")).ToList()));
            }

            var doc = new YamlMap()
                .Set("access_group", group)
                .Set("description", DbValue.Text(d, "DESCR"))
                .Set("long_description", DbValue.LongText(d, "DESCRLONG"))
                .Set("trees", trees);
            string yaml =
                "# Generated by AppRefiner project sync from the access group (ACCESS_GRP_TBL) and the trees it's in (PSTREENODE).\n" +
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
