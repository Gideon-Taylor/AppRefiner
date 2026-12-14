using System.Text.Json.Nodes;

namespace AppRefiner.CodeAssist.Connector
{
    /// <summary>A rule said no; the message goes back to the agent as is.</summary>
    public sealed class ConnectorRefusal : Exception
    {
        public string Kind { get; }

        public ConnectorRefusal(string message, string kind = ConnectorProtocol.ErrorRefused) : base(message)
        {
            Kind = kind;
        }
    }

    /// <summary>The tools, for one session. The real one reads App Designer and the database (<see cref="ConnectorTools"/>).</summary>
    public interface IConnectorBackend
    {
        Task<JsonObject> StatusAsync(CodeAssistSession session, CancellationToken cancellation);
        Task<JsonObject> SyncProjectAsync(CodeAssistSession session, CancellationToken cancellation);
        Task<JsonObject> GetDefinitionAsync(CodeAssistSession session, IReadOnlyList<string> definitions, CancellationToken cancellation);
        Task<JsonObject> CheckFilesAsync(CodeAssistSession session, IReadOnlyList<string>? files, CancellationToken cancellation);
        Task<JsonObject> SubmitChangesAsync(CodeAssistSession session, IReadOnlyList<string> files, string summary, string? developerFix,
            CancellationToken cancellation);
        Task<JsonObject> ReportProgressAsync(CodeAssistSession session, IReadOnlyList<string> files, string note, CancellationToken cancellation);
        Task<JsonObject> ListTicketsAsync(CodeAssistSession session, CancellationToken cancellation);
        Task<JsonObject> FormatSqlAsync(CodeAssistSession session, IReadOnlyList<string> files, CancellationToken cancellation);
        Task<JsonObject> RequestDefinitionWorkAsync(CodeAssistSession session, string title, string reason, IReadOnlyList<string> steps,
            IReadOnlyList<string>? files, IReadOnlyList<string>? verify, bool canDefer, CancellationToken cancellation);
        Task<JsonObject> FindDefinitionsAsync(CodeAssistSession session, IReadOnlyList<string>? kinds, string? name, string? description,
            string? portal, int? limit, CancellationToken cancellation);
        Task<JsonObject> LayoutPageAsync(CodeAssistSession session, string file, CancellationToken cancellation);
        Task<JsonObject> PreviewPageAsync(CodeAssistSession session, string file, CancellationToken cancellation);
        Task<JsonObject> GetSignatureAsync(CodeAssistSession session, string kind, string name, string? member, string? evt,
            CancellationToken cancellation);
    }

    /// <summary>
    /// Turns one request into one answer: checks the tool and its arguments, finds the session the
    /// call's folder belongs to, runs the tool, adds what AppRefiner changed in the folder since the
    /// agent's last call, and logs the call. Routing is by folder only: no tool takes a folder, and a
    /// call from a folder that isn't exactly an open session's is refused.
    /// </summary>
    public sealed class ConnectorDispatcher
    {
        private static readonly Dictionary<string, string[]> KnownArgs = new()
        {
            [ConnectorProtocol.Status] = Array.Empty<string>(),
            [ConnectorProtocol.SyncProject] = Array.Empty<string>(),
            [ConnectorProtocol.GetDefinition] = new[] { "definitions" },
            [ConnectorProtocol.CheckFiles] = new[] { "files" },
            [ConnectorProtocol.SubmitChanges] = new[] { "files", "summary", "developerFix" },
            [ConnectorProtocol.ListTickets] = Array.Empty<string>(),
            [ConnectorProtocol.FormatSql] = new[] { "files" },
            [ConnectorProtocol.RequestDefinitionWork] = new[] { "title", "reason", "steps", "files", "verify", "canDefer" },
            [ConnectorProtocol.FindDefinitions] = new[] { "kinds", "name", "description", "portal", "limit" },
            [ConnectorProtocol.LayoutPage] = new[] { "file" },
            [ConnectorProtocol.PreviewPage] = new[] { "file" },
            [ConnectorProtocol.GetSignature] = new[] { "kind", "name", "member", "event" },
            [ConnectorProtocol.ReportProgress] = new[] { "files", "note" },
        };

        private readonly IConnectorBackend backend;

        public ConnectorDispatcher(IConnectorBackend backend)
        {
            this.backend = backend;
        }

        public async Task<ConnectorResponse> HandleAsync(ConnectorRequest request, ConnectorCaller? caller, CancellationToken cancellation)
        {
            string who = caller == null ? request.Client ?? "unknown" : $"{caller.ProcessName} ({caller.ProcessId})";
            CodeAssistSession? session = null;
            try
            {
                if (!KnownArgs.TryGetValue(request.Tool ?? string.Empty, out var known))
                    throw new ConnectorRefusal($"Unknown tool '{request.Tool}'. The tools are: {string.Join(", ", ConnectorProtocol.Tools)}.",
                        ConnectorProtocol.ErrorInvalid);
                var args = request.Args ?? new JsonObject();
                var unknown = args.Select(a => a.Key).Where(k => !known.Contains(k, StringComparer.Ordinal)).ToList();
                if (unknown.Count > 0)
                    throw new ConnectorRefusal($"{request.Tool} doesn't take {string.Join(", ", unknown)}.", ConnectorProtocol.ErrorInvalid);

                session = CodeAssistSession.FindByFolder(request.Folder) ?? throw new ConnectorRefusal(
                    $"No AppRefiner code assist session is open for {request.Folder ?? "(no folder)"}. The developer starts one in " +
                    "App Designer (palette: \"Code Assist: Start Session\"), and the agent must run in that session's folder.");

                JsonObject result = request.Tool switch
                {
                    ConnectorProtocol.Status => await backend.StatusAsync(session, cancellation).ConfigureAwait(false),
                    ConnectorProtocol.SyncProject => await backend.SyncProjectAsync(session, cancellation).ConfigureAwait(false),
                    ConnectorProtocol.GetDefinition => await backend.GetDefinitionAsync(session, Strings(args, "definitions", required: true)!,
                        cancellation).ConfigureAwait(false),
                    ConnectorProtocol.SubmitChanges => await backend.SubmitChangesAsync(session, Strings(args, "files", required: true)!,
                        Text(args, "summary"), OptionalText(args, "developerFix"), cancellation).ConfigureAwait(false),
                    ConnectorProtocol.ListTickets => await backend.ListTicketsAsync(session, cancellation).ConfigureAwait(false),
                    ConnectorProtocol.FormatSql => await backend.FormatSqlAsync(session, Strings(args, "files", required: true)!, cancellation)
                        .ConfigureAwait(false),
                    ConnectorProtocol.RequestDefinitionWork => await backend.RequestDefinitionWorkAsync(session, Text(args, "title"),
                        Text(args, "reason"), Strings(args, "steps", required: true)!, Strings(args, "files", required: false),
                        Strings(args, "verify", required: false), Bool(args, "canDefer", true), cancellation).ConfigureAwait(false),
                    ConnectorProtocol.FindDefinitions => await backend.FindDefinitionsAsync(session, Strings(args, "kinds", required: false),
                        OptionalText(args, "name"), OptionalText(args, "description"), OptionalText(args, "portal"), Int(args, "limit"), cancellation).ConfigureAwait(false),
                    ConnectorProtocol.LayoutPage => await backend.LayoutPageAsync(session, Text(args, "file"), cancellation).ConfigureAwait(false),
                    ConnectorProtocol.PreviewPage => await backend.PreviewPageAsync(session, Text(args, "file"), cancellation).ConfigureAwait(false),
                    ConnectorProtocol.GetSignature => await backend.GetSignatureAsync(session, Text(args, "kind"), Text(args, "name"),
                        OptionalText(args, "member"), OptionalText(args, "event"), cancellation).ConfigureAwait(false),
                    ConnectorProtocol.ReportProgress => await backend.ReportProgressAsync(session, Strings(args, "files", required: true)!,
                        Text(args, "note"), cancellation).ConfigureAwait(false),
                    _ => await backend.CheckFilesAsync(session, Strings(args, "files", required: false), cancellation).ConfigureAwait(false),
                };

                AttachSessionNews(session, result);
                if (ProgressReminderTools.Contains(request.Tool!)) AttachProgressReminder(session, result);
                Debug.Log($"Connector: {request.Tool} from {who} for {session.ProjectName}: ok");
                return ConnectorResponse.Success(request.Id, result);
            }
            catch (ConnectorRefusal refusal)
            {
                Debug.Log($"Connector: {request.Tool} from {who} for {session?.ProjectName ?? request.Folder}: {refusal.Kind} - {refusal.Message}");
                return ConnectorResponse.Failure(request.Id, refusal.Kind, refusal.Message);
            }
        }

        /// <summary>
        /// What happened in the session since the agent's last call, added to any tool's result: files AppRefiner changed,
        /// tickets the developer answered, requests put off, and files sent back to the agent while their ticket is still
        /// open (<c>returnedFiles</c>, omitted when there are none). Each is reported once.
        /// </summary>
        internal static void AttachSessionNews(CodeAssistSession session, JsonObject result)
        {
            result["changedByAppRefiner"] = new JsonArray(session.TakeNotices()
                .Select(n => (JsonNode)new JsonObject { ["path"] = n.Path, ["why"] = n.Why }).ToArray());
            // Requests the developer answered since the agent last heard (its own call's ticket is in the result).
            result["ticketsClosed"] = new JsonArray(session.Tickets.TakeClosedUnreported()
                .Select(t => (JsonNode)ConnectorTools.TicketJson(t)).ToArray());
            // Definition requests the developer put off: still open, answered later in ticketsClosed.
            var deferred = session.Tickets.TakeDeferredUnreported();
            if (deferred.Count > 0)
                result["ticketsDeferred"] = new JsonArray(deferred.Select(t => (JsonNode)ConnectorTools.TicketJson(t)).ToArray());
            // Files sent back while their ticket is open (a closed ticket's are in ticketsClosed, taken above). A tool that
            // reported its own ticket's returns (submit_changes) already put them here: add to those.
            var returned = session.Tickets.TakeReturnedUnreported();
            if (returned.Count > 0)
            {
                if (result["returnedFiles"] is not JsonArray list) result["returnedFiles"] = list = new JsonArray();
                foreach (var (ticketId, file) in returned) list.Add(ConnectorTools.ReturnedFileJson(ticketId, file));
            }
        }

        /// <summary>The tools whose results remind the agent of report_progress (not report_progress's own).</summary>
        internal static readonly IReadOnlyCollection<string> ProgressReminderTools = new HashSet<string>(StringComparer.Ordinal)
        {
            ConnectorProtocol.Status, ConnectorProtocol.CheckFiles, ConnectorProtocol.SubmitChanges,
        };

        private const int MaxReminderPaths = 10;

        /// <summary>
        /// <c>progressReminder</c>, when the agent changed files that are neither submitted (as they are now) nor covered
        /// by a progress note: "N changed files have no progress note (a, b): call report_progress ...", naming up to
        /// <see cref="MaxReminderPaths"/>. Once per file: a file it was shown for isn't counted again this session.
        /// Leaves out .docs/, .refs/ and the rest of the dot folders (AppRefiner's bookkeeping), the guide files
        /// AppRefiner writes at the root, temp files (not changes at all), and files the developer holds.
        /// </summary>
        internal static void AttachProgressReminder(CodeAssistSession session, JsonObject result)
        {
            List<string> unnoted;
            try
            {
                unnoted = session.Repository.Changes().Select(c => c.Path)
                    .Where(p => !NotTheAgentsWork(p) && session.Ledger.ProgressFor(p) == null && session.Ledger.HoldFor(p) is not { HandedOffByAgent: false })
                    .ToList();
            }
            catch (Exception ex)
            {
                Debug.Log($"Connector: progress reminder skipped: {ex.Message}");
                return;
            }
            // Submitted as it is now (or sent back, or the developer's): not the agent's unreported work. Asked only of
            // files not reminded of yet (it hashes the file).
            var fresh = session.TakeUnremindedOfProgress(unnoted,
                p => SubmissionGate.Evaluate(session, p) is Submission.NotSubmitted or Submission.ChangedSinceSubmit);
            if (fresh.Count == 0) return;
            string listed = string.Join(", ", fresh.Take(MaxReminderPaths));
            if (fresh.Count > MaxReminderPaths) listed += $", and {fresh.Count - MaxReminderPaths} more";
            result["progressReminder"] = $"{fresh.Count} changed file{(fresh.Count == 1 ? " has" : "s have")} no progress note ({listed}): " +
                "call report_progress with what you're doing (see AGENTS.md).";
        }

        /// <summary>A path the progress reminder leaves out: under a dot folder (.docs/, .refs/, .apprefiner/...), a root dot file, or AppRefiner's guide files.</summary>
        private static bool NotTheAgentsWork(string path)
        {
            string normal = path.Replace('\\', '/');
            return normal.StartsWith('.') || AgentFiles.IsTempFile(normal)
                || normal.Equals(ProjectSync.SyncPaths.AgentsFile, StringComparison.OrdinalIgnoreCase)
                || normal.Equals(ProjectSync.SyncPaths.ClaudeFile, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>A required string argument.</summary>
        private static string Text(JsonObject args, string name)
        {
            if (args[name] is JsonValue value && value.TryGetValue(out string? text)) return text;
            throw new ConnectorRefusal($"'{name}' is required and must be a string.", ConnectorProtocol.ErrorInvalid);
        }

        /// <summary>An optional string argument (null when absent).</summary>
        private static string? OptionalText(JsonObject args, string name)
        {
            var node = args[name];
            if (node == null) return null;
            if (node is JsonValue value && value.TryGetValue(out string? text)) return text;
            throw new ConnectorRefusal($"'{name}' must be a string.", ConnectorProtocol.ErrorInvalid);
        }

        /// <summary>An optional whole-number argument (null when absent).</summary>
        private static int? Int(JsonObject args, string name)
        {
            var node = args[name];
            if (node == null) return null;
            if (node is JsonValue value)
            {
                if (value.TryGetValue(out int number)) return number;
                if (value.TryGetValue(out double d) && d == Math.Floor(d) && d >= int.MinValue && d <= int.MaxValue) return (int)d;
            }
            throw new ConnectorRefusal($"'{name}' must be a whole number.", ConnectorProtocol.ErrorInvalid);
        }

        /// <summary>An optional boolean argument.</summary>
        private static bool Bool(JsonObject args, string name, bool absent)
        {
            var node = args[name];
            if (node == null) return absent;
            if (node is JsonValue value && value.TryGetValue(out bool flag)) return flag;
            throw new ConnectorRefusal($"'{name}' must be true or false.", ConnectorProtocol.ErrorInvalid);
        }

        /// <summary>A string array argument; null when absent and not required.</summary>
        private static List<string>? Strings(JsonObject args, string name, bool required)
        {
            var node = args[name];
            if (node == null)
            {
                if (required) throw new ConnectorRefusal($"'{name}' is required.", ConnectorProtocol.ErrorInvalid);
                return null;
            }
            if (node is not JsonArray array)
                throw new ConnectorRefusal($"'{name}' must be an array of strings.", ConnectorProtocol.ErrorInvalid);
            var values = new List<string>();
            foreach (var item in array)
            {
                if (item is not JsonValue value || !value.TryGetValue(out string? text) || string.IsNullOrWhiteSpace(text))
                    throw new ConnectorRefusal($"'{name}' must be an array of non-empty strings.", ConnectorProtocol.ErrorInvalid);
                values.Add(text.Trim());
            }
            return values;
        }
    }
}
