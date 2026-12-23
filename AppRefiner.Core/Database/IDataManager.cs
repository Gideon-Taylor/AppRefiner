using System.Data;
using AppRefiner.Database.Models;
using PeopleCodeParser.SelfHosted.Nodes;
using PeopleCodeTypeInfo.Contracts;
using PeopleCodeTypeInfo.Types;
using static SqlParser.Ast.DataType;

namespace AppRefiner.Database
{
    public enum EventMapType
    {
        Component, ComponentRecord, ComponentRecordField, Page
    }

    public enum EventMapSequence
    {
        Pre, Post, Replace
    }

    public class EventMapInfo
    {
        public EventMapType Type;
        public string? Component;
        public string? Segment;
        public string? Record;
        public string? Field;
        public string? Page;
        public string? ComponentEvent;
        public string? ComponentRecordEvent;


        /* These fields are used by xref lookups */
        public string? ContentReference;
        public int SequenceNumber;
        public EventMapSequence Sequence;

        public override string ToString()
        {
            /*
             * Format:
             * EventMapType:Component:Segment:Record:Field:Page:ComponentEvent:ComponentRecordEvent
             * Example:
             * Component:MY_COMPONENT:MY_SEGMENT:MY_RECORD:MY_FIELD:MY_PAGE:MY_EVENT
             */
            var xrefSuffix = "";
            if (!string.IsNullOrEmpty(ContentReference))
            {
                xrefSuffix = $"Process Order {Sequence} ({SequenceNumber}) ";
            }
            switch (Type)
            {
                case EventMapType.Component:
                    return $"Component: {Component}.{Segment}.{XlatToEvent(ComponentEvent!)} {xrefSuffix}";
                case EventMapType.ComponentRecord:
                    return $"ComponentRecord: {Component}.{Segment}.{Record}.{XlatToEvent(ComponentRecordEvent!)} {xrefSuffix}";
                case EventMapType.ComponentRecordField:
                    return $"ComponentRecordField: {Component}.{Segment}.{Record}.{Field}.{XlatToEvent(ComponentRecordEvent!)} {xrefSuffix}";
                case EventMapType.Page:
                    return $"Page: {Page}.{XlatToEvent(ComponentRecordEvent!)} {xrefSuffix}";
                default:
                    return $"Unknown EventMapType {xrefSuffix}";
            }
        }

        public static string EventToXlat(string evt)
        {
            switch (evt)
            {
                case "PostBuild":
                    return "POST";
                case "PreBuild":
                    return "PRE";
                case "SavePostChange":
                    return "SPOS";
                case "SavePreChange":
                    return "SPRE";
                case "Workflow":
                    return "WFLO";
                case "Activate":
                    return "PACT";
                case "RowDelete":
                    return "RDEL";
                case "FieldChange":
                    return "RFCH";
                case "FieldDefault":
                    return "RFDT";
                case "FieldEdit":
                    return "RFED";
                case "RowInit":
                    return "RINI";
                case "RowInsert":
                    return "RINS";
                case "RowSelect":
                    return "RSEL";
                case "SaveEdit":
                    return "SEDT";
                case "SearchInit":
                    return "SINT";
                case "SearchSave":
                    return "SSVE";

                default:
                    Debug.Log($"Unknown event: {evt}");
                    return "UNKN";
            }
        }

        public static string XlatToEvent(string xlat)
        {
            switch (xlat)
            {
                case "POST":
                    return "PostBuild";
                case "PRE":
                    return "PreBuild";
                case "SPOS":
                    return "SavePostChange";
                case "SPRE":
                    return "SavePreChange";
                case "WFLO":
                    return "Workflow";
                case "PACT":
                    return "Activate";
                case "RDEL":
                    return "RowDelete";
                case "RFCH":
                    return "FieldChange";
                case "RFDT":
                    return "FieldDefault";
                case "RFED":
                    return "FieldEdit";
                case "RINI":
                    return "RowInit";
                case "RINS":
                    return "RowInsert";
                case "RSEL":
                    return "RowSelect";
                case "SEDT":
                    return "SaveEdit";
                case "SINT":
                    return "SearchInit";
                case "SSVE":
                    return "SearchSave";
                default:
                    Debug.Log($"Unknown event: {xlat}");
                    return xlat;
            }
        }
    }

    public class EventMapItem
    {
        public EventMapSequence Sequence;
        public int SeqNumber;
        public string? ContentReference;
        public string? Component;
        public string? Segment;
        public string? PackageRoot;
        public string? PackagePath;
        public string? ClassName;
    }

    /// <summary>
    /// Interface for data management operations
    /// </summary>
    public interface IDataManager : IDisposable
    {
        /// <summary>
        /// Gets the underlying database connection
        /// </summary>
        IDbConnection Connection { get; }

        /// <summary>
        /// Gets whether the manager is connected
        /// </summary>
        bool IsConnected { get; }

        /// <summary>
        /// Connect to the database
        /// </summary>
        /// <returns>True if connection was successful</returns>
        bool Connect();

        /// <summary>
        /// Disconnect from the database
        /// </summary>
        void Disconnect();

        /// <summary>
        /// Retrieves every market / platform variant of a SQL definition, each at its latest
        /// effective date. Unlike <see cref="GetSqlDefinition"/>, filters by SQLTYPE
        /// (0 = SQL object, 1 = App Engine statement, 2 = record view text) and keeps variants apart.
        /// </summary>
        /// <param name="sqlId">SQLID</param>
        /// <param name="sqlType">SQLTYPE as stored ("0", "1", "2", ...)</param>
        List<SqlDefinitionVariant> GetSqlDefinitionVariants(string sqlId, string sqlType);

        /// <summary>
        /// LASTUPDOPRID of a definition (e.g. "PPLTOOLS" for PeopleTools-delivered ones),
        /// or null if it doesn't exist.
        /// </summary>
        string? GetDefinitionLastUpdOprid(DefinitionOwnerType type, string name);

        /// <summary>
        /// LASTUPDOPRID of a PeopleCode program, by its 7 PSPCMPROG key pairs (shorter lists
        /// are padded with (0, " ")), or null if it doesn't exist.
        /// </summary>
        string? GetPeopleCodeLastUpdOprid(IReadOnlyList<Tuple<int, string>> programFields);

        /// <summary>
        /// A record definition with its fields, indexes and the list of its record field
        /// PeopleCode programs, uncached; null if PSRECDEFN has no row. View text isn't included
        /// (<see cref="GetSqlDefinitionVariants"/> with SQLTYPE "2").
        /// </summary>
        RecordDefinition? GetRecordDefinition(string recordName);

        /// <summary>A field definition with its labels and translate values, uncached; null if PSDBFIELD has no row.</summary>
        FieldDefinition? GetFieldDefinition(string fieldName);

        /// <summary>A role with its permission lists, uncached; null if PSROLEDEFN has no row.</summary>
        RoleDefinition? GetRoleDefinition(string roleName);

        /// <summary>A permission list with its page, web library, service operation and CI grants, uncached; null if PSCLASSDEFN has no row.</summary>
        PermissionListDefinition? GetPermissionListDefinition(string classId);

        /// <summary>
        /// An Application Engine program with every section, step and action and the keys of its
        /// PeopleCode, uncached; null if PSAEAPPLDEFN has no row. Action SQL text isn't included
        /// (<see cref="GetSqlDefinitionVariants"/> with the action's SQLID and SQLTYPE "1").
        /// </summary>
        AppEngineDefinition? GetAppEngineDefinition(string aeId);

        /// <summary>
        /// SQL tables (RECTYPE 0) that have <paramref name="fieldName"/>: record name and
        /// SQLTABLENAME (blank when the default table name applies). Uncached; see
        /// <see cref="GenericDefinitionReader"/>.
        /// </summary>
        List<(string RecName, string SqlTableName)> GetRecordsWithField(string fieldName);

        /// <summary>
        /// The tablespaces App Designer's Change Space dialog offers (its own query, PSTBLSPCCAT):
        /// <c>SELECT DISTINCT DDLSPACENAME, DBNAME FROM PSTBLSPCCAT WHERE DDLSPACENAME &lt;&gt; ' '</c>, by name.
        /// May hold a blank row (the SQL proxy returns one for no rows): callers drop those. Uncached.
        /// </summary>
        List<(string Name, string DbName)> GetTablespaces();

        /// <summary>
        /// A record's field PeopleCode programs (field, event) from PSPCMPROG, by field then event, at most
        /// <paramref name="maxRows"/>: <c>SELECT DISTINCT OBJECTVALUE2, OBJECTVALUE3 FROM PSPCMPROG WHERE OBJECTID1 = 1
        /// AND OBJECTVALUE1 = :rec AND OBJECTID2 = 2 AND OBJECTID3 = 12</c> (and <c>OBJECTVALUE2 = :field</c> when given).
        /// Values bound; no program text read.
        /// </summary>
        List<(string Field, string Event)> GetRecordFieldPrograms(string record, string? field, int maxRows);

        /// <summary>
        /// <c>SELECT *</c> from one record's table where each key column equals its value, at most
        /// <paramref name="maxRows"/> rows. Names must be plain identifiers (checked); values are bound.
        /// </summary>
        DataTable QueryRecordRows(string recName, string sqlTableName, IReadOnlyList<string> keyColumns, IReadOnlyList<string> keyValues, int maxRows);

        /// <summary>
        /// For incremental project sync: the highest VERSION in a PeopleTools definition record's table
        /// (PSPCMPROG, PSRECDEFN, PRCSDEFN = PS_PRCSDEFN, ...; every save stamps the row from the
        /// PSVERSION counter), and the
        /// key columns of the rows saved after <paramref name="afterVersion"/> (VERSION greater than it),
        /// at most <paramref name="maxRows"/>. With afterVersion = int.MaxValue only the maximum is read.
        /// Names must be plain identifiers (checked).
        /// </summary>
        (int MaxVersion, DataTable Changed) GetDefinitionVersionChanges(string table, IReadOnlyList<string> keyColumns, int afterVersion, int maxRows);

        /// <summary>
        /// <see cref="GetDefinitionVersionChanges"/> for a definition record without VERSION (message
        /// catalog): its <paramref name="updateColumn"/> date-time (LAST_UPDATE_DTTM, LASTUPDDTTM) as whole
        /// seconds since 2000-01-01, the highest now, and the key columns of rows updated in a later
        /// second than <paramref name="afterSecond"/>. int.MaxValue reads only the highest. Same units on
        /// every platform (the SQL proxy's meta-SQL only counts minutes, so it reports minutes x 60).
        /// </summary>
        (int MaxSecond, DataTable Changed) GetDefinitionUpdateChanges(string table, IReadOnlyList<string> keyColumns, string updateColumn, int afterSecond, int maxRows);

        /// <summary>
        /// Retrieves the SQL definition for a given object name
        /// </summary>
        /// <param name="objectName">Name of the SQL object</param>
        /// <returns>The SQL definition as a string</returns>
        string GetSqlDefinition(string objectName);

        /// <summary>
        /// Retrieves all available SQL definitions
        /// </summary>
        /// <returns>Dictionary mapping object names to their SQL definitions</returns>
        Dictionary<string, string> GetAllSqlDefinitions();

        /// <summary>
        /// Retrieves the HTML definition for a given object name
        /// </summary>
        /// <param name="objectName">Name of the HTML object</param>
        /// <returns>The HTML definition</returns>
        HtmlDefinition GetHtmlDefinition(string objectName);

        /// <summary>
        /// Retrieves all available HTML definitions
        /// </summary>
        /// <returns>Dictionary mapping object names to their HTML definitions</returns>
        Dictionary<string, HtmlDefinition> GetAllHtmlDefinitions();

        /// <summary>
        /// Gets all PeopleCode definitions for a specified project
        /// </summary>
        /// <param name="projectName">Name of the project</param>
        /// <returns>List of tuples containing path and content (initially empty)</returns>
        List<PeopleCodeItem> GetPeopleCodeItemsForProject(string projectName);

        /// <summary>
        /// Gets metadata for PeopleCode items in a project without loading program text
        /// </summary>
        /// <param name="projectName">Name of the project</param>
        /// <returns>List of PeopleCodeItem objects with metadata only</returns>
        List<PeopleCodeItem> GetPeopleCodeItemMetadataForProject(string projectName);

        /// <summary>
        /// Loads program text and references for a specific PeopleCode item
        /// </summary>
        /// <param name="item">The PeopleCode item to load content for</param>
        /// <returns>True if loading was successful</returns>
        bool LoadPeopleCodeItemContent(PeopleCodeItem item);

        /// <summary>
        /// Checks if an Application Class exists in the database
        /// </summary>
        /// <param name="appClassPath">The application class path to check</param>
        /// <returns>True if the application class exists, false otherwise</returns>
        bool CheckAppClassExists(string appClassPath);

        /// <summary>
        /// Retrieves the source code for an Application Class by its path
        /// </summary>
        /// <param name="appClassPath">The fully qualified application class path (e.g., "Package:Subpackage:ClassName")</param>
        /// <returns>The source code of the application class if found, otherwise null</returns>
        string? GetAppClassSourceByPath(string appClassPath);

        /// <summary>
        /// Evicts cached Application Class existence/source for <paramref name="appClassPath"/>,
        /// or the entire app-class catalog cache when null/empty.
        /// Call after that program is saved in App Designer so subsequent resolves re-read the DB.
        /// </summary>
        void InvalidateAppClassCache(string? appClassPath = null);

        string? GetPeopleCodeProgram(OpenTarget openTarget);

        /// <summary>
        /// Retrieves field information for a specified PeopleSoft record.
        /// </summary>
        /// <param name="recordName">The name of the record (uppercase).</param>
        /// <returns>A list of RecordFieldInfo objects, or null if the record doesn't exist or an error occurs.</returns>
        List<RecordFieldInfo>? GetRecordFields(string recordName);

        /// <summary>
        /// Gets a component interface definition (PSBCDEFN, PSBCITEM and its Methods program).
        /// Cached per upper-cased name and keyed by PSBCDEFN.VERSION: each call runs the version
        /// query and re-fetches when the version changed.
        /// </summary>
        /// <param name="ciName">The component interface name</param>
        /// <returns>The definition, or null only when PSBCDEFN has no row. Query failures throw.</returns>
        CompIntfcDefinition? GetComponentInterface(string ciName);

        /// <summary>
        /// Drops the cached definition of <paramref name="ciName"/>, or every cached definition when null.
        /// </summary>
        void InvalidateComponentInterface(string? ciName);

        /// <summary>
        /// Upper-cased names of the component interfaces currently cached.
        /// </summary>
        IReadOnlyCollection<string> CachedComponentInterfaces { get; }

        /// <summary>
        /// Gets all subpackages and classes in the specified application package path
        /// </summary>
        /// <param name="packagePath">The package path (root package or path like ROOT:SubPackage:SubPackage2)</param>
        /// <returns>Dictionary containing lists of subpackages and classes in the current package path</returns>
        PackageItems GetAppPackageItems(string packagePath);

        List<EventMapItem> GetEventMapItems(EventMapInfo eventMapInfo);

        List<EventMapInfo> GetEventMapXrefs(string classPath);

        /// <summary>
        /// Gets targets that can be opened based on search options including separate ID and description search terms
        /// </summary>
        /// <param name="options">Search options including enabled types, limits, and search terms for ID and description</param>
        /// <returns>List of OpenTarget objects matching the search criteria</returns>
        List<OpenTarget> GetOpenTargets(OpenTargetSearchOptions options);

        /// <summary>
        /// Gets programs from PSPCMPROG that may contain function definitions
        /// </summary>
        /// <returns>List of OpenTarget objects representing programs that may contain function definitions</returns>
        List<OpenTarget> GetFunctionDefiningPrograms();

        List<string> GetAllClassesForPackage(string packagePath);

        string GetToolsVersion();

        /// <summary>
        /// Gets program object IDs from PSPCMPROG based on object values
        /// </summary>
        /// <param name="objectValues">Array of object values (padded to 7 with spaces)</param>
        /// <returns>List of tuples containing object IDs and values for matching programs</returns>
        List<(PSCLASSID[] ObjectIds, string[] ObjectValues)> GetProgramObjectIds(string[] objectValues);

        PeopleCodeType GetFieldType(string fieldName);

        /// <summary>
        /// Gets all package paths for a given application class name
        /// </summary>
        /// <param name="className">The application class name (e.g., "CriteriaUI")</param>
        /// <returns>List of full package paths sorted by priority (e.g., ["APP_PACKAGE:CriteriaUI", "UTIL:UI:CriteriaUI"])</returns>
        List<string> GetPackagesForClass(string className);

        /// <summary>
        /// Gets all Message Catalog sets (PSMSGSETDEFN), ordered by set number.
        /// </summary>
        List<MessageSetInfo> GetMessageSets();

        /// <summary>
        /// Gets all messages in one catalog set (PSMSGCATDEFN), ordered by message number.
        /// </summary>
        List<MessageCatalogEntry> GetMessagesForSet(int setNumber);

        /// <summary>
        /// Gets a single Message Catalog entry, or null when it does not exist.
        /// </summary>
        MessageCatalogEntry? GetMessageCatalogEntry(int setNumber, int messageNumber);

        /// <summary>
        /// Case-insensitive search of MESSAGE_TEXT and explain text across the catalog,
        /// optionally scoped to a collection of set numbers (null or empty = all sets),
        /// capped at <paramref name="limit"/> rows. DESCRLONG is a CLOB; only its first
        /// 4000 characters are matched (DBMS_LOB.SUBSTR bound).
        /// </summary>
        List<MessageCatalogEntry> SearchMessageCatalog(string searchTerm, IReadOnlyCollection<int>? setNumbers, int limit);

        /// <summary>
        /// Definition names for a definition-reference keyword (e.g. "Field", "Record") whose
        /// key starts with <paramref name="prefix"/>, ordered by key, capped at <paramref name="limit"/>.
        /// The caller supplies the prefix already upper-cased and LIKE-escaped (backslash escape);
        /// the trailing % is appended here. Returns an empty list for unsupported keywords.
        /// Query failures throw.
        /// </summary>
        List<string> GetDefinitionNames(string keyword, string prefix, int limit);

        /// <summary>
        /// Maps a definition-reference keyword (case-insensitive) to the table, key column and
        /// optional extra predicate its names come from; null when the keyword is not supported.
        /// Values are fixed literals — never user input — so callers may build SQL from them.
        /// </summary>
        public static (string Table, string Key, string? Filter)? DefinitionNameSource(string keyword)
        {
            return keyword.ToUpperInvariant() switch
            {
                "RECORD" => ("PSRECDEFN", "RECNAME", null),
                "FIELD" => ("PSDBFIELD", "FIELDNAME", null),
                "PAGE" or "PANEL" => ("PSPNLDEFN", "PNLNAME", null),
                "COMPONENT" or "PANELGROUP" => ("PSPNLGRPDEFN", "PNLGRPNAME", null),
                "COMPINTFC" => ("PSBCDEFN", "BCNAME", null),
                "HTML" => ("PSCONTDEFN", "CONTNAME", "CONTTYPE = 4"),
                "IMAGE" => ("PSCONTDEFN", "CONTNAME", "CONTTYPE = 1"),
                "STYLESHEET" => ("PSCONTDEFN", "CONTNAME", "CONTTYPE = 9"),
                "SQL" => ("PSSQLDEFN", "SQLID", "SQLTYPE = '0'"),
                "MENUNAME" => ("PSMENUDEFN", "MENUNAME", null),
                "MESSAGE" => ("PSMSGDEFN", "MSGNAME", null),
                "FILELAYOUT" => ("PSFLDDEFN", "FLDDEFNNAME", null),
                "NODE" => ("PSMSGNODEDEFN", "MSGNODENAME", null),
                "OPERATION" => ("PSOPERATION", "IB_OPERATIONNAME", null),
                _ => null
            };
        }

        /// <summary>
        /// Definitions of one search kind (see <see cref="DefinitionSearchSource"/>) whose match column is LIKE
        /// <paramref name="namePattern"/> and whose description contains <paramref name="descriptionText"/>, both
        /// case-insensitive, ordered by the match column, capped at <paramref name="limit"/> rows.
        /// <paramref name="namePattern"/> comes already in LIKE form (upper-cased, % wildcards, _ % and \ escaped with \),
        /// or "" for any name; <paramref name="descriptionText"/> is plain text (escaped and wrapped in % here), or "" for any.
        /// A kind with a <see cref="DefinitionSearchSpec.ScopeColumn"/> (content_reference, portal_folder: the portal) is
        /// searched where that column equals <paramref name="scope"/> (bound as given); without a scope it finds nothing.
        /// Other kinds ignore <paramref name="scope"/>.
        /// Rows with a blank match column are dropped. Unknown kind: an empty list. Query failures throw.
        /// </summary>
        List<DefinitionSearchRow> SearchDefinitions(string kind, string namePattern, string descriptionText, int limit, string scope = "");

        /// <summary>
        /// Maps a definition search kind (as get_definition takes it, case-insensitive) to where its definitions are
        /// stored; null for a kind that isn't searched this way. Values are fixed literals, never user input, so callers
        /// may build SQL from them.
        /// </summary>
        public static DefinitionSearchSpec? DefinitionSearchSource(string kind)
        {
            return kind.Trim().ToLowerInvariant() switch
            {
                "role" => new("PSROLEDEFN", new[] { "ROLENAME" }, "ROLENAME", "DESCR", null),
                "permission_list" => new("PSCLASSDEFN", new[] { "CLASSID" }, "CLASSID", "CLASSDEFNDESC", null),
                "query" => new("PSQRYDEFN", new[] { "QRYNAME" }, "QRYNAME", "DESCR", "OPRID = ' '"),
                "connected_query" => new("PSCONQRSDEFN", new[] { "CONQRSNAME" }, "CONQRSNAME", "DESCR", "OPRID = ' '"),
                "service" => new("PSSERVICE", new[] { "IB_SERVICENAME" }, "IB_SERVICENAME", "DESCR", null),
                "service_operation" => new("PSOPERATION", new[] { "IB_OPERATIONNAME" }, "IB_OPERATIONNAME", "DESCR", null),
                "document" => new("PSLSDEFN", new[] { "IB_PACKAGEID", "IB_SCHEMANAME", "IB_VARIANTNAME" }, "IB_SCHEMANAME", "DESCR", null),
                "process_definition" => new("PS_PRCSDEFN", new[] { "PRCSTYPE", "PRCSNAME" }, "PRCSNAME", "DESCR", null),
                "job_definition" => new("PS_PRCSJOBDEFN", new[] { "PRCSJOBNAME" }, "PRCSJOBNAME", "DESCR", null),
                "recurrence" => new("PS_PRCSRECUR", new[] { "RECURNAME" }, "RECURNAME", "RECURDESCR", null),
                "tree" => new("PSTREEDEFN", new[] { "SETID", "SETCNTRLVALUE", "TREE_NAME", "EFFDT" }, "TREE_NAME", "DESCR", "TREE_STRCT_ID = 'ACCESS_GROUP'"),
                "access_group" => new("PS_ACCESS_GRP_TBL", new[] { "ACCESS_GROUP" }, "ACCESS_GROUP", "DESCR", null),
                // One portal's entries (scope = PORTAL_NAME). The object name keeps its stored case (some are mixed).
                "content_reference" => new("PSPRSMDEFN", new[] { "PORTAL_OBJNAME", "PORTAL_PRNTOBJNAME" }, "PORTAL_OBJNAME", "PORTAL_LABEL", "PORTAL_REFTYPE = 'C'", "PORTAL_NAME"),
                "portal_folder" => new("PSPRSMDEFN", new[] { "PORTAL_OBJNAME", "PORTAL_PRNTOBJNAME" }, "PORTAL_OBJNAME", "PORTAL_LABEL", "PORTAL_REFTYPE = 'F'", "PORTAL_NAME"),
                // The read-only PeopleTools kinds (checked against EP92U058). Style and color names keep their stored case;
                // a color is the system-wide one (blank OPRID). The related content kinds match on the content reference
                // and give every key (portal first), across portals.
                "component_interface" => new("PSBCDEFN", new[] { "BCNAME" }, "BCNAME", "DESCR", null),
                "url_definition" => new("PSURLDEFN", new[] { "URL_ID" }, "URL_ID", "DESCR", null),
                "field_format" => new("PSFMTDEFN", new[] { "FORMATFAMILY" }, "FORMATFAMILY", "DESCR", null),
                "style" => new("PSSTYLEDEFN", new[] { "STYLENAME" }, "STYLENAME", null, null),
                "color" => new("PSCOLORDEFN", new[] { "COLORNAME" }, "COLORNAME", null, "OPRID = ' '"),
                "related_content_definition" => new("PSPTCSSRVDEFN", new[] { "PTCS_SERVICEID" }, "PTCS_SERVICEID", "DESCR254", null),
                "related_content_service" => new("PSPTCS_SRVCFG", new[] { "PORTAL_NAME", "PORTAL_OBJNAME" }, "PORTAL_OBJNAME", null, null),
                "related_content_configuration" => new("PSPTCSSRVCONF", new[] { "PORTAL_NAME", "PORTAL_OBJNAME", "PTCS_SERVICEID", "PTCS_INSTANCEID" },
                    "PORTAL_OBJNAME", "PTCS_INSTANCELBL", null),
                "related_content_layout" => new("PSPTCS_MENU_TBL", new[] { "PORTAL_NAME", "PORTAL_OBJNAME", "PTCS_MENUID" }, "PORTAL_OBJNAME", null, null),
                "search_attribute" => new("PSPTSF_ATTRS", new[] { "PTSF_SRCATTR_NAME" }, "PTSF_SRCATTR_NAME", null, null),
                "search_definition" => new("PSPTSF_SD", new[] { "PTSF_SBO_NAME" }, "PTSF_SBO_NAME", "DESCR100", null),
                "search_category" => new("PSPTSF_SRCCAT", new[] { "PTSF_SRCCAT_NAME" }, "PTSF_SRCCAT_NAME", "DESCR100", null),
                _ => null
            };
        }

        /// <summary>
        /// The LIKE value for "description contains <paramref name="text"/>": upper-cased, \ % and _ escaped with \,
        /// wrapped in %. Use with ESCAPE '\'.
        /// </summary>
        public static string ContainsPattern(string text)
        {
            string escaped = text.Trim().ToUpperInvariant().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            return "%" + escaped + "%";
        }


        public static bool TryMapStringToTargetType(string typeName, out OpenTargetType targetType)
        {
            targetType = typeName switch
            {
                "Activity" => OpenTargetType.Activity,
                "Analytic Model" => OpenTargetType.AnalyticModel,
                "Analytic Type" => OpenTargetType.AnalyticType,
                "App Engine Program" => OpenTargetType.AppEngineProgram,
                "Application Package" => OpenTargetType.ApplicationPackage,
                "Application Class" => OpenTargetType.ApplicationClass,
                "Approval Rule Set" => OpenTargetType.ApprovalRuleSet,
                "Business Interlink" => OpenTargetType.BusinessInterlink,
                "Business Process" => OpenTargetType.BusinessProcess,
                "Component" => OpenTargetType.Component,
                "Component Interface" => OpenTargetType.ComponentInterface,
                "Field" => OpenTargetType.Field,
                "File Layout" => OpenTargetType.FileLayout,
                "File Reference" => OpenTargetType.FileReference,
                "HTML" => OpenTargetType.HTML,
                "Image" => OpenTargetType.Image,
                "Menu" => OpenTargetType.Menu,
                "Message" => OpenTargetType.Message,
                "Optimization Model" => OpenTargetType.OptimizationModel,
                "Page" => OpenTargetType.Page,
                "Page (Fluid)" => OpenTargetType.PageFluid,

                // Non class PeopleCode Types
                "Non Class PeopleCode" => OpenTargetType.NonClassPeopleCode, // used by the open config dialog */

                /* These are used during the reverse lookup from the query results */
                "Page PeopleCode" => OpenTargetType.PagePeopleCode,
                "Component PeopleCode" => OpenTargetType.ComponentPeopleCode,
                "Component Record PeopleCode" => OpenTargetType.ComponentRecordPeopleCode,
                "Component Rec Field PeopleCode" => OpenTargetType.ComponentRecFieldPeopleCode,
                "Record Field PeopleCode" => OpenTargetType.RecordFieldPeopleCode,
                "Menu PeopleCode" => OpenTargetType.MenuPeopleCode,
                "App Engine PeopleCode" => OpenTargetType.AppEnginePeopleCode,
                "Component Interface PeopleCode" => OpenTargetType.ComponentInterfacePeopleCode,
                "Message PeopleCode" => OpenTargetType.MessagePeopleCode,
                

                "Project" => OpenTargetType.Project,
                "Record" => OpenTargetType.Record,
                "SQL" => OpenTargetType.SQL,
                "Style Sheet" => OpenTargetType.StyleSheet,
                _ => OpenTargetType.Project
            };

            return !typeName.Equals("Unknown", StringComparison.OrdinalIgnoreCase);
        }

        public static List<(PSCLASSID, string)> CreateObjectPairs(OpenTargetType targetType, string id, string descr)
        {
            var pairs = new List<(PSCLASSID, string)>();

            switch (targetType)
            {
                case OpenTargetType.Project:
                    pairs.Add((PSCLASSID.PROJECT, id));
                    break;
                case OpenTargetType.Page:
                case OpenTargetType.PageFluid:
                    pairs.Add((PSCLASSID.PAGE, id));
                    break;
                case OpenTargetType.Activity:
                    pairs.Add((PSCLASSID.ACTIVITYNAME, id));
                    break;
                case OpenTargetType.AnalyticModel:
                    pairs.Add((PSCLASSID.ANALYTIC_MODEL_ID, id));
                    break;
                case OpenTargetType.AnalyticType:
                    pairs.Add((PSCLASSID.NONE, id)); // No specific PSCLASSID for analytic types
                    break;
                case OpenTargetType.AppEngineProgram:
                    pairs.Add((PSCLASSID.AEAPPLICATIONID, id));
                    break;
                case OpenTargetType.ApplicationPackage:
                    // Application packages use a hierarchical structure
                    pairs.Add((PSCLASSID.APPLICATION_PACKAGE, id));
                    break;
                case OpenTargetType.ApplicationClass:
                    // Application classes use package root, qualify path, and class name
                    string[] classParts = id.Split(':');
                    var currentClassID = PSCLASSID.APPLICATION_PACKAGE;
                    for (var x = 0; x < classParts.Length; x++)
                    {
                        pairs.Add(((PSCLASSID)currentClassID++, classParts[x]));
                    }

                    /* Last one is always APPLICATION_CLASS */
                    pairs[pairs.Count - 1] = (PSCLASSID.APPLICATION_CLASS, pairs[pairs.Count - 1].Item2);
                    pairs.Add((PSCLASSID.METHOD, "OnExecute"));
                    break;
                case OpenTargetType.ApprovalRuleSet:
                    pairs.Add((PSCLASSID.APPRRULESET, id));
                    break;
                case OpenTargetType.BusinessInterlink:
                    pairs.Add((PSCLASSID.NONE, id)); // No specific PSCLASSID for business interlinks
                    break;
                case OpenTargetType.BusinessProcess:
                    pairs.Add((PSCLASSID.BUSINESSPROCESS, id));
                    break;
                case OpenTargetType.Component:
                    pairs.Add((PSCLASSID.COMPONENT, id));
                    break;
                case OpenTargetType.ComponentInterface:
                    pairs.Add((PSCLASSID.COMPONENTINTERFACE, id));
                    break;
                case OpenTargetType.Field:
                    pairs.Add((PSCLASSID.FIELD, id));
                    break;
                case OpenTargetType.FileLayout:
                    pairs.Add((PSCLASSID.FILELAYOUT, id));
                    break;
                case OpenTargetType.FileReference:
                    pairs.Add((PSCLASSID.FILEREFERENCE, id));
                    break;
                case OpenTargetType.HTML:
                    pairs.Add((PSCLASSID.HTML, id));
                    break;
                case OpenTargetType.Image:
                    pairs.Add((PSCLASSID.IMAGE, id));
                    break;
                case OpenTargetType.Menu:
                    pairs.Add((PSCLASSID.MENU, id));
                    break;
                case OpenTargetType.Message:
                    pairs.Add((PSCLASSID.MESSAGE, id));
                    break;
                case OpenTargetType.OptimizationModel:
                    pairs.Add((PSCLASSID.OPTMODEL, id));
                    break;
                case OpenTargetType.Record:
                    pairs.Add((PSCLASSID.RECORD, id));
                    break;
                case OpenTargetType.SQL:
                    pairs.Add((PSCLASSID.SQL, id));
                    break;
                case OpenTargetType.StyleSheet:
                    pairs.Add((PSCLASSID.STYLESHEET, id));
                    break;
                case OpenTargetType.PagePeopleCode:
                    pairs.Add((PSCLASSID.PAGE, id));  // id is just the page name
                    pairs.Add((PSCLASSID.METHOD, "Activate"));
                    break;

                case OpenTargetType.ComponentPeopleCode:
                    // id format: Component.Market.Method
                    string[] parts = descr.Split('.');
                    pairs.Add((PSCLASSID.COMPONENT, parts[0]));
                    pairs.Add((PSCLASSID.MARKET, parts[1]));
                    pairs.Add((PSCLASSID.METHOD, parts[2]));
                    break;

                case OpenTargetType.ComponentRecordPeopleCode:
                    // id format: Component.Market.Record, descr adds .Method
                    parts = descr.Split('.');
                    pairs.Add((PSCLASSID.COMPONENT, parts[0]));
                    pairs.Add((PSCLASSID.MARKET, parts[1]));
                    pairs.Add((PSCLASSID.RECORD, parts[2]));
                    pairs.Add((PSCLASSID.METHOD, parts[3]));
                    break;

                case OpenTargetType.ComponentRecFieldPeopleCode:
                    // id format: Component.Market.Record.Field, descr adds .Method
                    parts = descr.Split('.');
                    pairs.Add((PSCLASSID.COMPONENT, parts[0]));
                    pairs.Add((PSCLASSID.MARKET, parts[1]));
                    pairs.Add((PSCLASSID.RECORD, parts[2]));
                    pairs.Add((PSCLASSID.FIELD, parts[3]));
                    pairs.Add((PSCLASSID.METHOD, parts[4]));
                    break;

                case OpenTargetType.RecordFieldPeopleCode:
                    // id format: Record.Field, descr adds .Method
                    parts = descr.Split('.');
                    pairs.Add((PSCLASSID.RECORD, parts[0]));
                    pairs.Add((PSCLASSID.FIELD, parts[1]));
                    pairs.Add((PSCLASSID.METHOD, parts[2]));
                    break;

                case OpenTargetType.MenuPeopleCode:
                    // id format: Menu.BarName.ItemName, descr adds .ItemSelected
                    parts = descr.Split('.');
                    pairs.Add((PSCLASSID.MENU, parts[0]));
                    pairs.Add((PSCLASSID.MENUBAR, parts[1]));
                    pairs.Add((PSCLASSID.MENUITEM, parts[2]));
                    pairs.Add((PSCLASSID.METHOD, parts[3]));
                    break;

                case OpenTargetType.AppEnginePeopleCode:
                    // id format: Program.Section.Step, descr has all 7 parts
                    parts = descr.Split('.');
                    pairs.Add((PSCLASSID.AEAPPLICATIONID, parts[0]));
                    pairs.Add((PSCLASSID.AESECTION, parts[1]));
                    pairs.Add((PSCLASSID.MARKET, parts[2]));
                    pairs.Add((PSCLASSID.DBTYPE, parts[3]));
                    pairs.Add((PSCLASSID.EFFDT, parts[4]));
                    pairs.Add((PSCLASSID.AESTEP, parts[5]));
                    pairs.Add((PSCLASSID.METHOD, parts[6]));
                    break;

                case OpenTargetType.ComponentInterfacePeopleCode:
                    // id format: CI name, descr adds .Method
                    parts = descr.Split('.');
                    pairs.Add((PSCLASSID.COMPONENTINTERFACE, parts[0]));
                    pairs.Add((PSCLASSID.METHOD, parts[1]));
                    break;

                case OpenTargetType.MessagePeopleCode:
                    parts = descr.Split('.');
                    pairs.Add((PSCLASSID.MESSAGE, parts[0]));
                    if (parts.Length == 2 && parts[1] == "OnRequest")
                    {
                        pairs.Add((PSCLASSID.METHOD, parts[1]));
                    }
                    else if (parts.Length == 3 && parts[2] == "Subscription")
                    {
                        pairs.Add((PSCLASSID.SUBSCRIPTION, parts[1]));
                        pairs.Add((PSCLASSID.METHOD, parts[2]));
                    }
                    break;
                default:
                    // For any remaining types without specific PSCLASSID mapping
                    pairs.Add((PSCLASSID.NONE, id));
                    break;
            }

            return pairs;
        }


    }
}
