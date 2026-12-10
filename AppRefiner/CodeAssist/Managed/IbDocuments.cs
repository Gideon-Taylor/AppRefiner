namespace AppRefiner.CodeAssist.Managed
{
    // The integration broker files as the managed types read them. Sync writes these with YamlMap (CuratedFormats),
    // so these classes mirror those keys; the schemas in ProjectSync/Schemas are the reference.

    public sealed class IbServiceDocument
    {
        public string Service { get; set; } = string.Empty;
        public string? Description { get; set; }
        public string? Type { get; set; }
        public string? Namespace { get; set; }
        public string? TokenType { get; set; }
        public bool? OpenApi { get; set; }
        public bool? PeoplesoftService { get; set; }
        public string? OwnerId { get; set; }
        public List<string>? Operations { get; set; }
    }

    public sealed class IbServiceOperationDocument
    {
        public string ServiceOperation { get; set; } = string.Empty;
        public string? Service { get; set; }
        public string? Description { get; set; }
        public string? LongDescription { get; set; }
        public string? Type { get; set; }
        public string? Routing { get; set; }
        public string? DefaultVersion { get; set; }
        public string? Alias { get; set; }
        public string? OwnerId { get; set; }
        public IbRestDocument? Rest { get; set; }
        public List<IbVersionDocument>? Versions { get; set; }
        public List<IbHandlerDocument>? Handlers { get; set; }
        public List<IbRoutingDocument>? Routings { get; set; }
        public IbSecurityDocument? Security { get; set; }
    }

    public sealed class IbRestDocument
    {
        public string? Method { get; set; }
        public string? BaseUrl { get; set; }
        public List<string>? UriTemplates { get; set; }
        public string? UriDocument { get; set; }
        public string? RequireVerification { get; set; }
        public bool? UserPasswordRequired { get; set; }
        public bool? OverrideUrl { get; set; }
    }

    public sealed class IbVersionDocument
    {
        public string Version { get; set; } = string.Empty;
        public bool? Active { get; set; }
        public string? Description { get; set; }
        public string? LongDescription { get; set; }
        public bool? NonRepudiation { get; set; }
        public bool? Validate { get; set; }
        public bool? MultipleQueues { get; set; }
        public bool? SynchronousNonBlocking { get; set; }
        public bool? ClientImplementation { get; set; }
        public string? OwnerId { get; set; }
        public IbParameterDocument? Request { get; set; }
        public IbParameterDocument? Response { get; set; }
        public IbParameterDocument? Fault { get; set; }
    }

    public sealed class IbParameterDocument
    {
        public string? Message { get; set; }
        public string? ContentType { get; set; }
        public string? Queue { get; set; }
        public int? StatusCode { get; set; }
        public List<int>? OptionalStatusCodes { get; set; }
    }

    public sealed class IbHandlerDocument
    {
        public string Name { get; set; } = string.Empty;
        public string? Type { get; set; }
        public string? Implementation { get; set; }
        public bool? Active { get; set; }
        public string? Description { get; set; }
        public string? AppClass { get; set; }
        public string? Method { get; set; }
        public int? Sequence { get; set; }
        public string? OwnerId { get; set; }
    }

    public sealed class IbRoutingDocument
    {
        public string Name { get; set; } = string.Empty;
        public bool? Generated { get; set; }
        public bool? Active { get; set; }
        public string? Version { get; set; }
        public string? Type { get; set; }
        public string? From { get; set; }
        public string? To { get; set; }
        public string? Method { get; set; }
        public Dictionary<string, object>? Connector { get; set; }
        public List<string>? Parameters { get; set; }
        public string? Description { get; set; }
    }

    public sealed class IbSecurityDocument
    {
        public List<string>? PermissionLists { get; set; }
        public List<Dictionary<string, object>>? OtherAccess { get; set; }
    }

    public sealed class IbMessageDocument
    {
        public string Message { get; set; } = string.Empty;
        public string? Description { get; set; }
        public string? LongDescription { get; set; }
        public string? XmlAlias { get; set; }
        public string? OwnerId { get; set; }
        public List<IbMessageVersionDocument>? Versions { get; set; }
    }

    public sealed class IbMessageVersionDocument
    {
        public string Version { get; set; } = string.Empty;
        public string? Type { get; set; }
        public object? Schema { get; set; }
        public string? Document { get; set; }
        public List<Dictionary<string, object>>? Records { get; set; }
    }

    public sealed class IbDocumentDocument
    {
        public string Document { get; set; } = string.Empty;
        public string Package { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string? Description { get; set; }
        public bool? Container { get; set; }
        public bool? Private { get; set; }
        public bool? Imported { get; set; }
        public bool? Generated { get; set; }
        public bool? ComplexPrimitive { get; set; }
        public List<IbElementDocument>? Elements { get; set; }
        public Dictionary<string, Dictionary<string, object>?>? Formats { get; set; }
        public List<string>? Messages { get; set; }
    }

    public sealed class IbElementDocument
    {
        public string? Name { get; set; }
        public string? Label { get; set; }
        public bool? Required { get; set; }
        public string? Type { get; set; }
        public int? Length { get; set; }
        public int? Decimals { get; set; }
        public string? Max { get; set; }
        public string? Min { get; set; }
        public List<string>? Values { get; set; }
        public List<IbElementDocument>? Elements { get; set; }
    }

    /// <summary>References between the integration broker files, as the files write them.</summary>
    public static class IbRefs
    {
        public static string ServicePath(string name) => ProjectSync.SyncPaths.Relative("integration_broker", "services", name + ".yaml");
        public static string OperationPath(string name) => ProjectSync.SyncPaths.Relative("integration_broker", "service_operations", name + ".yaml");
        public static string MessagePath(string name) => ProjectSync.SyncPaths.Relative("integration_broker", "messages", name + ".yaml");
        public static string DocumentPath(string package, string name, string version) =>
            ProjectSync.SyncPaths.Relative("integration_broker", "documents", package, $"{name}.{version}.yaml");

        /// <summary>MESSAGE.VERSION (or MESSAGE) as (message, version); the version is what follows the last dot.</summary>
        public static (string Message, string Version) Message(string reference)
        {
            string r = reference.Trim();
            int dot = r.LastIndexOf('.');
            return dot <= 0 ? (r.ToUpperInvariant(), "") : (r[..dot].ToUpperInvariant(), r[(dot + 1)..]);
        }

        /// <summary>PACKAGE/DOCUMENT.VERSION as (package, document, version), or null.</summary>
        public static (string Package, string Document, string Version)? Document(string? reference)
        {
            if (string.IsNullOrWhiteSpace(reference)) return null;
            int slash = reference.IndexOf('/');
            if (slash <= 0) return null;
            string rest = reference[(slash + 1)..].Trim();
            int dot = rest.LastIndexOf('.');
            if (dot <= 0) return null;
            return (reference[..slash].Trim(), rest[..dot], rest[(dot + 1)..]);
        }
    }
}
