namespace AppRefiner.ProjectSync.References
{
    public enum ReferenceKind
    {
        /// <summary>Application class, <c>PKG:SUB:Class</c>.</summary>
        AppClass,
        /// <summary>Record field PeopleCode a <c>Declare Function</c> points at, <c>REC.FIELD.Event</c>.</summary>
        FunctionLibrary,
        Sql,
        Html,
        Record,
        Field,
        Role,
        /// <summary>Permission list, by CLASSID.</summary>
        PermissionList,
        /// <summary>Application Engine program, by AE_APPLID: all its sections, SQL and PeopleCode.</summary>
        AppEngine,
        /// <summary>Integration Broker service, by IB_SERVICENAME.</summary>
        Service,
        /// <summary>Integration Broker service operation, by IB_OPERATIONNAME.</summary>
        ServiceOperation,
        /// <summary>Integration Broker message, by MSGNAME.</summary>
        Message,
        /// <summary>Message catalog entry, as SET.NUMBER.</summary>
        MessageCatalogEntry,
        /// <summary>Image definition, by name.</summary>
        Image,
        /// <summary>Component, as COMPONENT.MARKET (GBL when the referrer doesn't say; the loader falls back to the market that exists).</summary>
        Component,
        /// <summary>Menu, by MENUNAME.</summary>
        Menu,
        /// <summary>Process scheduler job definition, by PRCSJOBNAME.</summary>
        JobDefinition,
        /// <summary>Integration Broker queue, by QUEUENAME.</summary>
        Queue,
        /// <summary>Page, by PNLNAME.</summary>
        Page,
        /// <summary>Public PS Query, by QRYNAME.</summary>
        Query,
        /// <summary>Integration Broker document, as PACKAGE/DOCUMENT.VERSION (names keep their case).</summary>
        Document,
        /// <summary>Process scheduler process definition, as TYPE:NAME (process types have spaces, so a colon separates).</summary>
        ProcessDefinition,
        /// <summary>Process scheduler recurrence, by RECURNAME (names keep their case).</summary>
        Recurrence,
        /// <summary>Public connected query (Connected Query Manager), by CONQRSNAME.</summary>
        ConnectedQuery,
        /// <summary>
        /// Tree, as NAME or NAME.YYYY-MM-DD (the latest effective date when none is given); one keyed by SetID as
        /// SETID/NAME or SETID/SETCNTRLVALUE/NAME, the folders sync writes it in.
        /// </summary>
        Tree,
        /// <summary>Query access group, by ACCESS_GROUP.</summary>
        AccessGroup,
        /// <summary>Portal registry content reference, as PORTAL:NAME (PORTAL_NAME, PORTAL_OBJNAME; the object name as stored, some are mixed case).</summary>
        ContentReference,
        /// <summary>Portal registry folder, as PORTAL:NAME.</summary>
        PortalFolder,
        /// <summary>Component interface, by BCNAME.</summary>
        ComponentInterface,
        /// <summary>URL definition, by URL_ID.</summary>
        UrlDefinition,
        /// <summary>Field format family, by FORMATFAMILY.</summary>
        FieldFormat,
        /// <summary>Windows-client style, by STYLENAME (mixed case, may have spaces).</summary>
        Style,
        /// <summary>Color definition, by COLORNAME (mixed case).</summary>
        Color,
        /// <summary>Related content service definition, by PTCS_SERVICEID.</summary>
        RelatedContentDefinition,
        /// <summary>A content reference's related content settings, as PORTAL:CREF.</summary>
        RelatedContentService,
        /// <summary>A related content service assigned to a content reference, as PORTAL:CREF:SERVICE:INSTANCE.</summary>
        RelatedContentConfiguration,
        /// <summary>A related content menu layout, as PORTAL:CREF:MENU_ID.</summary>
        RelatedContentLayout,
        /// <summary>Search Framework attribute, by PTSF_SRCATTR_NAME.</summary>
        SearchAttribute,
        /// <summary>Search Framework search definition, by PTSF_SBO_NAME.</summary>
        SearchDefinition,
        /// <summary>Search Framework search category, by PTSF_SRCCAT_NAME.</summary>
        SearchCategory,
    }

    /// <summary>
    /// A definition some code refers to. Names compare case-insensitively (PeopleSoft names
    /// do), so <see cref="Key"/> is what identifies one.
    /// </summary>
    public sealed record DefinitionReference(ReferenceKind Kind, string Name)
    {
        public string Key { get; } = $"{Kind}:{Name.Trim().ToUpperInvariant()}";

        public string KindLabel => KindName(Kind);

        public string Label => $"{KindLabel} {Name}";

        /// <summary>A document reference's keys (package, document, version), or null if it isn't PACKAGE/DOCUMENT.VERSION.</summary>
        public static string[]? DocumentKeys(string name)
        {
            int slash = name.IndexOf('/');
            if (slash <= 0) return null;
            string rest = name[(slash + 1)..].Trim();
            int dot = rest.LastIndexOf('.');
            if (dot <= 0 || dot == rest.Length - 1) return null;
            return new[] { name[..slash].Trim(), rest[..dot].Trim(), rest[(dot + 1)..].Trim() };
        }

        /// <summary>A process definition reference's keys (type, name), or null if it isn't TYPE:NAME.</summary>
        public static string[]? ProcessKeys(string name)
        {
            int colon = name.IndexOf(':');
            if (colon <= 0) return null;
            string type = name[..colon].Trim(), process = name[(colon + 1)..].Trim();
            return type.Length == 0 || process.Length == 0 || process.Contains(':') ? null : new[] { type, process };
        }

        /// <summary>
        /// A tree reference's keys (SetID, set control value, tree, effective date), upper-cased, or null if it isn't
        /// [SETID/[SETCNTRLVALUE/]]NAME[.YYYY-MM-DD]. A key that isn't given is "": no SetID, and the latest effective date.
        /// </summary>
        public static string[]? TreeKeys(string name)
        {
            string[] parts = name.Split('/').Select(p => p.Trim().ToUpperInvariant()).ToArray();
            if (parts.Length > 3) return null;
            string tree = parts[^1], effDt = string.Empty;
            var dated = System.Text.RegularExpressions.Regex.Match(tree, @"^(.*)\.(\d{4}-\d{2}-\d{2})$");
            if (dated.Success) (tree, effDt) = (dated.Groups[1].Value.Trim(), dated.Groups[2].Value);
            if (tree.Length == 0) return null;
            return new[] { parts.Length > 1 ? parts[0] : string.Empty, parts.Length > 2 ? parts[1] : string.Empty, tree, effDt };
        }

        /// <summary>
        /// A content reference's or portal folder's keys (portal, object name), or null if it isn't PORTAL:NAME. The portal
        /// is upper-cased; the object name is kept as typed (some are mixed case, e.g. EP_PTD_Pricing_Calendar, and the
        /// database matches it exactly).
        /// </summary>
        public static string[]? PortalKeys(string name)
        {
            string[] parts = name.Split(':').Select(p => p.Trim()).ToArray();
            return parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0 ? new[] { parts[0].ToUpperInvariant(), parts[1] } : null;
        }

        /// <summary>
        /// The keys of a name made of <paramref name="count"/> colon-separated parts (PORTAL:CREF[:...]), or null if it
        /// has another number of parts or a blank one. The first part, a portal, is upper-cased; the rest are kept as typed
        /// (content reference names can be mixed case).
        /// </summary>
        public static string[]? ColonKeys(string name, int count)
        {
            string[] parts = name.Split(':').Select(p => p.Trim()).ToArray();
            if (parts.Length != count || parts.Any(p => p.Length == 0)) return null;
            parts[0] = parts[0].ToUpperInvariant();
            return parts;
        }

        /// <summary>How many colon-separated parts a kind's name has: 1 for a plain name, more for the related content kinds.</summary>
        public static int NameParts(ReferenceKind kind) => kind switch
        {
            ReferenceKind.RelatedContentService => 2,
            ReferenceKind.RelatedContentLayout => 3,
            ReferenceKind.RelatedContentConfiguration => 4,
            _ => 1,
        };

        public static string KindName(ReferenceKind kind) => kind switch
        {
            ReferenceKind.AppClass => "App class",
            ReferenceKind.FunctionLibrary => "Function library",
            ReferenceKind.Sql => "SQL",
            ReferenceKind.Html => "HTML",
            ReferenceKind.Record => "Record",
            ReferenceKind.Field => "Field",
            ReferenceKind.Role => "Role",
            ReferenceKind.PermissionList => "Permission list",
            ReferenceKind.AppEngine => "App Engine",
            ReferenceKind.Service => "Service",
            ReferenceKind.ServiceOperation => "Service operation",
            ReferenceKind.Message => "Message",
            ReferenceKind.MessageCatalogEntry => "Message catalog entry",
            ReferenceKind.Image => "Image",
            ReferenceKind.Component => "Component",
            ReferenceKind.Menu => "Menu",
            ReferenceKind.JobDefinition => "Job definition",
            ReferenceKind.Queue => "IB queue",
            ReferenceKind.Page => "Page",
            ReferenceKind.Query => "Query",
            ReferenceKind.Document => "Document",
            ReferenceKind.ProcessDefinition => "Process definition",
            ReferenceKind.Recurrence => "Recurrence",
            ReferenceKind.ConnectedQuery => "Connected query",
            ReferenceKind.Tree => "Tree",
            ReferenceKind.AccessGroup => "Access group",
            ReferenceKind.ContentReference => "Content reference",
            ReferenceKind.PortalFolder => "Portal folder",
            ReferenceKind.ComponentInterface => "Component interface",
            ReferenceKind.UrlDefinition => "URL definition",
            ReferenceKind.FieldFormat => "Field format",
            ReferenceKind.Style => "Style",
            ReferenceKind.Color => "Color",
            ReferenceKind.RelatedContentDefinition => "Related content service definition",
            ReferenceKind.RelatedContentService => "Related content settings",
            ReferenceKind.RelatedContentConfiguration => "Related content configuration",
            ReferenceKind.RelatedContentLayout => "Related content layout",
            ReferenceKind.SearchAttribute => "Search attribute",
            ReferenceKind.SearchDefinition => "Search definition",
            ReferenceKind.SearchCategory => "Search category",
            _ => kind.ToString(),
        };

        public bool Equals(DefinitionReference? other) => other != null && other.Key == Key;

        public override int GetHashCode() => Key.GetHashCode();
    }
}
