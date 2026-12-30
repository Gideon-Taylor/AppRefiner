using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.ProjectSync.Handlers;
using AppRefiner.ProjectSync.Usage;
using PeopleCodeParser.SelfHosted.Lexing;
using PeopleCodeParser.SelfHosted.Nodes;
using PeopleCodeParser.SelfHosted.Visitors;
using System.Text.RegularExpressions;

namespace AppRefiner.ProjectSync.References
{
    /// <summary>What one program or SQL text refers to.</summary>
    public sealed class ReferenceScan
    {
        public HashSet<DefinitionReference> References { get; } = new();

        /// <summary>
        /// Class names used without a package that no specific import resolves. Only possible in
        /// files edited outside App Designer (it qualifies names on save); the loader tries the
        /// wildcard-imported packages for them.
        /// </summary>
        public HashSet<string> BareClassNames { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Package paths imported with <c>:*</c>, e.g. <c>PKG:SUB</c>.</summary>
        public List<string> WildcardPackages { get; } = new();

        public int ParseErrors { get; set; }
    }

    /// <summary>
    /// Finds the definitions PeopleCode and SQL text refer to:
    /// <list type="bullet">
    /// <item>app classes: imports, and every qualified class name used as a type, in
    ///   <c>create</c>, <c>extends</c>/<c>implements</c> and so on</item>
    /// <item>function libraries: <c>Declare Function X PeopleCode REC.FIELD Event</c></item>
    /// <item><c>SQL.X</c>, <c>HTML.X</c>, <c>Record.X</c>, <c>Field.X</c>, <c>Operation.X</c>, <c>Message.X</c>, <c>Image.X</c></item>
    /// <item>message catalog: <c>MsgGet</c>, <c>MsgGetText</c>, <c>MsgGetExplainText</c>, <c>MessageBox</c> with a literal set and number</item>
    /// <item>in SQL text: <c>%SQL(X)</c>, <c>%Table(X)</c> and <c>PS_X</c> table names</item>
    /// <item>in a synced record file: fields, subrecords, prompt tables, related records</item>
    /// <item>roles: <c>IsUserInRole("X")</c>; permission lists: <c>IsUserInPermissionList("X")</c>, and a role file's lists</item>
    /// <item>in a synced permission list file: the iScript programs it grants</item>
    /// <item>App Engine: <c>CallAppEngine("X")</c>; from program files their state / temp records, from section files the programs they call (call_program)</item>
    /// <item>pages: <c>Page.X</c>, and from a synced page file its subpages, secondary pages and the records its controls are bound
    ///   to; the components it's used in are looked up (<see cref="ScanUsage"/>)</item>
    /// <item>menus: <c>MenuName.X</c>, content reference targets, permission list pages; job definitions: a job step of type PSJob;
    ///   IB queues: <c>queue</c> in service operation versions</item>
    /// <item>components: <c>Component.X</c> and <c>ItemName.X</c> (a menu item, usually named for its component), content reference
    ///   targets, process definitions' components, permission list pages; from a synced component file its search records and
    ///   search-page messages; the records of its buffer are looked up (<see cref="ScanUsage"/>)</item>
    /// <item>component interfaces: <c>CompIntfc.X</c>, permission list grants; URL definitions: <c>URL.X</c>; field formats: a
    ///   synced field file's format family</item>
    /// <item>from the read-only PeopleTools files (component interfaces, styles, related content, Search Framework): see
    ///   <c>ScanToolsDefinition</c></item>
    /// </list>
    /// Names in strings (<c>CreateSQL("...")</c>, <c>CreateRecord(@("Record." | &amp;x))</c>) can't
    /// be known statically and are not found.
    /// </summary>
    public static class ReferenceScanner
    {
        /// <summary>REC.FIELD as a page control's value (a label could be anything).</summary>
        private static readonly Regex BoundField = new(@"^[A-Z0-9_#@$]+\.[A-Z0-9_#@$]+$", RegexOptions.Compiled);

        private static readonly Regex SqlMetaReference = new(
            @"%(?<meta>SQL|Table)\s*\(\s*(?<name>[A-Za-z0-9_#@$]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// A record's default table name, <c>PS_X</c> for record X, in plain SQL (views, SQL
        /// objects). Records with a custom SQLTABLENAME and PeopleTools tables (<c>PSRECDEFN</c>) aren't found.
        /// </summary>
        private static readonly Regex SqlTableName = new(
            @"(?<![A-Za-z0-9_#@$%])PS_(?<name>[A-Za-z0-9_#@$]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static ReferenceScan ScanPeopleCode(string text)
        {
            var scan = new ReferenceScan();
            var lexer = new PeopleCodeLexer(text);
            var parser = new PeopleCodeParser.SelfHosted.PeopleCodeParser(lexer.TokenizeAll());
            var program = parser.ParseProgram();
            scan.ParseErrors = parser.Errors.Count;

            var visitor = new Visitor(scan);
            program.Accept(visitor);
            visitor.ResolveBareNames();
            return scan;
        }

        public static ReferenceScan ScanSql(string text)
        {
            var scan = new ReferenceScan();
            foreach (Match match in SqlMetaReference.Matches(text))
            {
                var kind = match.Groups["meta"].Value.Equals("SQL", StringComparison.OrdinalIgnoreCase)
                    ? ReferenceKind.Sql
                    : ReferenceKind.Record;
                scan.References.Add(new DefinitionReference(kind, match.Groups["name"].Value.ToUpperInvariant()));
            }
            foreach (Match match in SqlTableName.Matches(text))
                scan.References.Add(new DefinitionReference(ReferenceKind.Record, match.Groups["name"].Value.ToUpperInvariant()));
            return scan;
        }

        /// <summary>
        /// What a synced <c>records/&lt;REC&gt;/record.yaml</c> refers to: its fields, subrecords,
        /// prompt tables, default-from records and related records (parent, language, query
        /// security, audit). Names starting with % (e.g. <c>%EDITTABLE</c>) are dynamic and skipped.
        /// </summary>
        public static ReferenceScan ScanRecordDefinition(string yaml)
        {
            var scan = new ReferenceScan();
            var document = SyncYaml.Deserializer.Deserialize<Handlers.RecordDocument>(yaml);
            if (document == null) return scan;

            void Add(ReferenceKind kind, string? name)
            {
                name = name?.Trim();
                if (!string.IsNullOrEmpty(name) && !name.StartsWith('%'))
                    scan.References.Add(new DefinitionReference(kind, name.ToUpperInvariant()));
            }

            Add(ReferenceKind.Record, document.ParentRecord);
            Add(ReferenceKind.Record, document.RelatedLanguageRecord);
            Add(ReferenceKind.Record, document.QuerySecurityRecord);
            Add(ReferenceKind.Record, document.AuditRecord);
            if (document.Query is { Length: > 0 } query)
                Add(ReferenceKind.Query, SyncPaths.Unescape(Path.GetFileNameWithoutExtension(query)));
            foreach (var field in document.Fields ?? new())
            {
                Add(field.Subrecord == true ? ReferenceKind.Record : ReferenceKind.Field, field.Name);
                Add(ReferenceKind.Record, field.PromptTable);
                if (field.DefaultFrom?.Split('.') is [var record, _]) Add(ReferenceKind.Record, record);
            }
            return scan;
        }

        /// <summary>A synced <c>fields/&lt;FIELD&gt;.yaml</c>: the field format family of a custom-format field.</summary>
        public static ReferenceScan ScanFieldDefinition(string yaml)
        {
            var scan = new ReferenceScan();
            var document = SyncYaml.Deserializer.Deserialize<Handlers.FieldDocument>(yaml);
            if (!string.IsNullOrWhiteSpace(document?.FormatFamily))
                scan.References.Add(new DefinitionReference(ReferenceKind.FieldFormat, document.FormatFamily.Trim().ToUpperInvariant()));
            return scan;
        }

        /// <summary>A synced <c>roles/&lt;ROLE&gt;.yaml</c>: its permission lists.</summary>
        public static ReferenceScan ScanRoleDefinition(string yaml)
        {
            var scan = new ReferenceScan();
            var document = SyncYaml.Deserializer.Deserialize<Handlers.RoleDocument>(yaml);
            foreach (string classId in document?.PermissionLists ?? new())
                if (!string.IsNullOrWhiteSpace(classId))
                    scan.References.Add(new DefinitionReference(ReferenceKind.PermissionList, classId.Trim().ToUpperInvariant()));
            return scan;
        }

        /// <summary>
        /// A synced <c>permission_lists/&lt;CLASSID&gt;.yaml</c>: the iScript programs its web
        /// library grants point at (<c>WEBLIB_X.FIELD.Event</c>) and the components of its pages
        /// (the menu item name, which is the component's name unless the menu renames it; the
        /// market isn't stored, so GBL), its menus and the component interfaces it grants. Service operations aren't followed.
        /// </summary>
        public static ReferenceScan ScanPermissionListDefinition(string yaml)
        {
            var scan = new ReferenceScan();
            var document = SyncYaml.Deserializer.Deserialize<Handlers.PermissionListDocument>(yaml);
            foreach (var weblib in document?.WebLibraries ?? new())
            {
                if (string.IsNullOrWhiteSpace(weblib.Weblib) || string.IsNullOrWhiteSpace(weblib.Field) || string.IsNullOrWhiteSpace(weblib.Event))
                    continue;
                scan.References.Add(new DefinitionReference(ReferenceKind.FunctionLibrary,
                    $"{weblib.Weblib.Trim().ToUpperInvariant()}.{weblib.Field.Trim().ToUpperInvariant()}.{weblib.Event.Trim()}"));
            }
            foreach (var page in document?.Pages ?? new())
            {
                if (ComponentName(page.Component, null) is string component)
                    scan.References.Add(new DefinitionReference(ReferenceKind.Component, component));
                if (!string.IsNullOrWhiteSpace(page.Menu))
                    scan.References.Add(new DefinitionReference(ReferenceKind.Menu, page.Menu.Trim().ToUpperInvariant()));
            }
            foreach (var ci in document?.ComponentInterfaces ?? new())
                if (!string.IsNullOrWhiteSpace(ci.ComponentInterface))
                    scan.References.Add(new DefinitionReference(ReferenceKind.ComponentInterface, ci.ComponentInterface.Trim().ToUpperInvariant()));
            return scan;
        }

        /// <summary>COMPONENT.MARKET for a reference, GBL when the market isn't known; null for a blank name.</summary>
        public static string? ComponentName(string? component, string? market)
        {
            component = component?.Trim();
            if (string.IsNullOrEmpty(component)) return null;
            market = market?.Trim();
            return $"{component.ToUpperInvariant()}.{(string.IsNullOrEmpty(market) ? "GBL" : market.ToUpperInvariant())}";
        }

        /// <summary>
        /// A synced curated definition file (Integration Broker, process scheduler, portal
        /// registry, App Engine, components), read as a YAML tree. Edges come from the format's key
        /// names, wherever they appear: app_class, message / uri_document (NAME.VERSION), operations,
        /// service, permission_lists, roles, iscript (WEBLIB_X.FIELD.Event.IScript_Y), record,
        /// search_record / add_search_record, call_program, a message_set + message_number pair
        /// (message catalog), components (process definitions), a map with menu + component
        /// (+ market: a content reference target), and a process of type Application Engine. With the file's
        /// <paramref name="relativePath"/>, also what the PeopleTools kinds name (<see cref="ScanToolsDefinition"/>).
        /// </summary>
        public static ReferenceScan ScanCuratedDefinition(string yaml, string? relativePath = null)
        {
            var scan = new ReferenceScan();
            object? root = SyncYaml.Deserializer.Deserialize<object>(yaml);

            void Add(ReferenceKind kind, string? name)
            {
                name = name?.Trim();
                if (string.IsNullOrEmpty(name)) return;
                // Names as stored: classes, function library events, and kinds whose names are mixed case.
                bool keepCase = kind is ReferenceKind.AppClass or ReferenceKind.FunctionLibrary or ReferenceKind.Style or ReferenceKind.Color
                    or ReferenceKind.ContentReference or ReferenceKind.RelatedContentDefinition;
                scan.References.Add(new DefinitionReference(kind, keepCase ? name : name.ToUpperInvariant()));
            }
            static string? Str(object? value) => value as string;
            static IEnumerable<string> Strings(object? value) =>
                value is IEnumerable<object> list ? list.OfType<string>() : Array.Empty<string>();

            if (root is IDictionary<object, object> top)
            {
                if (top.ContainsKey("service_operation") && top.TryGetValue("service", out var service))
                    Add(ReferenceKind.Service, Str(service));
                // A connected query file: the queries it joins.
                if (top.ContainsKey("connected_query") && top.TryGetValue("queries", out var joined) && joined is IEnumerable<object> entries)
                    foreach (var entry in entries.OfType<IDictionary<object, object>>())
                        if (entry.TryGetValue("query", out var joinedQuery)) Add(ReferenceKind.Query, Str(joinedQuery));
            }

            void Walk(object? node)
            {
                switch (node)
                {
                    case IDictionary<object, object> map:
                        if (map.TryGetValue("message_set", out var set) && map.TryGetValue("message_number", out var number)
                            && Str(set) is string s1 && Str(number) is string n1 && int.TryParse(s1, out int setNumber) && int.TryParse(n1, out int messageNumber))
                            Add(ReferenceKind.MessageCatalogEntry, $"{setNumber}.{messageNumber}");
                        // A content reference target (menu + component), a menu item (item + component) or a
                        // page's used_by entry (component + placements; in a file synced before 2026-12-29).
                        if ((map.ContainsKey("menu") || map.ContainsKey("item") || map.ContainsKey("placements")) && map.TryGetValue("component", out var targetComponent))
                            Add(ReferenceKind.Component, ComponentName(Str(targetComponent), map.TryGetValue("market", out var m) ? Str(m) : null));
                        if (map.ContainsKey("component") && map.TryGetValue("menu", out var targetMenu))
                            Add(ReferenceKind.Menu, Str(targetMenu));
                        // A process definition or job step: process + type.
                        if (map.TryGetValue("process", out var process) && map.TryGetValue("type", out var processType))
                        {
                            if (string.Equals(Str(processType), "Application Engine", StringComparison.OrdinalIgnoreCase))
                                Add(ReferenceKind.AppEngine, Str(process));
                            else if (string.Equals(Str(processType), "PSJob", StringComparison.OrdinalIgnoreCase))
                                Add(ReferenceKind.JobDefinition, Str(process));
                        }
                        foreach (var (key, value) in map)
                        {
                            switch (key as string)
                            {
                                case "app_class": Add(ReferenceKind.AppClass, Str(value)); break;
                                case "message":
                                case "uri_document":
                                    Add(ReferenceKind.Message, Str(value)?.Split('.')[0]); break;
                                case "operations": foreach (var o in Strings(value)) Add(ReferenceKind.ServiceOperation, o); break;
                                case "permission_lists": foreach (var p in Strings(value)) Add(ReferenceKind.PermissionList, p); break;
                                case "roles": foreach (var r in Strings(value)) Add(ReferenceKind.Role, r); break;
                                case "record":
                                case "search_record":
                                case "add_search_record":
                                case "prompt_table":
                                case "defines_record":
                                    Add(ReferenceKind.Record, Str(value)); break;
                                case "components": foreach (var c in Strings(value)) Add(ReferenceKind.Component, ComponentName(c, null)); break;
                                case "call_program": Add(ReferenceKind.AppEngine, Str(value)); break;
                                case "queue": Add(ReferenceKind.Queue, Str(value)); break;
                                // A BI Publisher data source (or a report's) built on a query.
                                case "query" when map.ContainsKey("data_source") || map.ContainsKey("type"):
                                    Add(ReferenceKind.Query, Str(value)); break;
                                // A BI Publisher data source built on a connected query.
                                case "connected_query" when map.ContainsKey("data_source") || map.ContainsKey("type"):
                                    Add(ReferenceKind.ConnectedQuery, Str(value)); break;
                                // Page files: embedded pages, and the records of field-bound controls (REC.FIELD).
                                case "subpage":
                                case "secondary_page":
                                case "opens":
                                    Add(ReferenceKind.Page, Str(value)); break;
                                case "edit_box" or "drop_down" or "long_edit" or "check_box" or "radio_button" or "image"
                                    or "push_button" or "html_area" or "group_box" or "chart" or "tree"
                                    when Str(value) is string bound && BoundField.IsMatch(bound):
                                    Add(ReferenceKind.Record, bound.Split('.')[0]); break;
                                case "iscript" when Str(value) is string s && s.Split('.') is { Length: >= 3 } parts:
                                    Add(ReferenceKind.FunctionLibrary, $"{parts[0].ToUpperInvariant()}.{parts[1].ToUpperInvariant()}.{parts[2]}");
                                    break;
                            }
                            Walk(value);
                        }
                        break;
                    case IEnumerable<object> list when node is not string:
                        foreach (var item in list) Walk(item);
                        break;
                }
            }
            Walk(root);
            if (relativePath != null && root is IDictionary<object, object> tools)
                ScanToolsDefinition(tools, relativePath.Replace('\\', '/'), Add);
            return scan;
        }

        /// <summary>
        /// What a page's or a component's file doesn't list, since a file holds only what its own definition stores, looked
        /// up in the database: the components a page is on, itself or through the pages that place it, and the records of
        /// a component's buffer (its pages' and their subpages' records). Files synced before 2026-12-29 listed both
        /// (<c>used_by</c>, <c>structure</c>), and <see cref="ScanCuratedDefinition"/> still reads those keys there. Any other
        /// file: nothing. What can't be read, or may be incomplete, is said in <paramref name="warnings"/>, and the rest
        /// still comes.
        /// </summary>
        public static ReferenceScan ScanUsage(string relativePath, IDataManager dataManager, List<string> warnings)
        {
            var scan = new ReferenceScan();
            string path = relativePath.Replace('\\', '/');
            string file = path[(path.LastIndexOf('/') + 1)..];
            if (DefinitionFiles.FromPath(path) is not { } id) return scan;
            try
            {
                if (id.ObjectType == ProjectObjectType.Page && id.Keys.Count == 1 && file.Equals(PageSyncHandler.PageFileName, StringComparison.OrdinalIgnoreCase))
                {
                    var problems = new List<string>();
                    foreach (var (component, market, _) in PageUsage.Components(id.Keys[0], new UsageReads(dataManager, GenericDefinitionReader.MaxRowsPerTable, problems)))
                        if (ComponentName(component, market) is string name) scan.References.Add(new DefinitionReference(ReferenceKind.Component, name));
                    warnings.AddRange(problems.Select(p => $"{path}: the components that use page {id.Keys[0]} may not all be found ({p})"));
                }
                else if (id.ObjectType == ProjectObjectType.Component && id.Keys.Count == 2 && file.Equals(ComponentSyncHandler.ComponentFileName, StringComparison.OrdinalIgnoreCase))
                {
                    var problems = new List<string>();
                    if (ComponentStructure.Read(dataManager, id.Keys[0], id.Keys[1], problems) is { } structure)
                        scan.References.UnionWith(ScanCuratedDefinition(SyncYaml.Serializer.Serialize(structure)).References);
                    warnings.AddRange(problems.Select(p => $"{path}: the records of component {id.Keys[0]}.{id.Keys[1]} may not all be found ({p})"));
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectSync references: usage lookup for {path} failed: {ex}");
                warnings.Add($"{path}: what uses it couldn't be looked up, so references through it may be missing ({ex.Message})");
            }
            return scan;
        }

        /// <summary>
        /// What the read-only PeopleTools files name beyond the generic keys: a component interface's component; a style's
        /// colors; a related content service's page, query and iScript; the content reference and services of related
        /// content on a content reference; a search definition's source query or connected query, attributes, queries,
        /// App Engine steps, components and records; a search category's search definitions and attributes; a search
        /// attribute's field.
        /// </summary>
        private static void ScanToolsDefinition(IDictionary<object, object> top, string path, Action<ReferenceKind, string?> add)
        {
            static string? Str(object? value) => value as string;
            static IEnumerable<IDictionary<object, object>> Maps(object? value) =>
                value is IEnumerable<object> list ? list.OfType<IDictionary<object, object>>() : Array.Empty<IDictionary<object, object>>();
            static IEnumerable<string> Strings(object? value) =>
                value is IEnumerable<object> list ? list.OfType<string>() : Array.Empty<string>();
            string? Get(IDictionary<object, object> map, string key) => map.TryGetValue(key, out var value) ? Str(value) : null;
            bool Under(string folder) => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase);

            if (Under("component_interfaces/"))
            {
                add(ReferenceKind.Component, ComponentName(Get(top, "component"), Get(top, "market")));
            }
            else if (Under("styles/"))
            {
                if (top.TryGetValue("colors", out var colors) && colors is IDictionary<object, object> sets)
                    foreach (var set in sets.Values.OfType<IDictionary<object, object>>())
                    {
                        add(ReferenceKind.Color, Get(set, "background"));
                        add(ReferenceKind.Color, Get(set, "foreground"));
                    }
            }
            else if (Under("related_content/services/"))
            {
                add(ReferenceKind.Page, Get(top, "page"));
                add(ReferenceKind.Query, Get(top, "query"));
                add(ReferenceKind.Component, ComponentName(Get(top, "component"), Get(top, "market")));
                // An iScript or PeopleCode function: record, field and event.
                if (Get(top, "record") is string record && Get(top, "field") is string field && Get(top, "event") is string ev)
                    add(ReferenceKind.FunctionLibrary, $"{record.Trim().ToUpperInvariant()}.{field.Trim().ToUpperInvariant()}.{ev.Trim()}");
            }
            else if (Under("related_content/content_references/"))
            {
                if (Get(top, "portal") is string portal && Get(top, "content_reference") is string cref)
                    add(ReferenceKind.ContentReference, $"{portal.Trim().ToUpperInvariant()}:{cref.Trim()}");
                add(ReferenceKind.RelatedContentDefinition, Get(top, "service"));
                add(ReferenceKind.Page, Get(top, "page"));
                add(ReferenceKind.Component, ComponentName(Get(top, "component"), null));
                // A layout's folders, each with its services, nested.
                void Folders(object? value)
                {
                    foreach (var folder in Maps(value))
                    {
                        foreach (var service in Maps(folder.TryGetValue("services", out var s) ? s : null))
                            add(ReferenceKind.RelatedContentDefinition, Get(service, "service"));
                        Folders(folder.TryGetValue("folders", out var f) ? f : null);
                    }
                }
                Folders(top.TryGetValue("folders", out var folders) ? folders : null);
                foreach (var location in Maps(top.TryGetValue("locations", out var l) ? l : null))
                    add(ReferenceKind.Page, Get(location, "page"));
            }
            else if (Under("search/definitions/"))
            {
                string? source = Get(top, "source");
                if (Get(top, "source_type") == "query") add(ReferenceKind.Query, source);
                else if (Get(top, "source_type") == "connected_query") add(ReferenceKind.ConnectedQuery, source);
                add(ReferenceKind.Query, Get(top, "delete_query"));
                foreach (var key in new[] { "pre_processing", "post_processing", "data_preparation" })
                    if (top.TryGetValue(key, out var step) && step is IDictionary<object, object> stepMap)
                        add(ReferenceKind.AppEngine, Get(stepMap, "app_engine"));
                foreach (var key in new[] { "attributes", "record_attributes", "attribute_hierarchy", "document_security_attributes", "attachments" })
                    foreach (var row in Maps(top.TryGetValue(key, out var rows) ? rows : null))
                    {
                        add(ReferenceKind.SearchAttribute, Get(row, "attribute"));
                        add(ReferenceKind.Query, Get(row, "query"));
                        add(ReferenceKind.Query, Get(row, "parent_query"));
                    }
                foreach (var component in Maps(top.TryGetValue("components", out var c) ? c : null))
                    add(ReferenceKind.Component, ComponentName(Get(component, "component"), Get(component, "market")));
                foreach (string record in Strings(top.TryGetValue("records", out var r) ? r : null))
                    add(ReferenceKind.Record, record);
            }
            else if (Under("search/categories/"))
            {
                foreach (var definition in Maps(top.TryGetValue("search_definitions", out var d) ? d : null))
                    add(ReferenceKind.SearchDefinition, Get(definition, "name"));
                foreach (var field in Maps(top.TryGetValue("display_fields", out var f) ? f : null))
                    add(ReferenceKind.SearchAttribute, Get(field, "attribute"));
                foreach (var key in new[] { "advanced_fields", "sort_fields" })
                    foreach (string attribute in Strings(top.TryGetValue(key, out var a) ? a : null))
                        add(ReferenceKind.SearchAttribute, attribute);
                foreach (var facet in Maps(top.TryGetValue("facets", out var fc) ? fc : null))
                    add(ReferenceKind.SearchAttribute, Get(facet, "name"));
            }
            else if (Under("search/attributes/"))
            {
                add(ReferenceKind.Field, Get(top, "field"));
            }
        }

        private sealed class Visitor : AstVisitorBase
        {
            private readonly ReferenceScan scan;
            private readonly Dictionary<string, string> importedClasses = new(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<string> bareNames = new(StringComparer.OrdinalIgnoreCase);

            public Visitor(ReferenceScan scan) => this.scan = scan;

            public override void VisitImport(ImportNode node)
            {
                if (node.ClassName != null)
                    importedClasses[node.ClassName] = node.FullPath;
                else if (node.PackagePath.Count > 0)
                    scan.WildcardPackages.Add(string.Join(":", node.PackagePath));
                base.VisitImport(node);
            }

            public override void VisitAppClassType(AppClassTypeNode node)
            {
                if (node.PackagePath.Count > 0)
                    scan.References.Add(new DefinitionReference(ReferenceKind.AppClass, node.QualifiedName));
                else if (node.ClassName.Length > 0)
                    bareNames.Add(node.ClassName);
                base.VisitAppClassType(node);
            }

            public override void VisitFunction(FunctionNode node)
            {
                if (node.FunctionType == FunctionType.PeopleCode
                    && !string.IsNullOrWhiteSpace(node.RecordName)
                    && !string.IsNullOrWhiteSpace(node.FieldName)
                    && !string.IsNullOrWhiteSpace(node.RecordEvent))
                {
                    scan.References.Add(new DefinitionReference(ReferenceKind.FunctionLibrary,
                        $"{node.RecordName!.ToUpperInvariant()}.{node.FieldName!.ToUpperInvariant()}.{node.RecordEvent}"));
                }
                base.VisitFunction(node);
            }

            public override void VisitMemberAccess(MemberAccessNode node)
            {
                if (!node.IsDynamic && node.Target is IdentifierNode target && node.MemberName.Length > 0)
                {
                    ReferenceKind? kind = target.Name.ToUpperInvariant() switch
                    {
                        "SQL" => ReferenceKind.Sql,
                        "HTML" => ReferenceKind.Html,
                        "RECORD" => ReferenceKind.Record,
                        "FIELD" => ReferenceKind.Field,
                        "IMAGE" => ReferenceKind.Image,
                        "OPERATION" => ReferenceKind.ServiceOperation,
                        "MESSAGE" => ReferenceKind.Message,
                        "COMPONENT" or "ITEMNAME" => ReferenceKind.Component,
                        "MENUNAME" => ReferenceKind.Menu,
                        "PAGE" or "PANEL" => ReferenceKind.Page,
                        "URL" => ReferenceKind.UrlDefinition,
                        "COMPINTFC" => ReferenceKind.ComponentInterface,
                        _ => null,
                    };
                    if (kind == ReferenceKind.Component)
                        scan.References.Add(new DefinitionReference(kind.Value, ComponentName(node.MemberName, null)!));
                    else if (kind != null)
                        scan.References.Add(new DefinitionReference(kind.Value, node.MemberName.ToUpperInvariant()));
                }
                base.VisitMemberAccess(node);
            }

            /// <summary><c>IsUserInRole("X", ...)</c>, <c>IsUserInPermissionList("X", ...)</c> and <c>CallAppEngine("X", ...)</c> with literal names.</summary>
            public override void VisitFunctionCall(FunctionCallNode node)
            {
                if (node.Function is IdentifierNode function)
                {
                    ReferenceKind? kind = function.Name.ToUpperInvariant() switch
                    {
                        "ISUSERINROLE" => ReferenceKind.Role,
                        "ISUSERINPERMISSIONLIST" => ReferenceKind.PermissionList,
                        "CALLAPPENGINE" => ReferenceKind.AppEngine,
                        _ => null,
                    };
                    if (kind != null)
                    {
                        foreach (var argument in node.Arguments)
                        {
                            if (argument is LiteralNode { LiteralType: LiteralType.String, Value: string name } && name.Trim().Length > 0)
                                scan.References.Add(new DefinitionReference(kind.Value, name.Trim().ToUpperInvariant()));
                        }
                    }

                    // Message catalog: (set, number) as literal arguments at a known position.
                    int? setArgument = function.Name.ToUpperInvariant() switch
                    {
                        "MSGGET" or "MSGGETTEXT" or "MSGGETEXPLAINTEXT" => 0,
                        "MESSAGEBOX" => 2,
                        _ => null,
                    };
                    if (setArgument is int at && node.Arguments.Count > at + 1
                        && IntegerLiteral(node.Arguments[at]) is long set && IntegerLiteral(node.Arguments[at + 1]) is long number)
                        scan.References.Add(new DefinitionReference(ReferenceKind.MessageCatalogEntry, $"{set}.{number}"));
                }
                base.VisitFunctionCall(node);
            }

            private static long? IntegerLiteral(ExpressionNode node) =>
                node is LiteralNode { LiteralType: LiteralType.Integer, Value: not null } literal
                    && long.TryParse(Convert.ToString(literal.Value, System.Globalization.CultureInfo.InvariantCulture), out long value)
                    ? value
                    : null;

            /// <summary>Qualifies bare names through specific imports; the rest go to the loader.</summary>
            public void ResolveBareNames()
            {
                foreach (string name in bareNames)
                {
                    if (importedClasses.TryGetValue(name, out string? qualified))
                        scan.References.Add(new DefinitionReference(ReferenceKind.AppClass, qualified));
                    else
                        scan.BareClassNames.Add(name);
                }
            }
        }
    }
}
