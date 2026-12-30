using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.LiveProject;
using System.Data;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// Components as <c>components/&lt;COMP&gt;.&lt;MKT&gt;/component.yaml</c>, beside the component's
    /// PeopleCode: properties, the pages on it, and its structure (the component buffer as App
    /// Designer's Structure tab shows it), worked out from the pages:
    /// <list type="bullet">
    /// <item>Pages are walked in order, field by field (PSPNLFIELD.FIELDNUM). Subpages and secondary
    /// pages are walked in place, their levels counted from the level they sit at.</item>
    /// <item>A grid (FIELDTYPE 19), scroll area (27) or scroll bar (10) starts a scroll one level
    /// down; its own row names the primary record (else the scroll's first non-derived record). Scrolls with the same primary record under the same parent are one scroll.</item>
    /// <item>A subpage's record (its "informational record") stands in for the subrecords its
    /// fields use.</item>
    /// <item>Related display fields (FIELDUSE bit 16) aren't in the buffer.</item>
    /// <item>A table or view brings every field of the record (subrecords expanded); a derived
    /// record only the fields placed on the pages.</item>
    /// </list>
    /// </summary>
    public sealed class ComponentSyncHandler : IProjectSyncHandler
    {
        public const string ComponentFileName = "component.yaml";

        // PSPNLFIELD.FIELDTYPE values the structure depends on. Grid, subpage and secondary pages are
        // confirmed against App Designer's Structure tab; scroll bar (labels "... Scroll Bar") and
        // scroll area are the codes seen in PSPNLFIELD, not yet checked against a structure.
        private const int Subpage = 11;
        private const int SecondaryPage = 18;      // secondary page control (no button)
        private const int SecondaryPageButton = 21; // push button that opens a secondary page
        private const int ScrollBar = 10;
        private const int Grid = 19;
        private const int ScrollArea = 27;
        private const int RelatedDisplay = 16;      // FIELDUSE bit

        private static readonly GenericDefinitionSpec Spec = new("Component", new[] { "PNLGRPNAME", "MARKET" },
            new[] { new GenericTableSpec("PSPNLGRPDEFN"), new GenericTableSpec("PSPNLGROUP") });

        private readonly List<string> warnings = new();

        public string Kind => "Component";

        public bool CanHandle(LiveProjectItem item) =>
            item.ObjectType == ProjectObjectType.Component && Keys(item).Name.Length > 0;

        public SyncSubject Subject(LiveProjectItem item) => SubjectFor(Keys(item).Name, Keys(item).Market);

        internal static SyncSubject SubjectFor(string name, string market) =>
            new(name, PrefixRule.Name, dm => GenericDefinitionReader.Read(dm, Spec, new[] { name, market })?.LastUpdOprid);

        public IReadOnlyList<string> TakeWarnings()
        {
            var taken = warnings.ToList();
            warnings.Clear();
            return taken;
        }

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager)
        {
            var (name, market) = Keys(item);
            return Export(name, market, dataManager);
        }

        public static string PathFor(string name, string market) =>
            SyncPaths.Path("components", SyncPaths.Joined(new[] { name, market }, ""), ComponentFileName);

        internal IReadOnlyList<SyncFile> Export(string name, string market, IDataManager dataManager)
        {
            warnings.Clear();
            var definition = GenericDefinitionReader.Read(dataManager, Spec, new[] { name, market });
            if (definition == null) return Array.Empty<SyncFile>();

            var rows = new DefinitionRows(definition);
            var c = rows.Row("PSPNLGRPDEFN");
            var pageRows = rows.Rows("PSPNLGROUP").OrderBy(p => p.Int("subitemnum") ?? 0).ToList();

            bool fluid = c?.Flag("fluidmode") == true;

            var builder = new StructureBuilder(dataManager, warnings);
            foreach (var page in pageRows)
                if (page.Text("pnlname") is string pageName) builder.WalkPage(pageName.Trim());

            var doc = new YamlMap()
                .Set("component", name)
                .Set("market", market)
                .Set("description", c?.Text("descr"))
                .Set("long_description", c?.Text("descrlong"))
                .Set("search_record", c?.Text("searchrecname"))
                .Set("add_search_record", c?.Text("addsrchrecname"))
                .Set("search_page", c?.Text("searchpnlname"))
                .Set("actions", Actions(c?.Int("actions") ?? 0))
                .Set("default_action_code", c?.Int("dfltaction"))
                .Set("primary_action_code", c?.Int("primaryaction"))
                .Set("default_search_type_code", c?.Int("dfltsrchtype") is > 0 and var st ? st : null)
                .Set("processing_mode", c?.Int("deferproc") is int deferred ? (deferred != 0 ? "deferred" : "interactive") : null)
                .Set("disable_save", c?.FlagIfSet("disablesave"))
                .Set("force_search", c?.FlagIfSet("forcesearch"))
                .Set("allow_action_mode_selection", c?.FlagIfSet("allowactmodesel"))
                .Set("include_navigation", c?.FlagIfSet("inclnavigation"))
                .Set("expert_entry", c?.FlagIfSet("expentryproc"))
                .Set("require_ssl", c?.FlagIfSet("reqsecuressl"))
                .Set("wsrp_compliant", c?.FlagIfSet("wsrpcompliant"))
                .Set("fluid", c?.FlagIfSet("fluidmode"))
                .Set("small_form_factor_optimized", fluid ? c?.FlagIfSet("smallffopt") : null)
                .Set("fluid_layout_mode_code", fluid ? FluidCode(c, "layoutmode") : null)
                .Set("fluid_header_code", fluid ? FluidCode(c, "incheader") : null)
                .Set("fluid_side_code", fluid ? FluidCode(c, "incside") : null)
                .Set("fluid_search_code", fluid ? FluidCode(c, "incsearch") : null)
                .Set("fluid_footer_code", fluid ? FluidCode(c, "incfooter") : null)
                .Set("fluid_component_type_code", fluid ? FluidCode(c, "comp_type") : null)
                // PNLGRPUSE on either kind, when it isn't the kind's default (1 classic, 0 fluid). It was fluid_use_code (fluid only).
                .Set("use_code", c?.Int("pnlgrpuse") is int use && use != (fluid ? 0 : 1) ? use : null)
                .Set("toolbar", c == null ? null : ComponentToolbar.ToolbarYaml(c.Int("showtbar") ?? 0, c.Int("tbarbtns") ?? 0))
                .Set("pagebar", c == null ? null : ComponentToolbar.PagebarYaml(c.Int("showtbar") ?? 0))
                .Set("multi_page_navigation", c == null ? null : ComponentToolbar.NavigationYaml(c.Int("pnlnavflags") ?? 0, c.Int("tbarbtns") ?? 0))
                .Set("search_messages", new YamlMap()
                    .Set("add_link", MessageRef(c, "addlinkmsgset", "addlinkmsgnum"))
                    .Set("search_link", MessageRef(c, "srchlinkmsgset", "srchlinkmsgnum"))
                    .Set("search_text", MessageRef(c, "srchtextmsgset", "srchtextmsgnum")))
                .Set("owner_id", c?.Text("objectownerid"))
                .Set("pages", pageRows.Select(p =>
                {
                    string? page = p.Text("pnlname");
                    string? itemName = p.Text("itemname");
                    return new YamlMap()
                        .Set("page", page)
                        .Set("item_name", itemName != null && itemName != page ? itemName : null)
                        .Set("label", p.Text("itemlabel"))
                        .Set("tab_label", p.Text("foldertablabel"))
                        .Set("hidden", p.FlagIfSet("hidden"));
                }).ToList())
                .Set("subpages", builder.Subpages)
                .Set("secondary_pages", builder.SecondaryPages)
                .Set("structure", builder.ToYaml());
            c?.Skip("loadloc", "saveloc"); // layout chrome
            // Classic components store fluid columns too: only a fluid component shows them.
            c?.Skip("comp_type", "smallffopt", "layoutmode", "incfooter", "incside", "incheader", "incsearch");

            warnings.AddRange(rows.Unused());
            string yaml =
                "# Generated by AppRefiner project sync from the component definition (PSPNLGRPDEFN, PSPNLGROUP)\n" +
                "# and its pages (PSPNLFIELD). structure is the component buffer: records and fields by scroll level,\n" +
                "# with the PeopleCode path to each scroll's rowset. Codes not decoded yet are kept as *_code numbers.\n" +
                SyncYaml.Serializer.Serialize(doc);
            return new[] { new SyncFile(PathFor(name, market), yaml) };
        }

        /// <summary>A fluid column not decoded yet, as a number when it isn't 0.</summary>
        private static int? FluidCode(RowView? c, string column) => c?.Int(column) is int code && code != 0 ? code : null;

        /// <summary>The top-level keys whose format changed on 2026-12-11 (named toolbar keys replaced the raw codes).</summary>
        public static readonly IReadOnlyList<string> ToolbarFormatKeys = new[] { "processing_mode", "toolbar", "pagebar", "multi_page_navigation" };

        /// <summary>
        /// A component.yaml in the format sync wrote before 2026-12-11 (<c>deferred_processing</c>, <c>toolbar: show_code /
        /// buttons_code</c>) rewritten with the keys sync writes now, as far as the old copy can tell: <c>processing_mode</c>,
        /// <c>toolbar</c> and <c>pagebar</c> (from the codes), and the history flags of <c>multi_page_navigation</c>. The old
        /// format didn't have PNLNAVFLAGS, so folder tabs and hyperlinks aren't there. Null when the text isn't an old-format
        /// component file. For the stale check: such a copy differs from a fresh sync by the format alone.
        /// </summary>
        public static string? UpgradeOldFormat(string yaml)
        {
            YamlDotNet.RepresentationModel.YamlMappingNode? root;
            try
            {
                var stream = new YamlDotNet.RepresentationModel.YamlStream();
                stream.Load(new StringReader(yaml));
                root = stream.Documents.Count == 1 ? stream.Documents[0].RootNode as YamlDotNet.RepresentationModel.YamlMappingNode : null;
            }
            catch (YamlDotNet.Core.YamlException ex)
            {
                Debug.Log($"ComponentSyncHandler: couldn't read a synced component copy to upgrade its format ({ex.Message})");
                return null;
            }
            if (root == null) return null;
            string? Scalar(YamlDotNet.RepresentationModel.YamlMappingNode map, string key) =>
                map.Children.FirstOrDefault(c => (c.Key as YamlDotNet.RepresentationModel.YamlScalarNode)?.Value == key).Value is YamlDotNet.RepresentationModel.YamlScalarNode s ? s.Value : null;
            var toolbar = root.Children.FirstOrDefault(c => (c.Key as YamlDotNet.RepresentationModel.YamlScalarNode)?.Value == "toolbar").Value as YamlDotNet.RepresentationModel.YamlMappingNode;
            if (Scalar(root, "component") == null || Scalar(root, "market") == null) return null;
            string? showText = toolbar == null ? null : Scalar(toolbar, "show_code"), buttonsText = toolbar == null ? null : Scalar(toolbar, "buttons_code");
            if (Scalar(root, "deferred_processing") == null && showText == null && buttonsText == null) return null;
            if (Scalar(root, "processing_mode") != null || root.Children.Keys.Any(k => (k as YamlDotNet.RepresentationModel.YamlScalarNode)?.Value is "pagebar" or "multi_page_navigation"))
                return null;
            int show = int.TryParse(showText, out int s1) ? s1 : 0, buttons = int.TryParse(buttonsText, out int b1) ? b1 : 0;

            var doc = new YamlMap();
            foreach (var (keyNode, valueNode) in root.Children)
            {
                string key = (keyNode as YamlDotNet.RepresentationModel.YamlScalarNode)?.Value ?? "";
                if (key == "deferred_processing") continue;
                if (key == "toolbar")
                {
                    doc["processing_mode"] = Scalar(root, "deferred_processing") == "true" ? "deferred" : "interactive";
                    if (showText != null || buttonsText != null) doc["toolbar"] = ComponentToolbar.ToolbarYaml(show, buttons);
                    if (showText != null) doc["pagebar"] = ComponentToolbar.PagebarYaml(show);
                    var history = new YamlMap()
                        .Set("page_navigation_in_history", SyncYaml.Flag((buttons & ComponentToolbar.PageNavigationInHistory) != 0))
                        .Set("return_to_last_page_in_history", SyncYaml.Flag((buttons & ComponentToolbar.ReturnToLastPageInHistory) != 0));
                    if (history.Count > 0) doc["multi_page_navigation"] = history;
                    continue;
                }
                doc[key] = YamlValue(valueNode);
            }
            if (!doc.ContainsKey("processing_mode")) doc["processing_mode"] = Scalar(root, "deferred_processing") == "true" ? "deferred" : "interactive";
            return SyncYaml.Serializer.Serialize(doc);
        }

        /// <summary>A YAML node as plain values (text, lists, ordered maps) for re-serializing.</summary>
        private static object? YamlValue(YamlDotNet.RepresentationModel.YamlNode node) => node switch
        {
            YamlDotNet.RepresentationModel.YamlScalarNode s => s.Value,
            YamlDotNet.RepresentationModel.YamlSequenceNode q => q.Children.Select(YamlValue).ToList(),
            YamlDotNet.RepresentationModel.YamlMappingNode m => m.Children.Aggregate(new YamlMap(), (map, c) =>
            {
                map[(c.Key as YamlDotNet.RepresentationModel.YamlScalarNode)?.Value ?? ""] = YamlValue(c.Value);
                return map;
            }),
            _ => null,
        };

        /// <summary>PSPNLGRPDEFN.ACTIONS bits, as for page access.</summary>
        private static List<string> Actions(int actions)
        {
            var names = new List<string>();
            if ((actions & 1) != 0) names.Add("add");
            if ((actions & 2) != 0) names.Add("update_display");
            if ((actions & 4) != 0) names.Add("update_display_all");
            if ((actions & 8) != 0) names.Add("correction");
            return names;
        }

        private static YamlMap? MessageRef(RowView? row, string setColumn, string numberColumn)
        {
            int? set = row?.Int(setColumn), number = row?.Int(numberColumn);
            return set is > 0 && number is > 0 ? new YamlMap().Set("message_set", set).Set("message_number", number) : null;
        }

        private static (string Name, string Market) Keys(LiveProjectItem item)
        {
            string Value(PSCLASSID id) => item.Keys.FirstOrDefault(k => k.ClassId == (int)id).Value?.Trim() ?? string.Empty;
            string name = Value(PSCLASSID.COMPONENT);
            if (name.Length == 0 && item.Keys.Count > 0) name = item.Keys[0].Value?.Trim() ?? string.Empty;
            string market = Value(PSCLASSID.MARKET);
            if (market.Length == 0 && item.Keys.Count > 1) market = item.Keys[1].Value?.Trim() ?? string.Empty;
            return (name, market.Length > 0 ? market : "GBL");
        }

        // ------------------------------------------------------------------ structure for pages

        private static readonly object StructureCacheLock = new();
        private static readonly Dictionary<string, (IDataManager DataManager, DateTime At, StructureBuilder Builder)> StructureCache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Drops every component structure kept for <see cref="PagePlacements"/> (each holds its component's pages and their
        /// records' fields): something was just saved, so the next export builds it from the database.
        /// </summary>
        internal static void ForgetStructures()
        {
            lock (StructureCacheLock) StructureCache.Clear();
        }

        /// <summary>
        /// Where <paramref name="page"/> sits in a component's buffer (level, scroll primary record,
        /// rowset path), once per place it's walked. The component's structure is built once and
        /// kept for 30 seconds, since syncing a project exports many pages of the same component.
        /// </summary>
        internal static List<(int Level, string? Scroll, string Rowset)> PagePlacements(string component, string market, string page, IDataManager dataManager)
        {
            string key = component + "." + market;
            StructureBuilder? builder = null;
            lock (StructureCacheLock)
            {
                foreach (var stale in StructureCache.Where(kv => DateTime.UtcNow - kv.Value.At > TimeSpan.FromSeconds(30)).Select(kv => kv.Key).ToList())
                    StructureCache.Remove(stale);
                if (StructureCache.TryGetValue(key, out var cached) && ReferenceEquals(cached.DataManager, dataManager))
                    builder = cached.Builder;
            }
            if (builder == null)
            {
                builder = new StructureBuilder(dataManager, new List<string>());
                var pages = dataManager.QueryRecordRows("PSPNLGROUP", string.Empty, new[] { "PNLGRPNAME", "MARKET" }, new[] { component, market },
                    GenericDefinitionReader.MaxRowsPerTable);
                foreach (var row in pages.Rows.Cast<DataRow>().OrderBy(r => DbValue.Int(r, "SUBITEMNUM")))
                    if (DbValue.Text(row, "PNLNAME") is { Length: > 0 } pageName) builder.WalkPage(pageName);
                builder.Finish();
                lock (StructureCacheLock) StructureCache[key] = (dataManager, DateTime.UtcNow, builder);
            }
            return builder.PlacementsOf(page);
        }

        // ------------------------------------------------------------------ structure

        /// <summary>One scroll of the buffer (level 0 is the component itself).</summary>
        private sealed class Scroll
        {
            public int Level { get; init; }
            public string? PrimaryRecord { get; set; }
            public Scroll? Parent { get; set; }
            /// <summary>Set when this scroll was merged into another (see AddField); follow it.</summary>
            public Scroll? ReplacedBy { get; set; }
            /// <summary>Records in order of first appearance, with the page fields seen on each.</summary>
            public List<(string Record, List<string> Fields)> Records { get; } = new();
            public List<Scroll> Children { get; } = new();

            public List<string> FieldsOf(string record)
            {
                foreach (var (r, fields) in Records)
                    if (r.Equals(record, StringComparison.OrdinalIgnoreCase)) return fields;
                var added = new List<string>();
                Records.Add((record, added));
                return added;
            }

            public Scroll ChildFor(string? primary)
            {
                var existing = primary == null ? null
                    : Children.FirstOrDefault(c => primary.Equals(c.PrimaryRecord, StringComparison.OrdinalIgnoreCase));
                if (existing != null) return existing;
                // Records are listed in the order their first field appears (as App Designer does),
                // so the primary record isn't added here; ToYaml adds it if no field brought it.
                var child = new Scroll { Level = Level + 1, PrimaryRecord = primary, Parent = this };
                Children.Add(child);
                return child;
            }
        }

        private sealed class RecordInfo
        {
            public int RecType { get; init; } = -1;
            /// <summary>All fields in record order, subrecords expanded.</summary>
            public List<string> Fields { get; } = new();
        }

        private sealed class StructureBuilder
        {
            private readonly IDataManager dataManager;
            private readonly List<string> warnings;
            private readonly Scroll level0 = new() { Level = 0 };
            private readonly Dictionary<string, List<DataRow>> pages = new(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, RecordInfo> records = new(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<int> unknownTypesWithPages = new();

            public StructureBuilder(IDataManager dataManager, List<string> warnings)
            {
                this.dataManager = dataManager;
                this.warnings = warnings;
            }

            public List<string> Subpages { get; } = new();
            public List<string> SecondaryPages { get; } = new();

            /// <summary>Every place a page was walked: the page and the scroll its level 0 landed in.</summary>
            public List<(string Page, Scroll Scroll)> Placements { get; } = new();

            /// <summary>Where <paramref name="page"/> sits in the buffer: its level, scroll primary record and rowset path, once per place.</summary>
            public List<(int Level, string? Scroll, string Rowset)> PlacementsOf(string page)
            {
                Finish();
                return Placements
                    .Where(p => p.Page.Equals(page, StringComparison.OrdinalIgnoreCase))
                    .Select(p => Current(p.Scroll))
                    .Distinct()
                    .Select(s => (s.Level, s.Level == 0 ? null : s.PrimaryRecord, RowsetOf(s)))
                    .Where(x => x.Item3 != null)
                    .Select(x => (x.Level, x.Item2, x.Item3!))
                    .ToList();
            }

            private static Scroll Current(Scroll scroll)
            {
                while (scroll.ReplacedBy != null) scroll = scroll.ReplacedBy;
                return scroll;
            }

            /// <summary>GetLevel0() for level 0, else the parent's path, the parent row and GetRowset(Scroll.PRIMARY); null if a primary isn't known.</summary>
            private static string? RowsetOf(Scroll scroll)
            {
                if (scroll.Level == 0 || scroll.Parent == null) return "GetLevel0()";
                if (scroll.PrimaryRecord == null || RowsetOf(scroll.Parent) is not string parent) return null;
                return $"{parent}({RowVariable(scroll.Level - 1)}).GetRowset(Scroll.{scroll.PrimaryRecord})";
            }

            private bool finished;

            /// <summary>Fills in primary records; done once, before anything reads the structure.</summary>
            public void Finish()
            {
                if (finished) return;
                finished = true;
                FillPrimaries(level0);
            }

            public void WalkPage(string page) => Walk(page, level0, substitute: null, new Stack<string>());

            /// <summary>
            /// Walks a page's fields with <paramref name="context"/> as its level 0. Levels below it are
            /// tracked per page: a field at OCCURSLEVEL n belongs to the latest scroll opened at n.
            /// Returns the context scroll, which is a different one if the walk merged it into a twin
            /// (see <see cref="AddField"/>).
            /// </summary>
            private Scroll Walk(string page, Scroll context, string? substitute, Stack<string> path)
            {
                if (path.Contains(page, StringComparer.OrdinalIgnoreCase) || path.Count > 8) return context;
                path.Push(page);
                var open = new List<Scroll> { context }; // open[n] = scroll at relative level n

                foreach (var row in Fields(page))
                {
                    int type = DbValue.Int(row, "FIELDTYPE");
                    int level = Math.Max(0, DbValue.Int(row, "OCCURSLEVEL"));
                    string record = DbValue.Text(row, "RECNAME");
                    string field = DbValue.Text(row, "FIELDNAME");
                    string subPage = DbValue.Text(row, "SUBPNLNAME");
                    int use = DbValue.Int(row, "FIELDUSE");

                    if (type is Grid or ScrollArea or ScrollBar && level >= 1)
                    {
                        var parent = open[Math.Min(level - 1, open.Count - 1)];
                        var scroll = parent.ChildFor(record.Length > 0 ? record : null);
                        if (open.Count > level) open.RemoveRange(level, open.Count - level);
                        while (open.Count < level) open.Add(open[^1]); // a skipped level: attach to the nearest
                        open.Add(scroll);
                        continue;
                    }

                    // A field deeper than any open scroll (a scroll control sync doesn't know): open one.
                    while (open.Count <= level) open.Add(open[^1].ChildFor(null));
                    if (open.Count > level + 1) open.RemoveRange(level + 1, open.Count - level - 1);
                    var target = open[level];

                    if (record.Length > 0 && field.Length > 0 && (use & RelatedDisplay) == 0)
                    {
                        string actual = substitute != null && Record(record).RecType == 3 ? substitute : record;
                        target = open[level] = AddField(target, actual, field);
                    }

                    if (subPage.Length == 0) continue;
                    if (type == Subpage)
                    {
                        AddOnce(Subpages, subPage);
                        target = open[level] = Walk(subPage, target, record.Length > 0 ? record : substitute, path);
                    }
                    else if (type is SecondaryPage or SecondaryPageButton)
                    {
                        AddOnce(SecondaryPages, subPage);
                        target = open[level] = Walk(subPage, target, null, path);
                    }
                    else if (unknownTypesWithPages.Add(type))
                    {
                        warnings.Add($"page {page}: field type {type} refers to page {subPage}; not followed (unknown control)");
                    }
                }
                path.Pop();
                Placements.Add((page, open[0]));
                return open[0];
            }

            /// <summary>
            /// Adds a page field to a scroll. A scroll whose control doesn't name its record (scroll
            /// areas) takes the first table or view it gets as its primary record; if its parent
            /// already has a scroll with that primary record (the same scroll on another page), the
            /// two are one: this one is merged into it, which is returned.
            /// </summary>
            private Scroll AddField(Scroll target, string record, string field)
            {
                var fields = target.FieldsOf(record);
                if (!fields.Contains(field, StringComparer.OrdinalIgnoreCase)) fields.Add(field);
                if (target.PrimaryRecord != null || target.Parent is not Scroll parent || Record(record).RecType is 2 or 3 or -1)
                    return target;

                target.PrimaryRecord = record;
                var twin = parent.Children.FirstOrDefault(c => c != target && record.Equals(c.PrimaryRecord, StringComparison.OrdinalIgnoreCase));
                if (twin == null) return target;
                parent.Children.Remove(target);
                MergeInto(twin, target);
                target.ReplacedBy = twin;
                return twin;
            }

            private static void MergeInto(Scroll into, Scroll from)
            {
                foreach (var (record, fields) in from.Records)
                {
                    var existing = into.FieldsOf(record);
                    foreach (var field in fields.Where(f => !existing.Contains(f, StringComparer.OrdinalIgnoreCase))) existing.Add(field);
                }
                foreach (var child in from.Children)
                {
                    string? primary = child.PrimaryRecord;
                    var twin = primary == null ? null
                        : into.Children.FirstOrDefault(c => primary.Equals(c.PrimaryRecord, StringComparison.OrdinalIgnoreCase));
                    if (twin != null)
                    {
                        MergeInto(twin, child);
                        child.ReplacedBy = twin;
                    }
                    else
                    {
                        child.Parent = into;
                        into.Children.Add(child);
                    }
                }
            }

            private static void AddOnce(List<string> list, string value)
            {
                if (!list.Contains(value, StringComparer.OrdinalIgnoreCase)) list.Add(value);
            }

            private List<DataRow> Fields(string page)
            {
                if (pages.TryGetValue(page, out var cached)) return cached;
                var table = dataManager.QueryRecordRows("PSPNLFIELD", string.Empty, new[] { "PNLNAME" }, new[] { page }, GenericDefinitionReader.MaxRowsPerTable);
                var rows = table.Rows.Cast<DataRow>().OrderBy(r => DbValue.Int(r, "FIELDNUM")).ToList();
                if (rows.Count == 0) warnings.Add($"page {page}: no fields found");
                pages[page] = rows;
                return rows;
            }

            private RecordInfo Record(string name)
            {
                if (records.TryGetValue(name, out var cached)) return cached;
                var defn = dataManager.QueryRecordRows("PSRECDEFN", string.Empty, new[] { "RECNAME" }, new[] { name }, 1);
                var info = new RecordInfo { RecType = defn.Rows.Count > 0 ? DbValue.Int(defn.Rows[0], "RECTYPE") : -1 };
                records[name] = info; // before expanding subrecords, so a cycle stops here
                var fields = dataManager.QueryRecordRows("PSRECFIELD", string.Empty, new[] { "RECNAME" }, new[] { name }, GenericDefinitionReader.MaxRowsPerTable);
                foreach (var row in fields.Rows.Cast<DataRow>().OrderBy(r => DbValue.Int(r, "FIELDNUM")))
                {
                    string field = DbValue.Text(row, "FIELDNAME");
                    if (field.Length == 0) continue;
                    if (DbValue.Text(row, "SUBRECORD") == "Y") info.Fields.AddRange(Record(field).Fields);
                    else info.Fields.Add(field);
                }
                return info;
            }

            public YamlMap ToYaml()
            {
                Finish();
                return ScrollYaml(level0, null);
            }

            /// <summary>A scroll without a named primary record takes its first non-derived record.</summary>
            private void FillPrimaries(Scroll scroll)
            {
                scroll.PrimaryRecord ??= scroll.Records.Select(r => r.Record).FirstOrDefault(r => Record(r).RecType is not (2 or -1));
                if (scroll.PrimaryRecord is string primary && scroll.Level > 0
                    && !scroll.Records.Any(r => r.Record.Equals(primary, StringComparison.OrdinalIgnoreCase)))
                    scroll.Records.Insert(0, (primary, new List<string>()));
                foreach (var child in scroll.Children) FillPrimaries(child);
            }

            private YamlMap ScrollYaml(Scroll scroll, string? parentPath)
            {
                string? rowset = scroll.Level == 0 ? "GetLevel0()"
                    : parentPath == null || scroll.PrimaryRecord == null ? null
                    : $"{parentPath}({RowVariable(scroll.Level - 1)}).GetRowset(Scroll.{scroll.PrimaryRecord})";

                var map = new YamlMap()
                    .Set("level", scroll.Level)
                    .Set("primary_record", scroll.PrimaryRecord)
                    .Set("rowset", rowset)
                    .Set("records", scroll.Records.Select(r =>
                    {
                        var info = Record(r.Record);
                        bool derived = info.RecType == 2;
                        // Derived: the fields on the pages, in record order. Tables and views: the whole row.
                        var fields = derived
                            ? info.Fields.Where(f => r.Fields.Contains(f, StringComparer.OrdinalIgnoreCase))
                                .Concat(r.Fields.Where(f => !info.Fields.Contains(f, StringComparer.OrdinalIgnoreCase))).ToList()
                            : info.Fields.Count > 0 ? info.Fields : r.Fields;
                        return new YamlMap()
                            .Set("record", r.Record)
                            .Set("type", info.RecType >= 0 ? RecordSyncHandler.RecordTypeName(info.RecType) : "not_found")
                            .Set("fields", fields);
                    }).ToList())
                    .Set("scrolls", scroll.Children.Select(c => ScrollYaml(c, rowset)).ToList());
                if (scroll.Level == 0) map.Remove("level");
                return map;
            }

            /// <summary>Level 0 has one row; deeper rows are &amp;r1, &amp;r2...</summary>
            private static string RowVariable(int level) => level == 0 ? "1" : $"&r{level}";
        }
    }
}
