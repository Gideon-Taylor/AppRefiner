using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.LiveProject;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// Message schemas (project type 90, keys SCHEMA = message, MESSAGE_VERSION) as
    /// <c>integration_broker/messages/&lt;MESSAGE&gt;.&lt;VERSION&gt;.xsd</c>, beside the message's YAML.
    /// Stored in PSIBMSGSCHEMA as one zlib stream split across rows (DATASEQNO, IB_SCHEMADATA).
    /// The XSD is the whole file; there's no YAML for it.
    /// </summary>
    public sealed class MessageSchemaSyncHandler : IProjectSyncHandler
    {
        private static readonly GenericDefinitionSpec Spec = new("Message Schema", new[] { "MSGNAME", "APMSGVER" },
            new[] { new GenericTableSpec("PSIBMSGSCHEMA", ".xsd") });

        public string Kind => "Message Schema";

        public bool CanHandle(LiveProjectItem item) =>
            item.ObjectType == ProjectObjectType.MessageSchema && Keys(item) is { } keys && keys.Message.Length > 0 && keys.Version.Length > 0;

        /// <summary>Filtered by the message name.</summary>
        public SyncSubject Subject(LiveProjectItem item)
        {
            var (message, version) = Keys(item)!.Value;
            return new SyncSubject(message, PrefixRule.Name, dm => GenericDefinitionReader.Read(dm, Spec, new[] { message, version })?.LastUpdOprid);
        }

        public static string PathFor(string message, string version) =>
            SyncPaths.Path("integration_broker", "messages", SyncPaths.Joined(new[] { message, version }, ".xsd"));

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager)
        {
            var (message, version) = Keys(item)!.Value;
            var definition = GenericDefinitionReader.Read(dataManager, Spec, new[] { message, version });
            string? xsd = definition?.Tables.FirstOrDefault(t => t.RecName == "PSIBMSGSCHEMA")?.Text;
            return string.IsNullOrEmpty(xsd)
                ? Array.Empty<SyncFile>()
                : new[] { new SyncFile(PathFor(message, version), xsd) };
        }

        /// <summary>The message (first key) and version (second); null if the item has fewer keys.</summary>
        private static (string Message, string Version)? Keys(LiveProjectItem item)
        {
            var values = item.Keys.Where(k => k.ClassId != 0).Select(k => k.Value?.Trim() ?? string.Empty).ToList();
            return values.Count < 2 ? null : (values[0], values[1]);
        }
    }
}
