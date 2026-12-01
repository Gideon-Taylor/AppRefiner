using AppRefiner.CodeAssist.Connector;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AppRefiner.Mcp
{
    /// <summary>
    /// The connector's tools. Each one forwards to AppRefiner and returns its answer as JSON; every
    /// rule (which session, which files, the checks) is AppRefiner's. None of them saves anything
    /// to the database.
    /// </summary>
    [McpServerToolType]
    public sealed class ConnectorTools
    {
        public static readonly TimeSpan ShortCall = TimeSpan.FromMinutes(5);

        /// <summary>A sync can read many definitions; stays under Claude Code's 30-minute idle limit for stdio servers.</summary>
        public static readonly TimeSpan SyncCall = TimeSpan.FromMinutes(25);

        /// <summary>Said in every tool's description.</summary>
        public const string ChangedNote =
            " Every answer carries changedByAppRefiner: files AppRefiner changed in the session folder since your last call " +
            "(saved in App Designer and re-read, rejected in review...), each with why. Re-read those before working on them.";

        private static readonly JsonSerializerOptions Pretty = new()
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        private readonly ConnectorClient client;

        public ConnectorTools(ConnectorClient client)
        {
            this.client = client;
        }

        [McpServerTool(Name = ConnectorProtocol.Status, ReadOnly = true, Idempotent = true),
         Description("This code assist session as AppRefiner sees it: the PeopleSoft project and database, whether App Designer is running " +
                     "and connected, whether the project open in App Designer is this session's, how thoroughly check_files can type-check, " +
                     "and the files you have changed since the baseline (what the developer will review). Call this first. Changes nothing." +
                     ChangedNote)]
        public Task<string> Status(CancellationToken cancellation) =>
            Forward(ConnectorProtocol.Status, null, ShortCall, cancellation);

        [McpServerTool(Name = ConnectorProtocol.SyncProject),
         Description("Re-sync the project's definitions in the session folder from the database (not .refs/: use get_definition for those), " +
                     "reading only what was saved since the last sync. Files you changed are kept, never overwritten (listed as keptYourChanges). " +
                     "Use it after the developer says they changed definitions in App Designer. Needs this session's project open in App Designer. " +
                     "Reads the database; writes only the session folder." + ChangedNote)]
        public Task<string> SyncProject(CancellationToken cancellation) =>
            Forward(ConnectorProtocol.SyncProject, null, SyncCall, cancellation);

        [McpServerTool(Name = ConnectorProtocol.GetDefinition),
         Description("Read definitions from the database into .refs/ and return their paths. Definitions outside the project aren't synced " +
                     "up front: fetch the classes, records, SQL... the code uses (and what those use in turn) before relying on them. " +
                     "Each is 'kind:name': app_class:PKG:SUB:Class, function_library:REC.FIELD.Event, record:NAME, field:NAME, sql:NAME, " +
                     "html:NAME, page:NAME, component:NAME.MARKET, message_catalog_entry:SET.NUMBER, app_engine:NAME, role:NAME, " +
                     "permission_list:NAME, service:NAME, service_operation:NAME, message:NAME, menu:NAME, job_definition:NAME, queue:NAME, " +
                     "image:NAME, query:NAME. A definition already in the project isn't fetched (read its project files). " +
                     "Up to 25 per call. Reads the database; writes only .refs/." + ChangedNote)]
        public Task<string> GetDefinition(
            [Description("The definitions, each 'kind:name', e.g. [\"record:PSOPRDEFN\", \"app_class:PTCS_UTIL:Logger\"].")] string[] definitions,
            CancellationToken cancellation = default) =>
            Forward(ConnectorProtocol.GetDefinition, new JsonObject { ["definitions"] = new JsonArray(definitions.Select(d => (JsonNode?)d).ToArray()) },
                ShortCall, cancellation);

        [McpServerTool(Name = ConnectorProtocol.CheckFiles, ReadOnly = true, Idempotent = true),
         Description("Parse and compile-check PeopleCode files (.pcode) in the session folder, as App Designer would compile them. Types " +
                     "resolve from your changed files first (so new methods you added elsewhere count), then the database. Errors (fails " +
                     "App Designer's compile, or compiles but is clearly wrong) will reject a change; warnings never do. Lines and columns " +
                     "are 1-based. Without 'files', checks every PeopleCode file changed since the baseline. Changes nothing." + ChangedNote)]
        public Task<string> CheckFiles(
            [Description("Paths relative to the session folder (or absolute inside it). Omit to check every changed PeopleCode file.")] string[]? files = null,
            CancellationToken cancellation = default)
        {
            JsonObject? args = files == null ? null
                : new JsonObject { ["files"] = new JsonArray(files.Select(f => (JsonNode?)f).ToArray()) };
            return Forward(ConnectorProtocol.CheckFiles, args, ShortCall, cancellation);
        }

        /// <summary>Sends one call and returns AppRefiner's answer as indented JSON, or throws its refusal as a tool error.</summary>
        public async Task<string> Forward(string tool, JsonObject? args, TimeSpan timeout, CancellationToken cancellation)
        {
            ConnectorResponse response;
            try
            {
                response = await client.CallAsync(tool, args, timeout, cancellation).ConfigureAwait(false);
            }
            catch (ConnectorUnavailableException ex)
            {
                throw new McpException(ex.Message);
            }
            catch (InvalidDataException ex)
            {
                throw new McpException($"AppRefiner's answer couldn't be read: {ex.Message}");
            }

            if (!response.Ok)
                throw new McpException($"{response.ErrorKind ?? "failed"}: {response.Error}");
            return (response.Result ?? new JsonObject()).ToJsonString(Pretty);
        }
    }
}
