using AppRefiner.CodeAssist.Connector;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AppRefiner.Mcp
{
    /// <summary>A field label in request_field_change.</summary>
    public sealed class FieldLabelArg
    {
        [Description("The label id (letters, digits, _; at most 18). A field's main label usually has the field's name.")]
        public required string Id { get; set; }

        [Description("Long name, at most 30 characters. Required unless delete.")]
        public string? LongName { get; set; }

        [Description("Short name, at most 15 characters. Required unless delete.")]
        public string? ShortName { get; set; }

        [Description("Make this the field's default label. On create, the first label is the default when none is marked.")]
        public bool? Default { get; set; }

        [Description("Update only: remove this label (a field's only label can't be removed).")]
        public bool? Delete { get; set; }
    }

    /// <summary>
    /// The connector's tools. Each one forwards to AppRefiner and returns its answer as JSON; every
    /// rule (which session, which files, the checks) is AppRefiner's. None of them saves anything
    /// to the database: request_field_change only queues a change that the developer applies.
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
            "(saved in App Designer and re-read, rejected in review...), each with why. Re-read those before working on them. " +
            "It also carries ticketsClosed: submit_changes and request_definition_work tickets the developer answered since your last call " +
            "(and ticketsDeferred, when present: definition requests the developer put off until later). Each answer is reported once: " +
            "a ticket already shown in a call's own result or in list_tickets doesn't appear in ticketsClosed again.";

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

        [McpServerTool(Name = ConnectorProtocol.FindDefinitions, ReadOnly = true, Idempotent = true),
         Description("Search the database for definitions by name and/or description, e.g. every field starting ZZ_. 'name' is a " +
                     "prefix: \"ZZ_\" finds ZZ_..., _ is a literal underscore, and % or * match anything (\"%STATUS\" finds names " +
                     "containing STATUS). 'description' finds descriptions containing the text, ignoring case. Each match is " +
                     "'kind:name', ready for get_definition, with its description. Kinds: field, record, page, component, sql, " +
                     "html, image, menu, message, app_engine, app_class (app_class names are PKG:SUB:Class and match anywhere). " +
                     "Changes nothing." + ChangedNote)]
        public Task<string> FindDefinitions(
            [Description("Name prefix, with % or * as wildcards, e.g. \"ZZ_\" or \"%_STATUS\".")] string? name = null,
            [Description("Text the description contains.")] string? description = null,
            [Description("Kinds to search (default: all of them), e.g. [\"field\"].")] string[]? kinds = null,
            [Description("Most matches per kind (default 100, at most 500). The answer says when a kind had more.")] int? limit = null,
            CancellationToken cancellation = default)
        {
            var args = new JsonObject();
            if (name != null) args["name"] = name;
            if (description != null) args["description"] = description;
            if (kinds != null) args["kinds"] = new JsonArray(kinds.Select(k => (JsonNode?)k).ToArray());
            if (limit != null) args["limit"] = limit;
            return Forward(ConnectorProtocol.FindDefinitions, args, ShortCall, cancellation);
        }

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

        [McpServerTool(Name = ConnectorProtocol.SubmitChanges),
         Description("Ask the developer to accept changed files. AppRefiner checks them first: PeopleCode errors (as check_files) " +
                     "or a save in App Designer since your baseline refuse the submission, with what to fix (submitted: false). " +
                     "Otherwise it opens a ticket and shows the change in the developer's review window, then waits up to a minute. " +
                     "The answer per file: accepted (saved in App Designer as you wrote it, or marked done), accepted with changes " +
                     "(saved differently: re-read the file), or declined (with the developer's reason if given). If the developer " +
                     "hasn't answered in time, the ticket is 'waiting for the developer' and the answer arrives in ticketsClosed " +
                     "on a later call. The developer watches your changes in AppRefiner's review window as you work: submit each " +
                     "piece of code (.pcode, SQL, HTML) as soon as it's ready, files that belong together in one call, rather than " +
                     "everything at the end, and carry on with the next piece. " +
                     "Nothing is saved to the database by this tool: the developer saves in App Designer." + ChangedNote)]
        public Task<string> SubmitChanges(
            [Description("Paths of the changed files to submit, relative to the session folder.")] string[] files,
            [Description("What the change does and why, in a sentence or two, for the developer reviewing it.")] string summary,
            CancellationToken cancellation = default) =>
            Forward(ConnectorProtocol.SubmitChanges, new JsonObject
            {
                ["files"] = new JsonArray(files.Select(f => (JsonNode?)f).ToArray()),
                ["summary"] = summary,
            }, ShortCall, cancellation);

        [McpServerTool(Name = ConnectorProtocol.FormatSql, Idempotent = true),
         Description("Lay out .sql files the way the project's SQL is synced (keywords upper case, one clause per line, " +
                     "meta-SQL such as %DateOut and :1 binds understood). AppRefiner rewrites the files in place: you don't " +
                     "write the result yourself, and you re-read a file before editing it further. Run it on SQL you changed " +
                     "before submit_changes, so the developer's diff shows only your change." + ChangedNote)]
        public Task<string> FormatSql(
            [Description("Paths of .sql files in the session folder.")] string[] files,
            CancellationToken cancellation = default) =>
            Forward(ConnectorProtocol.FormatSql, new JsonObject { ["files"] = new JsonArray(files.Select(f => (JsonNode?)f).ToArray()) },
                ShortCall, cancellation);

        [McpServerTool(Name = ConnectorProtocol.RequestDefinitionWork),
         Description("Ask the developer for App Designer work you can't do in files: a new field, record or field changes, a new " +
                     "SQL object, adding a definition to the project, a page or component change... Write it as ordered steps a " +
                     "developer follows in App Designer, bundled into one request per piece of work, with why the code needs it. " +
                     "AppRefiner shows it to the developer, who answers done, later or declined, then waits up to a minute. On done, " +
                     "AppRefiner checks that each 'verify' definition exists in the database and re-syncs it (project definitions " +
                     "into the project files, others into .refs/): the answer lists the re-synced files to read. Later keeps the " +
                     "request open (the answer comes in ticketsClosed); unanswered in time, it arrives in ticketsDeferred or " +
                     "ticketsClosed on a later call. Ask before writing code that depends on the definition, and don't submit that " +
                     "code until the request is done. Nothing is saved to the database by this tool." + ChangedNote)]
        public Task<string> RequestDefinitionWork(
            [Description("A short title, e.g. \"Add field GT_STATUS to GT_ORDER_TBL\".")] string title,
            [Description("Why the code needs it, in a sentence or two.")] string reason,
            [Description("The steps in App Designer, in order, each one action (\"Open record GT_ORDER_TBL\", \"Insert field GT_STATUS after ORDER_ID\", \"Save, then build the record (alter tables)\").")] string[] steps,
            [Description("Definitions that must exist when it's done, as get_definition takes them ('record:GT_ORDER_TBL', 'field:GT_STATUS'). Checked and re-synced on done.")] string[]? verify = null,
            [Description("Session files that need this work (your code that uses the new definition).")] string[]? files = null,
            [Description("Whether the developer may put it off (default true). False when you can't continue without it.")] bool canDefer = true,
            CancellationToken cancellation = default)
        {
            var args = new JsonObject
            {
                ["title"] = title,
                ["reason"] = reason,
                ["steps"] = new JsonArray(steps.Select(s => (JsonNode?)s).ToArray()),
                ["canDefer"] = canDefer,
            };
            if (verify != null) args["verify"] = new JsonArray(verify.Select(v => (JsonNode?)v).ToArray());
            if (files != null) args["files"] = new JsonArray(files.Select(f => (JsonNode?)f).ToArray());
            return Forward(ConnectorProtocol.RequestDefinitionWork, args, ShortCall, cancellation);
        }

        [McpServerTool(Name = ConnectorProtocol.RequestFieldChange),
         Description("Queue a new field, a change to an existing field, or a field's deletion, for the developer to apply. Use this rather than " +
                     "request_definition_work for fields. AppRefiner checks the request now (refusing, with why, if it can't be done), " +
                     "then answers at once with a ticket number; nothing changes yet. The developer sees the exact change in AppRefiner " +
                     "and clicks Apply, which has AppRefiner make it in the database (all of it or none) and re-sync field:NAME into " +
                     ".refs/ (or the project, if the field is in it), or declines it. The answer comes in ticketsClosed on a later call, " +
                     "or ask list_tickets. Ask before writing code that needs the field, and don't submit that code until the ticket " +
                     "is done. Create: type, size and at least one label. Update: any of size, description, labels (added or " +
                     "updated by id, or deleted); the type can't change. Delete: only the field and reason; refused while any record has the " +
                     "field (the answer names them), and on Apply the field's synced files are removed. Adding the field to a record, or " +
                     "taking it off one, is still request_definition_work." +
                     ChangedNote)]
        public Task<string> RequestFieldChange(
            [Description("The field name (upper case; letters, digits, _; at most 18 characters).")] string field,
            [Description("\"create\" for a new field, \"update\" to change one, \"delete\" to remove one.")] string action,
            [Description("Why the code needs it, in a sentence or two, for the developer.")] string reason,
            [Description("Create only: char, long_char, number, signed_number, date, time or datetime.")] string? type = null,
            [Description("char: length 1-254 (required on create). long_char: maximum length, 0 = no limit.")] int? length = null,
            [Description("number/signed_number: integer positions (required on create). Integer plus decimal positions: 1-31.")] int? integerPositions = null,
            [Description("number/signed_number: decimal positions (default 0 on create).")] int? decimalPositions = null,
            [Description("The field's description.")] string? description = null,
            [Description("Labels. Create: at least one. Update: each added or updated by id, or deleted with delete: true.")] FieldLabelArg[]? labels = null,
            [Description("Session files that need this field (your code that uses it).")] string[]? files = null,
            CancellationToken cancellation = default)
        {
            var args = new JsonObject { ["field"] = field, ["action"] = action, ["reason"] = reason };
            if (type != null) args["type"] = type;
            if (length != null) args["length"] = length;
            if (integerPositions != null) args["integerPositions"] = integerPositions;
            if (decimalPositions != null) args["decimalPositions"] = decimalPositions;
            if (description != null) args["description"] = description;
            if (labels != null)
            {
                args["labels"] = new JsonArray(labels.Where(l => l != null).Select(l =>
                {
                    var label = new JsonObject { ["id"] = l.Id };
                    if (l.LongName != null) label["longName"] = l.LongName;
                    if (l.ShortName != null) label["shortName"] = l.ShortName;
                    if (l.Default == true) label["default"] = true;
                    if (l.Delete == true) label["delete"] = true;
                    return (JsonNode?)label;
                }).ToArray());
            }
            if (files != null) args["files"] = new JsonArray(files.Select(f => (JsonNode?)f).ToArray());
            return Forward(ConnectorProtocol.RequestFieldChange, args, ShortCall, cancellation);
        }

        [McpServerTool(Name = ConnectorProtocol.ListTickets, ReadOnly = true, Idempotent = true),
         Description("Your submit_changes, request_definition_work and request_field_change tickets: those still open (waiting, or deferred), and recently closed ones with the outcome " +
                     "for each file (accepted, accepted with changes, declined with a reason, superseded), or the answer to each request. " +
                     "Changes no files; tickets listed here count as reported and won't come again in ticketsClosed." + ChangedNote)]
        public Task<string> ListTickets(CancellationToken cancellation) =>
            Forward(ConnectorProtocol.ListTickets, null, ShortCall, cancellation);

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
