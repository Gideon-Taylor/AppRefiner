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
            _ => kind.ToString(),
        };

        public bool Equals(DefinitionReference? other) => other != null && other.Key == Key;

        public override int GetHashCode() => Key.GetHashCode();
    }
}
