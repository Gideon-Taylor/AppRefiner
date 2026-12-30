using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.LiveProject;
using AppRefiner.ProjectSync.Usage;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// Components as <c>components/&lt;COMP&gt;.&lt;MKT&gt;/component.yaml</c>, beside the component's
    /// PeopleCode: properties and the pages on it, which is what the component itself stores. Its structure (the
    /// component buffer as App Designer's Structure tab shows it) and its subpages and secondary pages come from the
    /// pages' controls and the records' fields, so they aren't in the file: <see cref="ComponentStructure.Read"/>
    /// works them out from the database. Until 2026-12-29 the file had them as <c>structure</c>, <c>subpages</c> and
    /// <c>secondary_pages</c>, and changed whenever one of those pages or records did.
    /// </summary>
    public sealed class ComponentSyncHandler : IProjectSyncHandler
    {
        public const string ComponentFileName = "component.yaml";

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
                }).ToList());
            c?.Skip("loadloc", "saveloc"); // layout chrome
            // Classic components store fluid columns too: only a fluid component shows them.
            c?.Skip("comp_type", "smallffopt", "layoutmode", "incfooter", "incside", "incheader", "incsearch");

            warnings.AddRange(rows.Unused());
            string yaml =
                "# Generated by AppRefiner project sync from the component definition (PSPNLGRPDEFN, PSPNLGROUP).\n" +
                "# The file holds what the component itself stores: its buffer (the records and fields at each scroll\n" +
                "# level), subpages and secondary pages come from its pages and aren't listed.\n" +
                "# Codes not decoded yet are kept as *_code numbers.\n" +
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
    }
}
