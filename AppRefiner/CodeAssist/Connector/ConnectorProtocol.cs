using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AppRefiner.CodeAssist.Connector
{
    /// <summary>One call from the MCP server to AppRefiner: one JSON line.</summary>
    public sealed class ConnectorRequest
    {
        /// <summary>Echoed in the response.</summary>
        public long Id { get; set; }
        /// <summary>One of <see cref="ConnectorProtocol.Tools"/>.</summary>
        public string Tool { get; set; } = string.Empty;
        /// <summary>The tool's arguments; may be null.</summary>
        public JsonObject? Args { get; set; }
        /// <summary>The agent's session folder: it picks the code assist session the call is for.</summary>
        public string? Folder { get; set; }
        /// <summary>Who is calling, e.g. "AppRefiner.Mcp/1.0", for the log.</summary>
        public string? Client { get; set; }
    }

    /// <summary>The answer to one <see cref="ConnectorRequest"/>: one JSON line.</summary>
    public sealed class ConnectorResponse
    {
        public long Id { get; set; }
        /// <summary>True: <see cref="Result"/> holds the tool's answer. False: <see cref="Error"/> says why not.</summary>
        public bool Ok { get; set; }
        public JsonObject? Result { get; set; }
        public string? Error { get; set; }
        /// <summary>
        /// For a refusal: "refused" (a rule said no), "busy" (another request ran past the queue wait),
        /// "invalid" (bad request), or "failed" (something went wrong).
        /// </summary>
        public string? ErrorKind { get; set; }

        public static ConnectorResponse Success(long id, JsonObject result) => new() { Id = id, Ok = true, Result = result };

        public static ConnectorResponse Failure(long id, string kind, string error) =>
            new() { Id = id, Ok = false, ErrorKind = kind, Error = error };
    }

    /// <summary>
    /// The wire format between <c>AppRefiner.Mcp</c> (the stdio MCP server a coding agent starts)
    /// and AppRefiner: a named pipe only the signed-in Windows user can open, one request per
    /// connection, one JSON line each way. This file is compiled into both projects (linked), so
    /// it depends on nothing else in AppRefiner.
    /// </summary>
    public static class ConnectorProtocol
    {
        public const int Version = 1;

        /// <summary>A request line longer than this is refused unread.</summary>
        public const int MaxRequestBytes = 4 * 1024 * 1024;

        /// <summary>A response line longer than this is refused by the client.</summary>
        public const int MaxResponseBytes = 32 * 1024 * 1024;

        /// <summary>The most matches find_definitions returns per kind.</summary>
        public const int MaxFindPerKind = 500;

        /// <summary>The most definitions one get_definition call fetches.</summary>
        public const int MaxDefinitionsPerCall = 25;

        public const string ErrorRefused = "refused";
        public const string ErrorBusy = "busy";
        public const string ErrorInvalid = "invalid";
        public const string ErrorFailed = "failed";

        public const string Status = "status";
        public const string SyncProject = "sync_project";
        public const string GetDefinition = "get_definition";
        public const string CheckFiles = "check_files";
        public const string SubmitChanges = "submit_changes";
        public const string ListTickets = "list_tickets";
        public const string FormatSql = "format_sql";
        public const string RequestDefinitionWork = "request_definition_work";
        public const string FindDefinitions = "find_definitions";
        public const string LayoutPage = "layout_page";
        public const string PreviewPage = "preview_page";
        public const string GetSignature = "get_signature";
        public const string ReportProgress = "report_progress";

        /// <summary>Every tool the connector answers. There is no other.</summary>
        public static readonly IReadOnlyList<string> Tools = new[] { Status, SyncProject, GetDefinition, CheckFiles, SubmitChanges, ListTickets, FormatSql, RequestDefinitionWork, FindDefinitions,
            LayoutPage, PreviewPage, GetSignature, ReportProgress };

        /// <summary>
        /// The pipe's name for a Windows account: per user, so two people on one machine (a shared
        /// RDP host) never meet on one pipe.
        /// </summary>
        public static string PipeNameFor(string userSid) => "AppRefiner.CodeAssist.v1." + userSid;

        /// <summary>The pipe's name for the account this process runs as.</summary>
        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        public static string PipeNameForCurrentUser() =>
            PipeNameFor(WindowsIdentity.GetCurrent().User?.Value
                        ?? throw new InvalidOperationException("The current Windows account has no SID."));

        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
            // Readable text for the agent rather than escape codes. Nothing here is put into HTML.
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        private static readonly UTF8Encoding Utf8NoBom = new(false);

        /// <summary>Writes one value as one line (JSON never contains a raw line end) and flushes.</summary>
        public static async Task WriteLineAsync<T>(Stream stream, T value, CancellationToken cancellation)
        {
            byte[] bytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(value, JsonOptions) + "\n");
            await stream.WriteAsync(bytes, cancellation).ConfigureAwait(false);
            await stream.FlushAsync(cancellation).ConfigureAwait(false);
        }

        /// <summary>
        /// Reads one line (up to <paramref name="maxBytes"/>) and parses it. Null at end of stream
        /// before any byte. Throws <see cref="InvalidDataException"/> on an over-long line or text
        /// that isn't one JSON value of the type.
        /// </summary>
        public static async Task<T?> ReadLineAsync<T>(Stream stream, int maxBytes, CancellationToken cancellation) where T : class
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            while (true)
            {
                // A pipe read returns what has arrived, so this never waits past the line end:
                // each side writes exactly one line per connection.
                int read = await stream.ReadAsync(chunk, cancellation).ConfigureAwait(false);
                if (read == 0)
                {
                    if (buffer.Length == 0) return null;
                    break;
                }
                int end = Array.IndexOf(chunk, (byte)'\n', 0, read);
                buffer.Write(chunk, 0, end < 0 ? read : end);
                if (buffer.Length > maxBytes)
                    throw new InvalidDataException($"The line is longer than {maxBytes} bytes.");
                if (end >= 0) break;
            }

            string text = Utf8NoBom.GetString(buffer.GetBuffer(), 0, (int)buffer.Length).TrimEnd('\r');
            try
            {
                return JsonSerializer.Deserialize<T>(text, JsonOptions)
                       ?? throw new InvalidDataException("The line holds JSON null.");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"The line isn't valid JSON: {ex.Message}");
            }
        }
    }
}
