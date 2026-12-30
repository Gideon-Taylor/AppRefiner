using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.LiveProject;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// Definitions read table by table (see <see cref="GenericDefinitionReader"/>), where the tables
    /// vary by tools release: Integration Broker, process scheduler, portal registry. The rows are
    /// written in a curated format for the kind (<see cref="CuratedFormats"/>); stored values the
    /// format doesn't use are reported as sync warnings rather than written.
    /// </summary>
    public sealed class GenericDefinitionSyncHandler : IProjectSyncHandler
    {
        private readonly int objectType;
        private readonly Func<IReadOnlyList<string>, string> pathFor;
        private readonly Func<IReadOnlyList<string>, DefinitionRows, string, FormatResult> format;
        private readonly int? subjectKey;
        private readonly PrefixRule prefixRule;
        private readonly int[] alsoMatchKeys;
        private readonly Func<IReadOnlyList<string>, IDataManager, GenericDefinition, string>? resolvePath;
        private readonly Func<IReadOnlyList<string>, string>? notHere;
        private readonly List<string> warnings = new();

        /// <param name="pathFor">The file path from the keys alone.</param>
        /// <param name="format">Turns the rows into the file (given the keys and the path without .yaml).</param>
        /// <param name="subjectKey">Which key the prefix filter checks; default the last (the definition's own name).</param>
        /// <param name="alsoMatchKeys">Other keys that also pass the prefix filter for the definition.</param>
        /// <param name="resolvePath">
        /// When set, the path written on export, worked out from the definition and the database
        /// (the portal registry's folder chain); <paramref name="pathFor"/> stays the fallback.
        /// </param>
        /// <param name="notHere">
        /// Comment lines for the file's header (each starting "# " and ending in a line break) saying what about the
        /// definition another definition stores, so the file doesn't have it, and which tool gives it.
        /// </param>
        internal GenericDefinitionSyncHandler(string kind, int objectType, GenericDefinitionSpec spec, Func<IReadOnlyList<string>, string> pathFor,
            Func<IReadOnlyList<string>, DefinitionRows, string, FormatResult> format,
            int? subjectKey = null, Func<IReadOnlyList<string>, IDataManager, GenericDefinition, string>? resolvePath = null,
            PrefixRule prefixRule = PrefixRule.Name, int[]? alsoMatchKeys = null, Func<IReadOnlyList<string>, string>? notHere = null)
        {
            this.notHere = notHere;
            this.prefixRule = prefixRule;
            this.alsoMatchKeys = alsoMatchKeys ?? Array.Empty<int>();
            Kind = kind;
            this.objectType = objectType;
            Spec = spec;
            this.pathFor = pathFor;
            this.format = format;
            this.subjectKey = subjectKey;
            this.resolvePath = resolvePath;
        }

        public string Kind { get; }

        public GenericDefinitionSpec Spec { get; }

        public bool CanHandle(LiveProjectItem item) =>
            item.ObjectType == objectType && KeyValues(item) is { } keys && keys.All(k => k.Length > 0);

        /// <summary>Filtered by one key: the last (PRCSNAME for a process) unless the spec says otherwise.</summary>
        public SyncSubject Subject(LiveProjectItem item) => SubjectFor(KeyValues(item)!);

        internal SyncSubject SubjectFor(IReadOnlyList<string> keys) =>
            new(keys[subjectKey ?? keys.Count - 1], prefixRule, dm => GenericDefinitionReader.Read(dm, Spec, keys)?.LastUpdOprid)
            {
                OtherNames = alsoMatchKeys.Where(i => i < keys.Count).Select(i => keys[i]).ToList(),
            };

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager) =>
            Export(KeyValues(item)!, dataManager);

        public IReadOnlyList<string> TakeWarnings()
        {
            var taken = warnings.ToList();
            warnings.Clear();
            return taken;
        }

        public string PathFor(IReadOnlyList<string> keys) => pathFor(keys);

        internal IReadOnlyList<SyncFile> Export(IReadOnlyList<string> keys, IDataManager dataManager)
        {
            var definition = GenericDefinitionReader.Read(dataManager, Spec, keys);
            if (definition == null) return Array.Empty<SyncFile>();

            string yamlPath = resolvePath?.Invoke(keys, dataManager, definition) ?? pathFor(keys);
            string stem = yamlPath.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) ? yamlPath[..^5] : yamlPath;
            var rows = new DefinitionRows(definition);
            var result = format(keys, rows, stem);

            warnings.Clear(); // only the last export's notes (the reference loader never takes them)
            warnings.AddRange(rows.Unused());
            warnings.AddRange(definition.Tables.Where(t => t.Truncated)
                .Select(t => $"{t.RecName}: more than {GenericDefinitionReader.MaxRowsPerTable} rows, file is incomplete"));

            string yaml =
                $"# Generated by AppRefiner project sync from the {Kind.ToLowerInvariant()} definition.\n" +
                "# Codes not decoded yet are kept as *_code numbers.\n" +
                notHere?.Invoke(keys) +
                SyncYaml.Serializer.Serialize(result.Document);
            return new[] { new SyncFile(yamlPath, yaml) }.Concat(result.ExtraFiles).ToList();
        }

        /// <summary>The project item's key values, one per key column, or null if it has too few.</summary>
        private IReadOnlyList<string>? KeyValues(LiveProjectItem item)
        {
            var values = item.Keys.Where(k => k.ClassId != 0).Select(k => k.Value?.Trim() ?? string.Empty).ToList();
            return values.Count < Spec.KeyColumns.Count ? null : values.Take(Spec.KeyColumns.Count).ToList();
        }
    }

    /// <summary>The table-by-table definitions sync knows: tables, file layout and format.</summary>
    public static class GenericDefinitions
    {
        private static GenericDefinitionSpec Spec(string kind, string[] keys, params string[] tables) =>
            new(kind, keys, tables.Select(t => new GenericTableSpec(t)).ToList());

        // First table = the definition's own; the rest are read when they exist and have the key column(s).
        // Tables listed but not used by a format are still read, so data stored there is reported.
        public static readonly GenericDefinitionSyncHandler Service = new("Service", ProjectObjectType.Service,
            Spec("Service", new[] { "IB_SERVICENAME" }, "PSSERVICE"), // not PSSERVICEOPR: an operation's row, in the operation's file
            keys => SyncPaths.Relative("integration_broker", "services", keys[0] + ".yaml"),
            CuratedFormats.Service,
            notHere: keys =>
                "# The service's operations aren't listed here: each one's own file names its service.\n" +
                $"# find_usages service:{keys[0]} lists them.\n");

        public static readonly GenericDefinitionSyncHandler ServiceOperation = new("Service Operation", ProjectObjectType.ServiceOperation,
            Spec("Service Operation", new[] { "IB_OPERATIONNAME" },
                "PSOPERATION", "PSOPRVERDFN", "PSOPRHDLR", "PSOPERATIONAC", "PSOPERATIONAE", "PSOPERATIONCI",
                "PSOPERATIONURI", "PSOPRURIDATA", "PSOPRVERDFNPARM", "PSOPRVDCONTTYPE", "PSOPRVDPARMTYPE",
                "PSOPRGENRTGPARM", "PSOPRVERQUEPARM", "PSOPERATIONDMS", "PSSERVICEOPR", "PSIBRTNGDEFN",
                "PSIBRTNGSUBDEFN"), // not PSAUTHWS: a permission list's rows, in the permission list's file
            keys => SyncPaths.Relative("integration_broker", "service_operations", keys[0] + ".yaml"),
            CuratedFormats.ServiceOperation,
            notHere: keys =>
                "# Who may call the operation isn't here: a permission list's own file has what it may call (service_operations).\n" +
                $"# find_usages service_operation:{keys[0]} lists them. That none is listed here doesn't mean nobody may call it.\n");

        public static readonly GenericDefinitionSyncHandler Message = new("Message", ProjectObjectType.Message,
            Spec("Message", new[] { "MSGNAME" },
                "PSMSGDEFN", "PSMSGVER", "PSMSGREC", "PSMSGFLDOVR", "PSMSGPARTS", "PSMSGSCHEMA", "PSMSGNRSCHEMA"),
            keys => SyncPaths.Relative("integration_broker", "messages", keys[0] + ".yaml"),
            CuratedFormats.Message);

        public static readonly GenericDefinitionSyncHandler ProcessDefinition = new("Process Definition", ProjectObjectType.ProcessDefinition,
            Spec("Process Definition", new[] { "PRCSTYPE", "PRCSNAME" },
                "PRCSDEFN", "PRCSDEFNPNL", "PRCSDEFNGRP", "PRCSDEFNNOTIFY", "PRCSDEFNMESSAGE", "PRCSDEFNCNTDIST",
                "PRCSDEFNURL", "PRCSDEFNXFER", "PRCSDEFNCOND", "PRCSDEFNMETA", "PRCSDEFNURLKEY"),
            keys => SyncPaths.Relative("process_definitions", keys[0], keys[1] + ".yaml"),
            CuratedFormats.ProcessDefinition);

        public static readonly GenericDefinitionSyncHandler Recurrence = new("Recurrence", ProjectObjectType.Recurrence,
            Spec("Recurrence", new[] { "RECURNAME" }, "PRCSRECUR", "PRCSRECUREXEMPT", "PRCSRECURDATE"),
            keys => SyncPaths.Relative("recurrences", keys[0] + ".yaml"),
            CuratedFormats.Recurrence);

        /// <summary>
        /// Documents (logical schemas), keyed through the PSLSDEFNKEY_SBR subrecord: the definition and
        /// its compressed body (elements), the per-format physical schemas, the generated XSD / JSON
        /// schema (written beside the YAML) and the messages built on it.
        /// </summary>
        public static readonly GenericDefinitionSyncHandler Document = new("Document", ProjectObjectType.Document,
            new GenericDefinitionSpec("Document", new[] { "IB_PACKAGEID", "IB_SCHEMANAME", "IB_VARIANTNAME" },
                new[]
                {
                    new GenericTableSpec("PSLSDEFN"),
                    new GenericTableSpec("PSLSDEFNBODY"),
                    new GenericTableSpec("PSPHYSSCHDEFN"),
                    new GenericTableSpec("PSPHYSSCHBODY"),
                    new GenericTableSpec("PSDOCSCMADFN"),
                    new GenericTableSpec("PSDOCSCMADATA", ".xsd"),
                    new GenericTableSpec("PSDOCJSCMADATA", ".schema.json"),
                    new GenericTableSpec("PSLSDEPDEFN"),
                    new GenericTableSpec("PSLSDEPCHLDDFN"), // not PSMSGVER: a message's row, in the message's file
                }),
            keys => SyncPaths.Path("integration_broker", "documents", SyncPaths.Segment(keys[0]), SyncPaths.Joined(new[] { keys[1], keys[2] }, ".yaml")),
            CuratedFormats.Document,
            subjectKey: 1, // the document name, not its version
            alsoMatchKeys: new[] { 0 }, // or its package (documents named generically, e.g. INBOUND_URI, live in a prefixed package)
            notHere: keys =>
                "# The messages that use the document aren't listed here: each message's own file names its document.\n" +
                $"# find_usages document:{keys[0]}/{keys[1]}.{keys[2]} lists them.\n");

        /// <summary>Portal registry content references (C) and folders (F), nested like the portal.</summary>
        public static readonly GenericDefinitionSyncHandler PortalRegistry = new("Portal Registry Entry", ProjectObjectType.PortalRegistry,
            Spec("Portal Registry Entry", new[] { "PORTAL_NAME", "PORTAL_REFTYPE", "PORTAL_OBJNAME" },
                "PSPRSMDEFN", "PSPRSMPERM", "PSPRSMSYSATTR", "PSPRSMSYSATTRVL", "PSPRSMATTR", "PSPRSMATTRVAL",
                "PSPRSMNUI", "PSPRSMHIDDEN", "PSPRSMNAVINFO", "PSPRSMHPASGPGLT"),
            PortalRegistryLayout.FallbackPath,
            CuratedFormats.PortalEntry,
            subjectKey: 2, // the object name, not the portal (EMPLOYEE)
            resolvePath: PortalRegistryLayout.ResolvePath);

        /// <summary>Message catalog entries, one file each under their set; numbered, so the prefix filter doesn't apply.</summary>
        public static readonly GenericDefinitionSyncHandler MessageCatalog = new("Message Catalog Entry", ProjectObjectType.MessageCatalogEntry,
            Spec("Message Catalog Entry", new[] { "MESSAGE_SET_NBR", "MESSAGE_NBR" }, "PSMSGCATDEFN"),
            keys => SyncPaths.Relative("message_catalog", keys[0], keys[1] + ".yaml"),
            CuratedFormats.MessageCatalogEntry,
            prefixRule: PrefixRule.Any);

        public static readonly GenericDefinitionSyncHandler FileLayout = new("File Layout", ProjectObjectType.FileLayout,
            Spec("File Layout", new[] { "FLDDEFNNAME" }, "PSFLDDEFN", "PSFLDSEGDEFN", "PSFLDFIELDDEFN"),
            keys => SyncPaths.Relative("file_layouts", keys[0] + ".yaml"),
            CuratedFormats.FileLayout);

        public static readonly GenericDefinitionSyncHandler JobDefinition = new("Job Definition", ProjectObjectType.JobDefinition,
            Spec("Job Definition", new[] { "PRCSJOBNAME" },
                "PRCSJOBDEFN", "PRCSJOBITEM", "PRCSJOBPNL", "PRCSJOBGRP", "PRCSJOBMESSAGE", "PRCSJOBNOTIFY", "PRCSJOBCNTDIST"),
            keys => SyncPaths.Relative("job_definitions", keys[0] + ".yaml"),
            CuratedFormats.JobDefinition);

        /// <summary>Menus, beside the menu PeopleCode (menus/&lt;MENU&gt;/&lt;BAR&gt;.&lt;ITEM&gt;.&lt;Event&gt;.pcode).</summary>
        public static readonly GenericDefinitionSyncHandler Menu = new("Menu", ProjectObjectType.Menu,
            Spec("Menu", new[] { "MENUNAME" }, "PSMENUDEFN", "PSMENUITEM", "PSXFERITEM"),
            keys => SyncPaths.Relative("menus", keys[0], "menu.yaml"),
            CuratedFormats.Menu);

        public static readonly GenericDefinitionSyncHandler Queue = new("IB Queue", ProjectObjectType.IbQueue,
            Spec("IB Queue", new[] { "QUEUENAME" }, "PSQUEUEDEFN", "PSQUEUEPART", "PSQUEUEOVRD"),
            keys => SyncPaths.Relative("integration_broker", "queues", keys[0] + ".yaml"),
            CuratedFormats.Queue);

        public static readonly GenericDefinitionSyncHandler UrlDefinition = new("URL Definition", ProjectObjectType.UrlDefinition,
            Spec("URL Definition", new[] { "URL_ID" }, "PSURLDEFN"),
            keys => SyncPaths.Relative("url_definitions", keys[0] + ".yaml"),
            ToolsDefinitionFormats.UrlDefinition);

        /// <summary>Component interfaces, beside the CI PeopleCode (component_interfaces/&lt;CI&gt;/&lt;Method&gt;.pcode).</summary>
        public static readonly GenericDefinitionSyncHandler ComponentInterface = new("Component Interface", ProjectObjectType.ComponentInterface,
            Spec("Component Interface", new[] { "BCNAME" }, "PSBCDEFN", "PSBCITEM"),
            keys => SyncPaths.Relative("component_interfaces", keys[0], "component_interface.yaml"),
            ToolsDefinitionFormats.ComponentInterface);

        /// <summary>Styles (the Windows-client styles, not style sheets); names can have spaces.</summary>
        public static readonly GenericDefinitionSyncHandler Style = new("Style", ProjectObjectType.Style,
            Spec("Style", new[] { "STYLENAME" }, "PSSTYLEDEFN"),
            keys => SyncPaths.Relative("styles", keys[0] + ".yaml"),
            ToolsDefinitionFormats.Style);

        /// <summary>
        /// Colors: the project item's keys are COLORNAME and a blank OPRID, so only COLORNAME is a key
        /// here and the format picks the system-wide (blank OPRID) row.
        /// </summary>
        public static readonly GenericDefinitionSyncHandler Color = new("Color", ProjectObjectType.Color,
            Spec("Color", new[] { "COLORNAME" }, "PSCOLORDEFN"),
            keys => SyncPaths.Relative("colors", keys[0] + ".yaml"),
            ToolsDefinitionFormats.Color);

        public static readonly GenericDefinitionSyncHandler FieldFormat = new("Field Format", ProjectObjectType.FieldFormat,
            Spec("Field Format", new[] { "FORMATFAMILY" }, "PSFMTDEFN", "PSFMTITEM"),
            keys => SyncPaths.Relative("field_formats", keys[0] + ".yaml"),
            ToolsDefinitionFormats.FieldFormat);

        public static readonly GenericDefinitionSyncHandler RelatedContentDefinition = new("Related Content Definition", ProjectObjectType.RelatedContentDefinition,
            Spec("Related Content Definition", new[] { "PTCS_SERVICEID" }, "PSPTCSSRVDEFN", "PSPTCS_PARAMS"),
            keys => SyncPaths.Relative("related_content", "services", keys[0] + ".yaml"),
            ToolsDefinitionFormats.RelatedContentDefinition);

        /// <summary>Related content on a content reference: its settings, each assigned service and each menu layout, in one folder per content reference.</summary>
        public static readonly GenericDefinitionSyncHandler RelatedContentService = new("Related Content Service", ProjectObjectType.RelatedContentService,
            Spec("Related Content Service", new[] { "PORTAL_NAME", "PORTAL_OBJNAME" }, "PSPTCS_SRVCFG"),
            keys => SyncPaths.Relative("related_content", "content_references", keys[0], keys[1], "related_content.yaml"),
            ToolsDefinitionFormats.RelatedContentService,
            subjectKey: 1);

        public static readonly GenericDefinitionSyncHandler RelatedContentConfiguration = new("Related Content Configuration", ProjectObjectType.RelatedContentConfiguration,
            Spec("Related Content Configuration", new[] { "PORTAL_NAME", "PORTAL_OBJNAME", "PTCS_SERVICEID", "PTCS_INSTANCEID" },
                "PSPTCSSRVCONF", "PSPTCS_MAPFLDS"),
            keys => SyncPaths.Path("related_content", "content_references", SyncPaths.Segment(keys[0]), SyncPaths.Segment(keys[1]), SyncPaths.Joined(new[] { keys[2], keys[3] }, ".yaml")),
            ToolsDefinitionFormats.RelatedContentConfiguration,
            subjectKey: 1, // the content reference
            alsoMatchKeys: new[] { 2 }); // or the service

        public static readonly GenericDefinitionSyncHandler RelatedContentLayout = new("Related Content Layout", ProjectObjectType.RelatedContentLayout,
            Spec("Related Content Layout", new[] { "PORTAL_NAME", "PORTAL_OBJNAME", "PTCS_MENUID" },
                "PSPTCS_MENU_TBL", "PSPTCS_MNUFLDRS", "PSPTCS_MNULINKS", "PSPTCS_MENULOC"),
            keys => SyncPaths.Path("related_content", "content_references", SyncPaths.Segment(keys[0]), SyncPaths.Segment(keys[1]), SyncPaths.Joined(new[] { keys[2] }, ".layout.yaml")),
            ToolsDefinitionFormats.RelatedContentLayout,
            subjectKey: 1);

        public static readonly GenericDefinitionSyncHandler SearchAttribute = new("Search Attribute", ProjectObjectType.SearchAttribute,
            Spec("Search Attribute", new[] { "PTSF_SRCATTR_NAME" }, "PSPTSF_ATTRS"),
            keys => SyncPaths.Relative("search", "attributes", keys[0] + ".yaml"),
            ToolsDefinitionFormats.SearchAttribute);

        /// <summary>
        /// Search definitions. The PSPTSF_GN_* tables are read but not formatted (rows there are reported);
        /// deployment state (which nodes and engines it's deployed to) and language rows aren't read.
        /// </summary>
        public static readonly GenericDefinitionSyncHandler SearchDefinition = new("Search Definition", ProjectObjectType.SearchDefinition,
            Spec("Search Definition", new[] { "PTSF_SBO_NAME" },
                "PSPTSF_SD", "PSPTSF_SD_ATTR", "PSPTSF_SRCHATTR", "PSPTSF_SD_ATTRH", "PSPTSF_SD_SRACL", "PSPTSF_SD_DCATR",
                "PSPTSF_SD_DCACL", "PSPTSF_SD_PNLGP", "PSPTSF_RECORDS", "PSPTSF_ADD_PRMS", "PSPTSF_ATT_PROP", "PSPTSF_TMPLATES",
                "PSPTSF_GN_DCATR", "PSPTSF_GN_DSMAP", "PSPTSF_GN_DSPRC"),
            keys => SyncPaths.Relative("search", "definitions", keys[0] + ".yaml"),
            ToolsDefinitionFormats.SearchDefinition);

        /// <summary>Search categories. Facet filter values (PSPTSF_FACET_DT) are read but not formatted; deployment state and language rows aren't read.</summary>
        public static readonly GenericDefinitionSyncHandler SearchCategory = new("Search Category", ProjectObjectType.SearchCategory,
            Spec("Search Category", new[] { "PTSF_SRCCAT_NAME" },
                "PSPTSF_SRCCAT", "PSPTSF_SRCCATAT", "PSPTSF_CATDSPFD", "PSPTSF_CATADVFD", "PSPTSF_CATSRTFD", "PSPTSF_CATFACET", "PSPTSF_FACET_DT"),
            keys => SyncPaths.Relative("search", "categories", keys[0] + ".yaml"),
            ToolsDefinitionFormats.SearchCategory);

        public static IReadOnlyList<GenericDefinitionSyncHandler> All { get; } =
            new[] { Service, ServiceOperation, Message, Document, ProcessDefinition, Recurrence, PortalRegistry, MessageCatalog, FileLayout,
                JobDefinition, Menu, Queue, UrlDefinition, ComponentInterface, Style, Color, FieldFormat,
                RelatedContentDefinition, RelatedContentService, RelatedContentConfiguration, RelatedContentLayout,
                SearchAttribute, SearchDefinition, SearchCategory };
    }
}
