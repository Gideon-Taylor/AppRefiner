using AppRefiner.Database;
using AppRefiner.LiveProject;
using AppRefiner.ProjectSync.Handlers;
using C = AppRefiner.Database.PSCLASSID;
using T = AppRefiner.ProjectSync.ProjectObjectType;

namespace AppRefiner.ProjectSync
{
    /// <summary>
    /// Which definition a synced file belongs to, and back: every file the handlers write has exactly one owner.
    /// <para>
    /// Files a handler writes beside its main file belong to the same definition: a record's <c>view*.sql</c>, a section's
    /// action <c>.sql</c> and <c>.xsl</c>, a query's <c>.sql</c>, a document's schemas, a data source's files, a template's
    /// files, both style sheet extensions. A page's <c>layout.txt</c> isn't written any more (2026-12-29) and is still the
    /// page's: a folder synced before has one, and it needs an owner to be removed with.
    /// </para>
    /// <para>
    /// The ids' keys (<see cref="DefinitionId"/>) are the project item's, except where an item packs values or leaves one out:
    /// <list type="bullet">
    /// <item>App Engine section (34): program, section, market, DBTYPE. The market is never blank (<c>GBL</c>); DBTYPE is the
    /// column's value: blank for all platforms (<c>default</c> in a project key), else the platform's digit.</item>
    /// <item>App Engine PeopleCode (43): those four and the step.</item>
    /// <item>Component record field PeopleCode (48): component, market, record, field, event.</item>
    /// <item>Component interface PeopleCode (42): interface, event; between them the property, after its collection if it is in one.</item>
    /// <item>Application class (58): the packages, then the class (no <c>OnExecute</c>).</item>
    /// <item>SQL object (30), HTML (51), connected query (91): the name only.</item>
    /// <item>Query (10): name, owner (blank when public). BI Publisher data source (88): type, id, owner (blank or not).</item>
    /// <item>Tree (12): SetID, set control value (either may be blank), tree, effective date. A tree's date is in its file
    /// name, so it is in the id. Everywhere else effective dates aren't in a path, so they aren't in the id.</item>
    /// <item>Portal registry entry (55): portal, <c>C</c> or <c>F</c>, the entry's own name. The folders above it are where
    /// it is, not what it is.</item>
    /// </list>
    /// </para>
    /// Case is kept as given, and ids are compared ordinally. Folder and fixed file names in a path match in any case.
    /// </summary>
    public static class DefinitionFiles
    {
        /// <summary>
        /// The definition a project-relative path (either slash) is a file of, or null: not a definition's file. Only paths
        /// a handler can write are accepted, under their current names (not <see cref="SyncPaths.FormerPath"/>'s). The
        /// guide, <c>.apprefiner/</c>, <c>.docs/</c>, <c>.refs/</c> and unknown folders are null.
        /// </summary>
        public static DefinitionId? FromPath(string relativePath)
        {
            string[] segments = relativePath.Replace('\\', '/').Split('/');
            if (segments.Any(s => s.Length == 0)) return null;
            foreach (var (kind, shape) in ByFolder[segments[0]])
            {
                if (Match(shape.Segments, segments) is not { } captured) continue;
                var keys = shape.Keys == null ? captured : shape.Keys(captured);
                if (keys != null && Valid(kind, keys)) return new DefinitionId(kind.Type, keys);
            }
            return null;
        }

        /// <summary>
        /// The definition a project item is written with, or null: the type isn't synced, or the item has no file (an
        /// application package, a service operation routing, whose key names only the routing). Items written in another
        /// definition's file give that definition: an index its record, a translate value its field, view SQL its record,
        /// a service operation's handlers and versions the operation, a document's formats the document. App Engine action
        /// SQL gives its program: its key doesn't say which section variant it is in.
        /// <para>
        /// A BI Publisher file item (87) gives the file's own id. When a template uses the file, sync writes it in the
        /// template's folder and <see cref="FromPath"/> gives the template; that can't be told from the item without the
        /// database.
        /// </para>
        /// <para>
        /// Two items export more than their id names. An App Engine section item with a blank market (or only the section's
        /// name) exports every variant of the section, although its id names one (market <c>GBL</c>). A tree item without
        /// a date exports the latest, whose file has its date, while the item's id has none.
        /// </para>
        /// A PeopleCode item with a key that has no value (null) has no id.
        /// </summary>
        public static DefinitionId? FromItem(LiveProjectItem item)
        {
            string ByClass(C id) => item.Keys.FirstOrDefault(k => k.ClassId == (int)id).Value?.Trim() ?? string.Empty;
            bool Has(C id) => item.Keys.Any(k => k.ClassId == (int)id);
            var values = item.Keys.Where(k => k.ClassId != 0).Select(k => k.Value?.Trim() ?? string.Empty).ToList();
            DefinitionId? Owner(int type, params string[] keys) => KindOf(type) is { } owner && Valid(owner, keys) ? new DefinitionId(type, keys) : null;

            switch (item.ObjectType)
            {
                // Written in another definition's file (ProjectSyncEngine.IncludedIn).
                case T.Index:
                    return Owner(T.Record, ByClass(C.RECORD));
                case T.TranslateValue:
                    return Owner(T.Field, Has(C.DBFIELD) ? ByClass(C.DBFIELD) : ByClass(C.FIELD));
                case T.ServiceOperationHandler or T.ServiceOperationVersion:
                    return Owner(T.ServiceOperation, values.Count > 0 ? values[0] : string.Empty);
                case T.XmlDocument or T.DocumentSchema or T.JsonDocument or T.HtmlDocument or T.RelationalDocument or T.DependencyDocument:
                    return item.Keys.Count >= 3 ? Owner(T.Document, item.Keys.Take(3).Select(k => k.Value?.Trim() ?? string.Empty).ToArray()) : null;
                case T.Sql:
                {
                    // SQLTYPE 2 is view text (with its record), 1 and 6 an App Engine action's SQL and XSLT; none is a SQL object.
                    string sqlId = item.Keys.FirstOrDefault(k => k.ClassId == (int)C.SQL).Value ?? string.Empty;
                    return ByClass(C.SQLTYPE) switch
                    {
                        "" or "0" => Owner(T.Sql, sqlId),
                        "2" => Owner(T.Record, sqlId),
                        // The SQLID starts with the program, padded to 12.
                        "1" or "6" => Owner(T.AppEngineProgram, sqlId.Length > 12 ? sqlId[..12] : sqlId),
                        _ => null,
                    };
                }
            }
            if (KindOf(item.ObjectType) is not { } kind) return null;

            // A program's file path has all its keys, unpacked, so the path says which program it is.
            if (kind.IsPeopleCode)
            {
                // Without a value a key would be left out of the path, which would then be another program's.
                if (item.Keys.Any(k => k.Value == null)) return null;
                var fields = PeopleCodeSyncHandler.ToProgramFields(item);
                return fields.Any(f => f.Item1 != 0) ? FromPath(PeopleCodeSyncHandler.PathFor(fields)) : null;
            }

            // The keys as the type's handler reads them.
            string[] keys = new string[kind.Classes.Length];
            for (int i = 0; i < keys.Length; i++)
            {
                keys[i] = kind.ByPosition ? i < values.Count ? values[i] : string.Empty
                    : Has(kind.Classes[i]) ? ByClass(kind.Classes[i])
                    : i == 0 && kind.FirstKeyByPosition && item.Keys.Count > 0 ? item.Keys[0].Value?.Trim() ?? string.Empty
                    : string.Empty;
            }
            switch (item.ObjectType)
            {
                case T.Field when !Has(C.FIELD) && Has(C.DBFIELD):
                    keys[0] = ByClass(C.DBFIELD);
                    break;
                case T.Component:
                    if (keys[1].Length == 0 && item.Keys.Count > 1) keys[1] = item.Keys[1].Value?.Trim() ?? string.Empty;
                    if (keys[1].Length == 0) keys[1] = DefaultMarket;
                    break;
                case T.Tree when keys[3].Length > 10:
                    keys[3] = keys[3][..10];
                    break;
                case T.ConnectedQuery when ByClass(C.OPRID).Length > 0:
                    return null; // private: not synced
                case T.AppEngineSection:
                {
                    // Section (8), market (3), DBTYPE (9) and the effective date in one value; a bare name is every variant.
                    var key = item.Keys.FirstOrDefault(k => k.ClassId == (int)C.AESECTION);
                    if (key.ClassId == 0 && item.Keys.Count > 1) key = item.Keys[1];
                    string packed = key.Value ?? string.Empty;
                    string Part(int start, int length) => packed.Length > start ? packed.Substring(start, Math.Min(length, packed.Length - start)).Trim() : string.Empty;
                    bool bare = packed.TrimEnd().Length <= 8;
                    string dbType = bare ? string.Empty : Part(11, 9);
                    keys[1] = bare ? packed.Trim() : Part(0, 8);
                    keys[2] = bare ? string.Empty : Part(8, 3);
                    if (keys[2].Length == 0 || keys[2].Equals(DefaultMarket, StringComparison.OrdinalIgnoreCase)) keys[2] = DefaultMarket;
                    keys[3] = AppEngineLayout.Platform(dbType) is { } platform ? DbTypeOf(platform) ?? dbType : string.Empty;
                    break;
                }
            }
            return Valid(kind, keys) ? new DefinitionId(kind.Type, keys) : null;
        }

        /// <summary>
        /// A project item of the definition that the handlers export, or null: no type of ours, keys that aren't the type's,
        /// or App Engine PeopleCode (43), which can't be exported without its effective date; the catalog supplies that item.
        /// A section's item has no date and exports the latest; its market is written <c>GBL</c> rather than blank, because
        /// a blank market means every market. Also null when a value is wider than its place in a packed key (a section
        /// over 8, its market over 3, its DBTYPE over 9; a component record field over 18): the key would be read wrongly.
        /// </summary>
        public static LiveProjectItem? ToItem(DefinitionId id)
        {
            if (KindOf(id.ObjectType) is not { } kind || !Valid(kind, id.Keys) || id.ObjectType == T.AppEnginePeopleCode) return null;
            var k = id.Keys;
            static LiveProjectKey Key(C classId, string value) => new((int)classId, value.Length == 0 ? " " : value);
            List<LiveProjectKey> keys;
            switch (id.ObjectType)
            {
                case T.AppEngineSection:
                    if (k[1].Length > 8 || k[2].Length > 3 || k[3].Length > 9) return null;
                    keys = new()
                    {
                        Key(C.AEAPPLICATIONID, k[0]),
                        Key(C.AESECTION, k[1].PadRight(8) + (k[2].Length == 0 ? DefaultMarket : k[2]).PadRight(3) + (k[3].Length == 0 ? "default" : k[3]).PadRight(9)),
                    };
                    break;
                case T.ComponentRecFieldPeopleCode:
                    // Four keys at most: the field (18) and the event share the last.
                    if (k[3].Length > 18) return null;
                    keys = new() { Key(C.COMPONENT, k[0]), Key(C.MARKET, k[1]), Key(C.RECORD, k[2]), Key(C.FIELD, k[3].PadRight(18) + k[4]) };
                    break;
                case T.ComponentInterfacePeopleCode:
                    keys = k.Select((value, i) => Key(i == 0 ? C.COMPONENTINTERFACE : i == k.Count - 1 ? C.METHOD : C.COMPINTFCPROPERTY, value)).ToList();
                    break;
                case T.AppPackagePeopleCode:
                    keys = k.Take(k.Count - 1).Select((package, i) => Key(kind.Classes[i], package)).Append(Key(C.APPLICATION_CLASS, k[^1])).ToList();
                    break;
                default:
                    keys = k.Select((value, i) => Key(kind.Classes[i], value)).ToList();
                    break;
            }
            // Keys the item has that the id doesn't need.
            if (id.ObjectType == T.Sql) keys.Add(Key(C.SQLTYPE, "0"));
            if (id.ObjectType == T.Html) keys.Add(Key(C.CONTTYPE, "4"));
            if (id.ObjectType == T.ConnectedQuery) keys.Add(Key(C.OPRID, string.Empty));
            return new LiveProjectItem { ObjectType = id.ObjectType, ObjectTypeName = kind.Name, Keys = keys };
        }

        /// <summary>Whether the path is a file of this definition.</summary>
        public static bool Owns(DefinitionId id, string relativePath) => id.Equals(FromPath(relativePath));

        /// <summary>Paths that differ only by case, each group once: on Windows they are one file.</summary>
        public static IReadOnlyList<IReadOnlyList<string>> CaseCollisions(IEnumerable<string> paths) =>
            paths.Select(p => p.Replace('\\', '/')).Distinct(StringComparer.Ordinal)
                .GroupBy(p => p, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => (IReadOnlyList<string>)g.ToList())
                .ToList();

        // ------------------------------------------------------------------ the table

        private const string DefaultMarket = "GBL";

        /// <summary>
        /// One file a type's handler writes. The pattern is the path's segments: a fixed name; <c>{}</c>, one value
        /// (<see cref="SyncPaths.Segment"/>), with the extension after it; <c>{.}</c>, values joined with dots
        /// (<see cref="SyncPaths.Joined"/>), <c>{.2}</c> exactly two; <c>?</c>, any file; <c>**</c>, any folders. The values
        /// found, in order, are the keys, unless <paramref name="Keys"/> works them out (null: not this file).
        /// </summary>
        private sealed record Shape(string Pattern, Func<IReadOnlyList<string>, IReadOnlyList<string>?>? Keys = null)
        {
            public string[] Segments { get; } = Pattern.Split('/');
        }

        /// <summary>
        /// A synced type: the class of each of its id's keys (the project item's, in order) and the files its handler writes.
        /// </summary>
        private sealed record Kind(int Type, string Name, C[] Classes, Shape[] Shapes)
        {
            /// <summary>Keys that may be blank; every other key has a value.</summary>
            public int[] MayBeBlank { get; init; } = Array.Empty<int>();

            /// <summary>The fewest keys an id has (an application class has one to three packages, component interface PeopleCode up to two properties).</summary>
            public int MinKeys { get; init; } = Classes.Length;

            /// <summary>The handler takes the item's keys in order, whatever their classes (the table-by-table handlers do).</summary>
            public bool ByPosition { get; init; }

            /// <summary>The handler takes the item's first key when none has the first class.</summary>
            public bool FirstKeyByPosition { get; init; } = true;

            public bool IsPeopleCode { get; init; }
        }

        private static Shape S(string pattern, Func<IReadOnlyList<string>, IReadOnlyList<string>?>? keys = null) => new(pattern, keys);

        private static Kind K(int type, string name, C[] classes, params Shape[] shapes) => new(type, name, classes, shapes);

        /// <summary>A type read table by table, or with keys <see cref="PSCLASSID"/> usage isn't confirmed for: by position.</summary>
        private static Kind G(int type, string name, C[] classes, params Shape[] shapes) => new(type, name, classes, shapes) { ByPosition = true };

        private static Kind Pc(int type, string name, C[] classes, params Shape[] shapes) => new(type, name, classes, shapes) { IsPeopleCode = true };

        private static C[] Of(params C[] classes) => classes;

        /// <summary>Where two shapes could read one path, the first listed wins: fixed names before values.</summary>
        private static readonly Kind[] Kinds =
        {
            K(T.Record, "Record", Of(C.RECORD), S("records/{}/record.yaml"), S("records/{}/{.}.sql", ViewSql)),
            Pc(T.RecordPeopleCode, "Record PeopleCode", Of(C.RECORD, C.FIELD, C.METHOD), S("records/{}/{.2}.pcode")),
            K(T.Field, "Field", Of(C.FIELD), S("fields/{}.yaml")),
            G(T.FieldFormat, "Field Format", Of(C.FORMATFAMILY), S("field_formats/{}.yaml")),
            K(T.Page, "Page", Of(C.PAGE), S("pages/{}/page.yaml"), S("pages/{}/layout.txt")),
            Pc(T.PagePeopleCode, "Page PeopleCode", Of(C.PAGE, C.METHOD), S("pages/{}/{}.pcode")),
            G(T.Menu, "Menu", Of(C.MENU), S("menus/{}/menu.yaml")),
            Pc(T.MenuPeopleCode, "Menu PeopleCode", Of(C.MENU, C.MENUBAR, C.MENUITEM, C.METHOD), S("menus/{}/{.3}.pcode")),
            K(T.Component, "Component", Of(C.COMPONENT, C.MARKET), S("components/{.2}/component.yaml")),
            Pc(T.ComponentPeopleCode, "Component PeopleCode", Of(C.COMPONENT, C.MARKET, C.METHOD), S("components/{.2}/{.1}.pcode")),
            Pc(T.ComponentRecordPeopleCode, "Component Record PeopleCode", Of(C.COMPONENT, C.MARKET, C.RECORD, C.METHOD), S("components/{.2}/{}/{.1}.pcode")),
            Pc(T.ComponentRecFieldPeopleCode, "Component Record Field PeopleCode", Of(C.COMPONENT, C.MARKET, C.RECORD, C.FIELD, C.METHOD), S("components/{.2}/{}/{.2}.pcode")),
            K(T.Query, "Query", Of(C.QRYNAME, C.OPRID),
                S("queries/{}.yaml", PublicQuery), S("queries/{}.sql", PublicQuery), S("queries/private/{}/{}.yaml", PrivateQuery), S("queries/private/{}/{}.sql", PrivateQuery))
                with { MayBeBlank = new[] { 1 } },
            K(T.ConnectedQuery, "Connected Query", Of(C.CONQRSNAME), S("connected_queries/{}.yaml")),
            K(T.TreeStructure, "Tree Structure", Of(C.TREE_STRCT_ID), S("tree_structures/{}.yaml")),
            K(T.Tree, "Tree", Of(C.SETID, C.SETCNTRLVALUE, C.TREE_NAME, C.EFFDT),
                S("trees/{.}.yaml", c => Tree(c, 0)), S("trees/{}/{.}.yaml", c => Tree(c, 1)), S("trees/{}/{}/{.}.yaml", c => Tree(c, 2)))
                with { MayBeBlank = new[] { 0, 1, 3 }, FirstKeyByPosition = false },
            K(T.AccessGroup, "Access Group", Of(C.ACCESS_GROUP), S("access_groups/{}.yaml")),
            G(T.Color, "Color", Of(C.COLORNAME), S("colors/{}.yaml")),
            G(T.Style, "Style", Of(C.STYLENAME), S("styles/{}.yaml")),
            K(T.Role, "Role", Of(C.ROLENAME), S("roles/{}.yaml")),
            K(T.PermissionList, "Permission List", Of(C.CLASS), S("permission_lists/{}.yaml")),
            G(T.ProcessDefinition, "Process Definition", Of(C.PRCSTYPE, C.PRCSNAME), S("process_definitions/{}/{}.yaml")),
            G(T.JobDefinition, "Job Definition", Of(C.PRCSJOBNAME), S("job_definitions/{}.yaml")),
            G(T.Recurrence, "Recurrence", Of(C.RECURNAME), S("recurrences/{}.yaml")),
            G(T.MessageCatalogEntry, "Message Catalog Entry", Of(C.MESSAGE_SET_NBR, C.MESSAGE_NBR), S("message_catalog/{}/{}.yaml")),
            K(T.Sql, "SQL", Of(C.SQL), S("sql/{.}.sql", SqlObject)),
            G(T.FileLayout, "File Layout", Of(C.FILELAYOUT), S("file_layouts/{}.yaml")),
            G(T.ComponentInterface, "Component Interface", Of(C.COMPONENTINTERFACE), S("component_interfaces/{}/component_interface.yaml")),
            Pc(T.ComponentInterfacePeopleCode, "Component Interface PeopleCode", Of(C.COMPONENTINTERFACE, C.COMPINTFCPROPERTY, C.COMPINTFCPROPERTY, C.METHOD), S("component_interfaces/{}/{.}.pcode"))
                with { MinKeys = 2 },
            K(T.AppEngineProgram, "App Engine Program", Of(C.AEAPPLICATIONID), S("app_engines/{}/program.yaml")),
            K(T.AppEngineSection, "App Engine Section", Of(C.AEAPPLICATIONID, C.AESECTION, C.MARKET, C.DBTYPE),
                S("app_engines/{}/{.}.section.yaml", Section), S("app_engines/{}/{.}.sql", c => SectionText(c, xslt: false)), S("app_engines/{}/{.}.xsl", c => SectionText(c, xslt: true)))
                with { MayBeBlank = new[] { 2, 3 } },
            Pc(T.AppEnginePeopleCode, "App Engine PeopleCode", Of(C.AEAPPLICATIONID, C.AESECTION, C.MARKET, C.DBTYPE, C.AESTEP), S("app_engines/{}/{.}.pcode", SectionPeopleCode))
                with { MayBeBlank = new[] { 3 } },
            G(T.Message, "Message", Of(C.MESSAGE), S("integration_broker/messages/{}.yaml")),
            G(T.MessageSchema, "Message Schema", Of(C.MESSAGE, C.MESSAGEVERSION), S("integration_broker/messages/{.2}.xsd")),
            Pc(T.MessagePeopleCode, "Message PeopleCode", Of(C.MESSAGE, C.METHOD), S("messages/{}/{}.pcode")),
            Pc(T.SubscriptionPeopleCode, "Subscription PeopleCode", Of(C.MESSAGE, C.SUBSCRIPTION, C.METHOD), S("messages/{}/subscriptions/{.2}.pcode")),
            K(T.Image, "Image", Of(C.IMAGE), S("images/{}", Image)),
            K(T.StyleSheet, "Style Sheet", Of(C.STYLESHEET), S("style_sheets/{}.css"), S("style_sheets/{}.yaml")),
            K(T.Html, "HTML", Of(C.HTML), S("html/{}.html")),
            G(T.PortalRegistry, "Portal Registry Entry", Of(C.PORTALDEFINITIONNAME, C.PORTALREFTYPE, C.PORTALOBJNAME),
                S("portal_registry/{}/**/{}/" + PortalRegistryLayout.FolderFileName, c => new[] { c[0], "F", c[1] }), S("portal_registry/{}/**/{}.yaml", c => new[] { c[0], "C", c[1] })),
            G(T.UrlDefinition, "URL Definition", Of(C.URL), S("url_definitions/{}.yaml")),
            Pc(T.AppPackagePeopleCode, "Application Package PeopleCode", Of(C.APPLICATION_PACKAGE, C.APPLICATION_PACKAGE1, C.APPLICATION_PACKAGE2, C.APPLICATION_CLASS),
                S("app_packages/{}/{}.pcode"), S("app_packages/{}/{}/{}.pcode"), S("app_packages/{}/{}/{}/{}.pcode"))
                with { MinKeys = 2 },
            G(T.Service, "Service", Of(C.SERVICENAME), S("integration_broker/services/{}.yaml")),
            G(T.ServiceOperation, "Service Operation", Of(C.OPERATIONNAME), S("integration_broker/service_operations/{}.yaml")),
            G(T.IbQueue, "IB Queue", Of(C.QUEUENAME), S("integration_broker/queues/{}.yaml")),
            G(T.BipTemplate, "BIP Template Definition", Of(C.TEMPLATE_ID), S("bi_publisher/templates/{}/?")),
            G(T.BipReport, "BIP Report Definition", Of(C.REPORT_DEFN_ID), S("bi_publisher/reports/{}.yaml")),
            G(T.BipFile, "BIP File Definition", Of(C.FILENAME), S("bi_publisher/files/{}/?")),
            G(T.BipDataSource, "BIP Data Source Definition", Of(C.DS_TYPE, C.DS_ID, C.DS_OPRID), S("bi_publisher/data_sources/{}/{.}/?", DataSource)) with { MayBeBlank = new[] { 2 } },
            G(T.Document, "Document", Of(C.LOGICALSCHEMAPACKAGE, C.LOGICALSCHEMA, C.VARIANT),
                S("integration_broker/documents/{}/{.2}.yaml"), S("integration_broker/documents/{}/{.2}.xsd"), S("integration_broker/documents/{}/{.2}.schema.json")),
            G(T.RelatedContentDefinition, "Related Content Definition", Of(C.PTCS_SERVICEID), S("related_content/services/{}.yaml")),
            G(T.RelatedContentService, "Related Content Service", Of(C.PORTAL_NAME, C.PORTAL_OBJNAME), S("related_content/content_references/{}/{}/related_content.yaml")),
            G(T.RelatedContentLayout, "Related Content Layout", Of(C.PORTAL_NAME, C.PORTAL_OBJNAME, C.PTCS_MENUID), S("related_content/content_references/{}/{}/{.1}.layout.yaml")),
            G(T.RelatedContentConfiguration, "Related Content Configuration", Of(C.PORTAL_NAME, C.PORTAL_OBJNAME, C.PTCS_SERVICEID, C.PTCS_INSTANCEID),
                S("related_content/content_references/{}/{}/{.2}.yaml")),
            G(T.SearchAttribute, "Search Attribute", Of(C.PTSF_SRCATTR_NAME), S("search/attributes/{}.yaml")),
            G(T.SearchDefinition, "Search Definition", Of(C.PTSF_SBO_NAME), S("search/definitions/{}.yaml")),
            G(T.SearchCategory, "Search Category", Of(C.PTSF_SRCCAT_NAME), S("search/categories/{}.yaml")),
        };

        private static readonly Dictionary<int, Kind> ByType = Kinds.ToDictionary(k => k.Type);

        /// <summary>The shapes by their top folder, in the table's order.</summary>
        private static readonly ILookup<string, (Kind Kind, Shape Shape)> ByFolder =
            Kinds.SelectMany(k => k.Shapes.Select(s => (k, s))).ToLookup(x => x.s.Segments[0], StringComparer.OrdinalIgnoreCase);

        private static Kind? KindOf(int type) => ByType.TryGetValue(type, out var kind) ? kind : null;

        private static bool Valid(Kind kind, IReadOnlyList<string> keys) =>
            keys.Count >= kind.MinKeys && keys.Count <= kind.Classes.Length
            && !keys.Where((key, i) => key.Trim().Length == 0 && !kind.MayBeBlank.Contains(i)).Any();

        // ------------------------------------------------------------------ reading a path

        /// <summary>The values a path has where the pattern has them, or null when it isn't the pattern's path.</summary>
        private static List<string>? Match(string[] pattern, string[] segments)
        {
            var found = new List<string>();
            int any = Array.IndexOf(pattern, "**");
            if (any < 0)
            {
                if (pattern.Length != segments.Length) return null;
                for (int i = 0; i < pattern.Length; i++)
                    if (!MatchSegment(pattern[i], segments[i], found)) return null;
                return found;
            }
            int after = pattern.Length - any - 1;
            if (segments.Length < any + after) return null;
            for (int i = 0; i < any; i++)
                if (!MatchSegment(pattern[i], segments[i], found)) return null;
            for (int i = 0; i < after; i++)
                if (!MatchSegment(pattern[any + 1 + i], segments[segments.Length - after + i], found)) return null;
            return found;
        }

        private static bool MatchSegment(string pattern, string segment, List<string> found)
        {
            if (pattern == "?") return true;
            if (!pattern.StartsWith('{')) return pattern.Equals(segment, StringComparison.OrdinalIgnoreCase);

            int close = pattern.IndexOf('}');
            string extension = pattern[(close + 1)..];
            if (segment.Length <= extension.Length || !segment.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) return false;
            string stem = segment[..^extension.Length];
            if (close == 1)
            {
                // With an extension the value was escaped together with it, so a name that is _ stays _ there.
                found.Add(extension.Length > 0 ? SyncPaths.Unescape(stem) : Value(stem));
                return true;
            }
            // {.} or {.N}: split first, then turn each part back into its value.
            string[] parts = stem.Split('.');
            if (close > 2 && parts.Length != int.Parse(pattern[2..close])) return false;
            found.AddRange(parts.Select(Value));
            return true;
        }

        /// <summary>The value a whole segment or a dotted part was written from; <c>_</c> is a blank value (the value <c>_</c> is written <c>%5F</c>).</summary>
        private static string Value(string written) => written == "_" ? string.Empty : SyncPaths.Unescape(written);

        private static readonly Dictionary<string, string> DbTypes =
            Enumerable.Range(0, 9).ToDictionary(n => SqlSyncHandler.PlatformName(n.ToString()), n => n.ToString(), StringComparer.OrdinalIgnoreCase);

        /// <summary>The DBTYPE a platform name in a file name is for (<see cref="SqlSyncHandler.PlatformName"/>), or null: not a platform, so a market.</summary>
        private static string? DbTypeOf(string platform)
        {
            if (DbTypes.TryGetValue(platform, out string? code)) return code;
            const string other = "DBTYPE";
            if (platform.Length <= other.Length || !platform.StartsWith(other, StringComparison.OrdinalIgnoreCase)) return null;
            code = platform[other.Length..];
            return DbTypes.ContainsValue(code) ? null : code; // a code with a name is written by its name
        }

        /// <summary><c>[.MKT][.PLATFORM]</c> after a name, as <see cref="SqlSyncHandler.VariantFileName"/> writes it.</summary>
        private static bool IsVariantSuffix(IReadOnlyList<string> parts)
        {
            // GBL is the market that isn't written.
            static bool IsMarket(string part) => part.Length > 0 && !part.Equals(DefaultMarket, StringComparison.OrdinalIgnoreCase);
            return parts.Count switch
            {
                0 => true,
                1 => DbTypeOf(parts[0]) != null || IsMarket(parts[0]),
                2 => IsMarket(parts[0]) && DbTypeOf(parts[1]) != null,
                _ => false,
            };
        }

        /// <summary><c>SECTION[.MKT][.PLATFORM]</c> (<see cref="AppEngineLayout.SectionParts"/>) as section, market, DBTYPE.</summary>
        private static string[]? SectionStem(IReadOnlyList<string> parts)
        {
            if (parts.Count is < 1 or > 3 || parts[0].Length == 0 || !IsVariantSuffix(parts.Skip(1).ToList())) return null;
            string? platform = DbTypeOf(parts[^1]);
            bool hasPlatform = parts.Count > 1 && platform != null;
            string market = parts.Count == 3 || (parts.Count == 2 && !hasPlatform) ? parts[1] : DefaultMarket;
            return new[] { parts[0], market, hasPlatform ? platform! : string.Empty };
        }

        private static IReadOnlyList<string>? Section(IReadOnlyList<string> c) =>
            SectionStem(c.Skip(1).ToList()) is { } stem ? stem.Prepend(c[0]).ToArray() : null;

        /// <summary><c>SECTION[.MKT][.PLATFORM].STEP.pcode</c>.</summary>
        private static IReadOnlyList<string>? SectionPeopleCode(IReadOnlyList<string> c) =>
            c.Count >= 3 && SectionStem(c.Skip(1).Take(c.Count - 2).ToList()) is { } stem ? stem.Prepend(c[0]).Append(c[^1]).ToArray() : null;

        private static readonly string[] SqlActions = new[] { "S", "D", "H", "W", "N" }.Select(type => AppEngineLayout.SqlActionName(type)!).ToArray();

        /// <summary>
        /// <c>SECTION[.MKT][.PLATFORM].STEP.Action[.MKT][.PLATFORM]</c>, an action's SQL or XSLT: its section. The action's
        /// name is followed by at most a market and a platform; the rightmost place that reads wins.
        /// </summary>
        private static IReadOnlyList<string>? SectionText(IReadOnlyList<string> c, bool xslt)
        {
            var parts = c.Skip(1).ToList();
            for (int i = parts.Count - 1; i >= Math.Max(2, parts.Count - 3); i--)
            {
                bool isAction = xslt ? parts[i].Equals("XSLT", StringComparison.OrdinalIgnoreCase) : SqlActions.Contains(parts[i], StringComparer.OrdinalIgnoreCase);
                if (!isAction || parts[i - 1].Length == 0 || !IsVariantSuffix(parts.Skip(i + 1).ToList())) continue;
                if (SectionStem(parts.Take(i - 1).ToList()) is { } stem) return stem.Prepend(c[0]).ToArray();
            }
            return null;
        }

        /// <summary><c>records/REC/view[.MKT][.PLATFORM].sql</c>.</summary>
        private static IReadOnlyList<string>? ViewSql(IReadOnlyList<string> c) =>
            c[1].Equals("view", StringComparison.OrdinalIgnoreCase) && IsVariantSuffix(c.Skip(2).ToList()) ? new[] { c[0] } : null;

        /// <summary><c>sql/NAME[.MKT][.PLATFORM].sql</c>: every variant is the SQL object's.</summary>
        private static IReadOnlyList<string>? SqlObject(IReadOnlyList<string> c) => IsVariantSuffix(c.Skip(1).ToList()) ? new[] { c[0] } : null;

        private static IReadOnlyList<string> PublicQuery(IReadOnlyList<string> c) => new[] { c[0], string.Empty };

        private static IReadOnlyList<string> PrivateQuery(IReadOnlyList<string> c) => new[] { c[1], c[0] };

        /// <summary>
        /// <c>trees/[SETID/[SETCNTRLVALUE/]]TREE[.EFFDT].yaml</c> (<see cref="TreeSyncHandler"/>): a set control value without
        /// a SetID is under <c>_</c>, and there is no folder for a blank value otherwise.
        /// </summary>
        private static IReadOnlyList<string>? Tree(IReadOnlyList<string> c, int folders)
        {
            // The folder nearest the file always has a value: a SetID alone, or the set control value.
            if (c.Count - folders is < 1 or > 2 || c.Skip(folders).Any(part => part.Length == 0) || (folders > 0 && c[folders - 1].Length == 0)) return null;
            return new[] { folders > 0 ? c[0] : string.Empty, folders > 1 ? c[1] : string.Empty, c[folders], c.Count - folders == 2 ? c[^1] : string.Empty };
        }

        /// <summary><c>images/NAME.ext</c>: the extension is what the bytes are, not part of the name.</summary>
        private static IReadOnlyList<string>? Image(IReadOnlyList<string> c)
        {
            int dot = c[0].LastIndexOf('.');
            return dot > 0 && dot < c[0].Length - 1 ? new[] { c[0][..dot] } : null;
        }

        /// <summary><c>bi_publisher/data_sources/TYPE/ID[.OPRID]/</c>.</summary>
        private static IReadOnlyList<string>? DataSource(IReadOnlyList<string> c) =>
            c.Count == 2 ? new[] { c[0], c[1], string.Empty } : c.Count == 3 && c[2].Length > 0 ? c.ToArray() : null;
    }
}
