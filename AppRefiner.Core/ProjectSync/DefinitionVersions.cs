using AppRefiner.Database;
using AppRefiner.LiveProject;
using AppRefiner.ProjectSync.Handlers;
using AppRefiner.ProjectSync.References;

namespace AppRefiner.ProjectSync
{
    /// <summary>
    /// Where a definition's VERSION lives: a PeopleTools definition table and the key columns that
    /// identify the definition there. Every save stamps the row's VERSION from the PSVERSION counter,
    /// so "VERSION greater than the highest seen at the last sync" means "saved since then".
    /// </summary>
    /// <param name="Prefix">
    /// Match the definition's key values as a prefix of the row's (PSPCMPROG: an app class item has
    /// no METHOD key; a reference names fewer levels than the seven OBJECTVALUEs).
    /// </param>
    /// <param name="Table">The record (PSPCMPROG, PRCSDEFN = PS_PRCSDEFN, ...).</param>
    /// <param name="UpdateColumn">
    /// The record has no VERSION: track this date-time column instead, as whole seconds since 2000
    /// (rows updated in a later second than the last sync's highest count as changed).
    /// </param>
    public sealed record VersionSource(string Table, string[] KeyColumns, bool Prefix = false, string? UpdateColumn = null)
    {
        /// <summary>The highest version (or update minute) now, and the keys of rows changed after <paramref name="after"/>.</summary>
        public (int Max, System.Data.DataTable Changed) Read(IDataManager dataManager, int after, int maxRows) => UpdateColumn != null
            ? dataManager.GetDefinitionUpdateChanges(Table, KeyColumns, UpdateColumn, after, maxRows)
            : dataManager.GetDefinitionVersionChanges(Table, KeyColumns, after, maxRows);
    }

    /// <summary>
    /// Incremental sync: which definitions changed since the last sync, from the definition tables'
    /// VERSION columns. A definition whose type has no version source (message catalog entries,
    /// process definitions, IB queues, documents...) always counts as changed.
    /// </summary>
    /// <remarks>
    /// A definition file can include data from other tables (a record file shows its fields' types and
    /// lengths from PSDBFIELD); only the definition's own table is checked, so such a change shows up
    /// on the next full sync. Verified against CR92U022 (8.61): each table's highest VERSION equals
    /// its PSVERSION counter (PSPCMPROG = PCM, PSSQLDEFN = SRM, PSPACKAGEDEFN = APM, ...).
    /// </remarks>
    public static class DefinitionVersions
    {
        /// <summary>More changed rows than this in one table: treat every definition of it as changed.</summary>
        public const int MaxChangedRows = 20000;

        private static readonly VersionSource PeopleCode = new("PSPCMPROG",
            new[] { "OBJECTVALUE1", "OBJECTVALUE2", "OBJECTVALUE3", "OBJECTVALUE4", "OBJECTVALUE5", "OBJECTVALUE6", "OBJECTVALUE7" }, Prefix: true);
        private static readonly VersionSource Records = new("PSRECDEFN", new[] { "RECNAME" });
        private static readonly VersionSource Fields = new("PSDBFIELD", new[] { "FIELDNAME" });
        private static readonly VersionSource Pages = new("PSPNLDEFN", new[] { "PNLNAME" });
        private static readonly VersionSource Menus = new("PSMENUDEFN", new[] { "MENUNAME" });
        private static readonly VersionSource Components = new("PSPNLGRPDEFN", new[] { "PNLGRPNAME", "MARKET" }, Prefix: true);
        private static readonly VersionSource Queries = new("PSQRYDEFN", new[] { "QRYNAME" });
        private static readonly VersionSource ConnectedQueries = new("PSCONQRSDEFN", new[] { "CONQRSNAME" });
        private static readonly VersionSource Trees = new("PSTREEDEFN", new[] { "TREE_NAME" });
        private static readonly VersionSource Roles = new("PSROLEDEFN", new[] { "ROLENAME" });
        private static readonly VersionSource Sql = new("PSSQLDEFN", new[] { "SQLID", "SQLTYPE" }, Prefix: true);
        private static readonly VersionSource AePrograms = new("PSAEAPPLDEFN", new[] { "AE_APPLID" });
        private static readonly VersionSource AeSections = new("PSAESECTDEFN", new[] { "AE_APPLID", "AE_SECTION" }, Prefix: true);
        private static readonly VersionSource Content = new("PSCONTDEFN", new[] { "CONTNAME" });
        private static readonly VersionSource StyleSheets = new("PSSTYLSHEETDEFN", new[] { "STYLESHEETNAME" });
        private static readonly VersionSource PermissionLists = new("PSCLASSDEFN", new[] { "CLASSID" });
        private static readonly VersionSource BipReports = new("PSXPRPTDEFN", new[] { "REPORT_DEFN_ID" });
        private static readonly VersionSource Operations = new("PSOPERATION", new[] { "IB_OPERATIONNAME" });
        private static readonly VersionSource PortalEntries = new("PSPRSMDEFN", new[] { "PORTAL_NAME", "PORTAL_REFTYPE", "PORTAL_OBJNAME" });
        private static readonly VersionSource Routings = new("PSIBRTNGDEFN", new[] { "IB_OPERATIONNAME" });
        private static readonly VersionSource OperationVersions = new("PSOPRVERDFN", new[] { "IB_OPERATIONNAME" });
        private static readonly VersionSource Services = new("PSSERVICE", new[] { "IB_SERVICENAME" });
        private static readonly VersionSource Messages = new("PSMSGDEFN", new[] { "MSGNAME" });
        private static readonly VersionSource ProcessDefinitions = new("PRCSDEFN", new[] { "PRCSTYPE", "PRCSNAME" });
        private static readonly VersionSource JobDefinitions = new("PRCSJOBDEFN", new[] { "PRCSJOBNAME" });
        private static readonly VersionSource Recurrences = new("PRCSRECUR", new[] { "RECURNAME" });
        private static readonly VersionSource FileLayouts = new("PSFLDDEFN", new[] { "FLDDEFNNAME" });
        private static readonly VersionSource Queues = new("PSQUEUEDEFN", new[] { "QUEUENAME" });
        private static readonly VersionSource Documents = new("PSLSDEFN", new[] { "IB_PACKAGEID", "IB_SCHEMANAME", "IB_VARIANTNAME" });
        private static readonly VersionSource TreeStructures = new("PSTREESTRCT", new[] { "TREE_STRCT_ID" });
        private static readonly VersionSource UrlDefinitions = new("PSURLDEFN", new[] { "URL_ID" });
        private static readonly VersionSource ComponentInterfaces = new("PSBCDEFN", new[] { "BCNAME" });
        private static readonly VersionSource Styles = new("PSSTYLEDEFN", new[] { "STYLENAME" });
        private static readonly VersionSource Colors = new("PSCOLORDEFN", new[] { "COLORNAME" });
        private static readonly VersionSource FieldFormats = new("PSFMTDEFN", new[] { "FORMATFAMILY" });
        private static readonly VersionSource RelatedContentDefinitions = new("PSPTCSSRVDEFN", new[] { "PTCS_SERVICEID" });
        private static readonly VersionSource RelatedContentServices = new("PSPTCS_SRVCFG", new[] { "PORTAL_NAME", "PORTAL_OBJNAME" });
        // Matched on the first three keys: the instance id is a number, which may not come back as the item's text.
        private static readonly VersionSource RelatedContentConfigurations = new("PSPTCSSRVCONF",
            new[] { "PORTAL_NAME", "PORTAL_OBJNAME", "PTCS_SERVICEID", "PTCS_INSTANCEID" }, Prefix: true);
        private static readonly VersionSource RelatedContentLayouts = new("PSPTCS_MENU_TBL", new[] { "PORTAL_NAME", "PORTAL_OBJNAME", "PTCS_MENUID" });
        private static readonly VersionSource SearchAttributes = new("PSPTSF_ATTRS", new[] { "PTSF_SRCATTR_NAME" });
        private static readonly VersionSource SearchDefinitions = new("PSPTSF_SD", new[] { "PTSF_SBO_NAME" });
        private static readonly VersionSource SearchCategories = new("PSPTSF_SRCCAT", new[] { "PTSF_SRCCAT_NAME" });
        private static readonly VersionSource MessageCatalog = new("PSMSGCATDEFN", new[] { "MESSAGE_SET_NBR", "MESSAGE_NBR" }, UpdateColumn: "LAST_UPDATE_DTTM");

        /// <summary>Every table tracked, for reading the current highest versions.</summary>
        public static IReadOnlyList<VersionSource> AllSources { get; } = new[]
        {
            PeopleCode, Records, Fields, Pages, Menus, Components, Queries, Trees, Roles, Sql,
            AePrograms, AeSections, Content, StyleSheets, PermissionLists, BipReports, Operations, PortalEntries,
            Routings, OperationVersions, Services, Messages, ProcessDefinitions, JobDefinitions, Recurrences,
            FileLayouts, Queues, Documents, TreeStructures, MessageCatalog, ConnectedQueries,
            UrlDefinitions, ComponentInterfaces, Styles, Colors, FieldFormats, RelatedContentDefinitions, RelatedContentServices,
            RelatedContentConfigurations, RelatedContentLayouts, SearchAttributes, SearchDefinitions, SearchCategories,
        };

        private static readonly HashSet<int> PeopleCodeTypes = new()
        {
            ProjectObjectType.RecordPeopleCode, ProjectObjectType.MenuPeopleCode, ProjectObjectType.MessagePeopleCode,
            ProjectObjectType.SubscriptionPeopleCode, ProjectObjectType.ComponentInterfacePeopleCode,
            ProjectObjectType.AppEnginePeopleCode, ProjectObjectType.PagePeopleCode, ProjectObjectType.ComponentPeopleCode,
            ProjectObjectType.ComponentRecordPeopleCode, ProjectObjectType.ComponentRecFieldPeopleCode,
            ProjectObjectType.AppPackagePeopleCode,
        };

        /// <summary>The version sources of a project item and its key values for each, or null if it has none.</summary>
        public static IReadOnlyList<(VersionSource Source, string[] Key)>? ForItem(LiveProjectItem item)
        {
            string K(PSCLASSID id) => item.Keys.FirstOrDefault(k => k.ClassId == (int)id).Value?.Trim() ?? string.Empty;
            string First() => item.Keys.Count > 0 ? item.Keys[0].Value?.Trim() ?? string.Empty : string.Empty;
            // The first n keys in order, as the generic handlers read them; empty if there are fewer.
            string[] Positional(int n) => item.Keys.Count >= n ? item.Keys.Take(n).Select(k => k.Value?.Trim() ?? string.Empty).ToArray() : new[] { string.Empty };
            (VersionSource, string[])[] One(VersionSource s, params string[] key) =>
                key.All(v => v.Length > 0) ? new[] { (s, key) } : Array.Empty<(VersionSource, string[])>();

            if (PeopleCodeTypes.Contains(item.ObjectType))
            {
                var values = item.Keys.Select(k => k.Value?.Trim() ?? string.Empty).ToArray();
                return values.Length > 0 ? new[] { (PeopleCode, values) } : null;
            }
            (VersionSource, string[])[] sources = item.ObjectType switch
            {
                ProjectObjectType.Record => One(Records, K(PSCLASSID.RECORD)),
                ProjectObjectType.Field => One(Fields, K(PSCLASSID.FIELD).Length > 0 ? K(PSCLASSID.FIELD) : K(PSCLASSID.DBFIELD)),
                ProjectObjectType.Page => One(Pages, K(PSCLASSID.PAGE)),
                ProjectObjectType.Menu => One(Menus, K(PSCLASSID.MENU)),
                ProjectObjectType.Component => One(Components, K(PSCLASSID.COMPONENT), K(PSCLASSID.MARKET)),
                ProjectObjectType.Query => One(Queries, K(PSCLASSID.QRYNAME)),
                ProjectObjectType.ConnectedQuery => One(ConnectedQueries, K(PSCLASSID.CONQRSNAME).Length > 0 ? K(PSCLASSID.CONQRSNAME) : First()),
                ProjectObjectType.Tree => One(Trees, K(PSCLASSID.TREE_NAME)),
                ProjectObjectType.Role => One(Roles, K(PSCLASSID.ROLENAME)),
                ProjectObjectType.Sql => One(Sql, K(PSCLASSID.SQL), K(PSCLASSID.SQLTYPE)),
                ProjectObjectType.AppEngineProgram => One(AePrograms, K(PSCLASSID.AEAPPLICATIONID)),
                ProjectObjectType.AppEngineSection => One(AeSections, K(PSCLASSID.AEAPPLICATIONID), K(PSCLASSID.AESECTION)),
                ProjectObjectType.Html or ProjectObjectType.Image => One(Content, First()),
                // A style sheet is free-form (content) or standard (PSSTYLSHEETDEFN): watch both.
                ProjectObjectType.StyleSheet when First().Length > 0 => new[] { (Content, new[] { First() }), (StyleSheets, new[] { First() }) },
                ProjectObjectType.PermissionList => One(PermissionLists, K(PSCLASSID.CLASS)),
                ProjectObjectType.BipReport => One(BipReports, First()),
                // The operation file also holds its versions and routings.
                ProjectObjectType.ServiceOperation when First().Length > 0 =>
                    new[] { (Operations, new[] { First() }), (Routings, new[] { First() }), (OperationVersions, new[] { First() }) },
                ProjectObjectType.Service => One(Services, First()),
                ProjectObjectType.Message => One(Messages, First()),
                ProjectObjectType.ProcessDefinition => One(ProcessDefinitions, Positional(2)),
                ProjectObjectType.JobDefinition => One(JobDefinitions, First()),
                ProjectObjectType.Recurrence => One(Recurrences, First()),
                ProjectObjectType.FileLayout => One(FileLayouts, First()),
                ProjectObjectType.IbQueue => One(Queues, First()),
                ProjectObjectType.Document => One(Documents, Positional(3)),
                ProjectObjectType.TreeStructure => One(TreeStructures, First()),
                ProjectObjectType.MessageCatalogEntry => One(MessageCatalog, Positional(2)),
                // Content references and folders: portal, C/F, object name (positional, as the handler reads them).
                ProjectObjectType.PortalRegistry when item.Keys.Count >= 3 =>
                    One(PortalEntries, item.Keys[0].Value?.Trim() ?? "", item.Keys[1].Value?.Trim() ?? "", item.Keys[2].Value?.Trim() ?? ""),
                ProjectObjectType.UrlDefinition => One(UrlDefinitions, First()),
                ProjectObjectType.ComponentInterface => One(ComponentInterfaces, First()),
                ProjectObjectType.Style => One(Styles, First()),
                ProjectObjectType.Color => One(Colors, First()),
                ProjectObjectType.FieldFormat => One(FieldFormats, First()),
                ProjectObjectType.RelatedContentDefinition => One(RelatedContentDefinitions, First()),
                ProjectObjectType.RelatedContentService => One(RelatedContentServices, Positional(2)),
                ProjectObjectType.RelatedContentConfiguration => One(RelatedContentConfigurations, Positional(3)),
                ProjectObjectType.RelatedContentLayout => One(RelatedContentLayouts, Positional(3)),
                ProjectObjectType.SearchAttribute => One(SearchAttributes, First()),
                ProjectObjectType.SearchDefinition => One(SearchDefinitions, First()),
                ProjectObjectType.SearchCategory => One(SearchCategories, First()),
                _ => Array.Empty<(VersionSource, string[])>(),
            };
            return sources.Length > 0 ? sources : null;
        }

        /// <summary>
        /// The version sources of a loaded reference and its key values, or null to always re-read it.
        /// App Engine programs aren't tracked: their files span sections, SQL and PeopleCode.
        /// </summary>
        /// <summary>
        /// Whether the definition a reference names exists in the database: a row in any of its
        /// tables (prefix keys match on their leading columns). Null when that can't be told.
        /// </summary>
        public static bool? Exists(IDataManager dataManager, DefinitionReference reference)
        {
            var sources = ForReference(reference);
            if (sources == null) return null;
            try
            {
                return sources.Any(s => RowExists(dataManager, s.Source.Table, s.Source.KeyColumns, s.Key));
            }
            catch (Exception ex)
            {
                Debug.Log($"DefinitionVersions: couldn't check {reference.Label}: {ex.Message}");
                return null;
            }
        }

        /// <summary>A row of <paramref name="table"/> (a record name) whose first key columns hold <paramref name="key"/>.</summary>
        /// <remarks>
        /// A returned row counts only if its key columns hold the key: the SQL proxy can answer a query
        /// that matches nothing with one placeholder row (blank text, zero numbers), which would
        /// otherwise read as "exists". A result without the key columns can't be checked and counts.
        /// </remarks>
        public static bool RowExists(IDataManager dataManager, string table, IReadOnlyList<string> keyColumns, IReadOnlyList<string> key)
        {
            var columns = keyColumns.Take(key.Count).ToList();
            var rows = dataManager.QueryRecordRows(table, string.Empty, columns, key, 1);
            if (rows.Rows.Count == 0) return false;
            if (!columns.All(rows.Columns.Contains)) return true;
            foreach (System.Data.DataRow row in rows.Rows)
            {
                bool matches = true;
                for (int i = 0; i < columns.Count && matches; i++)
                    matches = string.Equals(row[columns[i]]?.ToString()?.Trim(), key[i]?.Trim(), StringComparison.OrdinalIgnoreCase);
                if (matches) return true;
            }
            Debug.Log($"DefinitionVersions: {table} [{string.Join(", ", key)}] returned {rows.Rows.Count} row(s) whose keys don't match; not found");
            return false;
        }

        public static IReadOnlyList<(VersionSource Source, string[] Key)>? ForReference(DefinitionReference reference)
        {
            string name = reference.Name.Trim();
            if (name.Length == 0) return null;
            string[] PeopleCodeKey(List<Tuple<int, string>> fields) =>
                fields.Where(f => f.Item1 != 0).Select(f => f.Item2.Trim()).ToArray();
            switch (reference.Kind)
            {
                case ReferenceKind.AppClass:
                    // Package path and class; METHOD (OnExecute) is left off so it matches as a prefix.
                    return new[] { (PeopleCode, PeopleCodeKey(PeopleCodeSyncHandler.AppClassFields(name)).SkipLast(1).ToArray()) };
                case ReferenceKind.FunctionLibrary:
                {
                    string[] parts = name.Split('.');
                    if (parts.Length == 3) return new[] { (PeopleCode, new[] { parts[0], parts[1], parts[2] }) };
                    // A whole function library record: its record and every PeopleCode program on it.
                    return new[] { (Records, new[] { parts[0] }), (PeopleCode, new[] { parts[0] }) };
                }
                case ReferenceKind.Sql: return new[] { (Sql, new[] { name }) };
                case ReferenceKind.Html: return new[] { (Content, new[] { name }) };
                case ReferenceKind.Image: return new[] { (Content, new[] { name }) };
                case ReferenceKind.Record: return new[] { (Records, new[] { name }) };
                case ReferenceKind.Field: return new[] { (Fields, new[] { name }) };
                case ReferenceKind.Role: return new[] { (Roles, new[] { name }) };
                case ReferenceKind.PermissionList: return new[] { (PermissionLists, new[] { name }) };
                case ReferenceKind.ServiceOperation: return new[] { (Operations, new[] { name }), (Routings, new[] { name }), (OperationVersions, new[] { name }) };
                case ReferenceKind.Service: return new[] { (Services, new[] { name }) };
                case ReferenceKind.Message: return new[] { (Messages, new[] { name }) };
                case ReferenceKind.JobDefinition: return new[] { (JobDefinitions, new[] { name }) };
                case ReferenceKind.Recurrence: return new[] { (Recurrences, new[] { name }) };
                case ReferenceKind.ProcessDefinition:
                    return DefinitionReference.ProcessKeys(name) is { } processKeys ? new[] { (ProcessDefinitions, processKeys) } : null;
                case ReferenceKind.Queue: return new[] { (Queues, new[] { name }) };
                case ReferenceKind.MessageCatalogEntry:
                {
                    string[] parts = name.Split('.');
                    return parts.Length == 2 ? new[] { (MessageCatalog, new[] { parts[0].Trim(), parts[1].Trim() }) } : null;
                }
                case ReferenceKind.Menu: return new[] { (Menus, new[] { name }) };
                case ReferenceKind.Page: return new[] { (Pages, new[] { name }) };
                case ReferenceKind.Query: return new[] { (Queries, new[] { name }) };
                case ReferenceKind.ConnectedQuery: return new[] { (ConnectedQueries, new[] { name }) };
                case ReferenceKind.Tree:
                    return DefinitionReference.TreeKeys(name) is { } treeKeys ? new[] { (Trees, new[] { treeKeys[2] }) } : null;
                case ReferenceKind.ContentReference or ReferenceKind.PortalFolder:
                    return DefinitionReference.PortalKeys(name) is { } portalKeys
                        ? new[] { (PortalEntries, new[] { portalKeys[0], reference.Kind == ReferenceKind.PortalFolder ? "F" : "C", portalKeys[1] }) }
                        : null;
                case ReferenceKind.Document:
                    return DefinitionReference.DocumentKeys(name) is { } documentKeys ? new[] { (Documents, documentKeys) } : null;
                case ReferenceKind.Component:
                    // COMPONENT.MARKET; the loader may fall back to another market, so match the name only.
                    return new[] { (Components, new[] { name.Split('.')[0] }) };
                case ReferenceKind.ComponentInterface: return new[] { (ComponentInterfaces, new[] { name }) };
                case ReferenceKind.UrlDefinition: return new[] { (UrlDefinitions, new[] { name }) };
                case ReferenceKind.FieldFormat: return new[] { (FieldFormats, new[] { name }) };
                case ReferenceKind.Style: return new[] { (Styles, new[] { name }) };
                case ReferenceKind.Color: return new[] { (Colors, new[] { name }) };
                case ReferenceKind.RelatedContentDefinition: return new[] { (RelatedContentDefinitions, new[] { name }) };
                case ReferenceKind.RelatedContentService:
                    return DefinitionReference.ColonKeys(name, 2) is { } serviceKeys ? new[] { (RelatedContentServices, serviceKeys) } : null;
                case ReferenceKind.RelatedContentLayout:
                    return DefinitionReference.ColonKeys(name, 3) is { } layoutKeys ? new[] { (RelatedContentLayouts, layoutKeys) } : null;
                case ReferenceKind.RelatedContentConfiguration:
                    // Matched on portal, content reference and service (the source is a prefix one: see its declaration).
                    return DefinitionReference.ColonKeys(name, 4) is { } configKeys ? new[] { (RelatedContentConfigurations, configKeys.Take(3).ToArray()) } : null;
                case ReferenceKind.SearchAttribute: return new[] { (SearchAttributes, new[] { name }) };
                case ReferenceKind.SearchDefinition: return new[] { (SearchDefinitions, new[] { name }) };
                case ReferenceKind.SearchCategory: return new[] { (SearchCategories, new[] { name }) };
                default:
                    return null;
            }
        }

        /// <summary>
        /// False for a tracked table this PeopleTools release doesn't have (<see cref="OptionalTables"/>). It has no
        /// definitions, so it is left out without a warning.
        /// </summary>
        /// <param name="ask">Set to false by a lookup that fails: the rest of the check asks no more.</param>
        private static bool InRelease(IDataManager dataManager, VersionSource source, ref bool ask) =>
            source == Records || OptionalTables.Listed(dataManager, source.Table, ref ask);

        /// <summary>Reads each tracked table's highest VERSION now. A table that can't be read, or isn't in the release, is left out.</summary>
        public static Dictionary<string, int> Current(IDataManager dataManager, List<string> warnings)
        {
            var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            // One query for nearly all of them; the loop asks for each of the others.
            bool ask = true;
            OptionalTables.LookUp(dataManager, AllSources.Where(s => s != Records && s.UpdateColumn == null).Select(s => s.Table), "VERSION");
            foreach (var source in AllSources)
            {
                if (!InRelease(dataManager, source, ref ask)) continue;
                try
                {
                    result[source.Table] = source.Read(dataManager, int.MaxValue, 0).Max;
                }
                catch (Exception ex)
                {
                    Debug.Log($"ProjectSync: can't read {source.Table} versions: {ex.Message}");
                    warnings.Add($"Can't read {source.Table} versions ({ex.Message}); its definitions are always re-read.");
                }
            }
            return result;
        }

        /// <summary>
        /// What changed since <paramref name="previous"/> (each table's highest VERSION at the last
        /// sync). Also returns the current highest versions, read before the changed rows so a save
        /// during the sync is caught next time.
        /// </summary>
        public static VersionChanges Since(IReadOnlyDictionary<string, int> previous, IDataManager dataManager, List<string> warnings)
        {
            var changes = new VersionChanges();
            bool ask = true;
            foreach (var source in AllSources)
            {
                if (!previous.TryGetValue(source.Table, out int last))
                {
                    // Not tracked last time (a source added since): re-read its definitions now, and
                    // record where it stands so the next sync can compare against it.
                    changes.Untracked.Add(source.Table);
                    if (!InRelease(dataManager, source, ref ask)) continue;
                    try
                    {
                        changes.Current[source.Table] = source.Read(dataManager, int.MaxValue, 0).Max;
                    }
                    catch (Exception ex)
                    {
                        Debug.Log($"ProjectSync: can't read {source.Table} versions: {ex.Message}");
                        warnings.Add($"Can't read {source.Table} versions ({ex.Message}); its definitions are always re-read.");
                    }
                    continue;
                }
                try
                {
                    var (max, rows) = source.Read(dataManager, last, MaxChangedRows + 1);
                    changes.Current[source.Table] = max;
                    if (max < last)
                    {
                        // VERSION went down: a version reset (upgrade) or a refreshed database.
                        changes.Untracked.Add(source.Table);
                        warnings.Add($"{source.Table} versions went down ({last} -> {max}); its definitions are re-read.");
                        continue;
                    }
                    if (rows.Rows.Count > MaxChangedRows)
                    {
                        changes.Untracked.Add(source.Table);
                        continue;
                    }
                    var keys = new HashSet<string>(StringComparer.Ordinal);
                    foreach (System.Data.DataRow row in rows.Rows)
                    {
                        var values = source.KeyColumns.Select(c => row[c]?.ToString()?.Trim() ?? string.Empty).ToList();
                        if (source.Prefix)
                        {
                            // Every leading part, so a shorter key (fewer levels) matches too.
                            while (values.Count > 0 && values[^1].Length == 0) values.RemoveAt(values.Count - 1);
                            for (int n = 1; n <= values.Count; n++) keys.Add(Join(values.Take(n)));
                        }
                        else keys.Add(Join(values));
                    }
                    changes.Changed[source.Table] = keys;
                    changes.ChangedRows += rows.Rows.Count;
                }
                catch (Exception ex)
                {
                    Debug.Log($"ProjectSync: can't read {source.Table} changes: {ex.Message}");
                    changes.Untracked.Add(source.Table);
                    warnings.Add($"Can't read {source.Table} changes ({ex.Message}); its definitions are re-read.");
                }
            }
            return changes;
        }

        public static string Join(IEnumerable<string> values) => string.Join("\u001F", values);
    }

    /// <summary>The definitions saved since the last sync, by table (see <see cref="DefinitionVersions.Since"/>).</summary>
    public sealed class VersionChanges
    {
        /// <summary>Each table's highest VERSION now.</summary>
        public Dictionary<string, int> Current { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Changed key tuples by table (all leading parts for prefix sources).</summary>
        public Dictionary<string, HashSet<string>> Changed { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Tables whose changes aren't known (new, reset, unreadable, too many): everything of them counts as changed.</summary>
        public HashSet<string> Untracked { get; } = new(StringComparer.OrdinalIgnoreCase);

        public int ChangedRows { get; set; }

        /// <summary>True when none of the definition's version sources report a change since the last sync.</summary>
        public bool Unchanged(IReadOnlyList<(VersionSource Source, string[] Key)>? sources)
        {
            if (sources == null || sources.Count == 0) return false;
            foreach (var (source, key) in sources)
            {
                if (key.Length == 0 || Untracked.Contains(source.Table)) return false;
                if (Changed.TryGetValue(source.Table, out var keys) && keys.Contains(DefinitionVersions.Join(key))) return false;
            }
            return true;
        }
    }
}
