using AppRefiner.CodeAssist.Connector;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AppRefiner.Mcp
{
    /// <summary>
    /// The connector's tools. Each one forwards to AppRefiner and returns its answer as JSON; every
    /// rule (which session, which files, the checks) is AppRefiner's. None of them saves anything
    /// to the database: a submitted field or record file is only applied when the developer clicks Apply.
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
            "It carries notices about a file the same way (the developer is fixing it: don't edit it; the developer fixed and saved it: " +
            "the why carries their changes to your version as a diff, '-' your lines and '+' theirs). " +
            "It also carries ticketsClosed: submit_changes and request_definition_work tickets the developer answered since your last call " +
            "(and ticketsDeferred, when present: definition requests the developer put off until later). " +
            "returnedFiles, when present, lists submitted files that failed to apply, each with its ticket, path and error: fix them and " +
            "submit them again. Each answer is reported once: " +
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
                     "Also picks up definitions added to the project. Use it when definitions may have changed without you knowing (the developer " +
                     "worked in App Designer). 'conflicts' lists files you changed that the database changed too: your version would undo " +
                     "theirs, so tell the developer. Needs this session's project open in App Designer. " +
                     "Reads the database; writes only the session folder." + ChangedNote)]
        public Task<string> SyncProject(CancellationToken cancellation) =>
            Forward(ConnectorProtocol.SyncProject, null, SyncCall, cancellation);

        [McpServerTool(Name = ConnectorProtocol.GetDefinition),
         Description("Read definitions from the database into .refs/ and return their paths. Definitions outside the project aren't synced " +
                     "up front: fetch the classes, records, SQL... the code uses (and what those use in turn) before relying on them. " +
                     "Each is 'kind:name': app_class:PKG:SUB:Class, function_library:REC.FIELD.Event, record:NAME, field:NAME, sql:NAME, " +
                     "html:NAME, page:NAME, component:NAME.MARKET, message_catalog_entry:SET.NUMBER, app_engine:NAME, role:NAME, " +
                     "permission_list:NAME, service:NAME, service_operation:NAME, message:NAME, menu:NAME, job_definition:NAME, queue:NAME, " +
                     "image:NAME, query:NAME. A definition that's in the project is re-read into its project files instead of .refs/ " +
                     "(a fresh copy, or one added to the project after the sync); files you changed are kept, and 'conflicts' lists any the " +
                     "database changed too. Up to 25 per call. Reads the database; writes only the session folder." + ChangedNote)]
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
                     "html, image, menu, message, app_engine, app_class (app_class names are PKG:SUB:Class and match anywhere), and " +
                     "portal_folder (only when asked for): a portal's folders by object name ('name') and/or label ('description'), " +
                     "each with its label, parent and contentReferenceDirectory, the directory a new content reference file in that " +
                     "folder goes in (portal_registry/PORTAL/...), and tablespace (only when asked for, by 'name' only): the tablespaces " +
                     "a table record's 'tablespace' in record.yaml can name, each with its dbName. Changes nothing." + ChangedNote)]
        public Task<string> FindDefinitions(
            [Description("Name prefix, with % or * as wildcards, e.g. \"ZZ_\" or \"%_STATUS\".")] string? name = null,
            [Description("Text the description contains.")] string? description = null,
            [Description("Kinds to search (default: all of them but portal_folder and tablespace), e.g. [\"field\"], [\"portal_folder\"] or [\"tablespace\"].")] string[]? kinds = null,
            [Description("For portal_folder: the portal (default EMPLOYEE).")] string? portal = null,
            [Description("Most matches per kind (default 100, at most 500). The answer says when a kind had more.")] int? limit = null,
            CancellationToken cancellation = default)
        {
            var args = new JsonObject();
            if (name != null) args["name"] = name;
            if (description != null) args["description"] = description;
            if (kinds != null) args["kinds"] = new JsonArray(kinds.Select(k => (JsonNode?)k).ToArray());
            if (portal != null) args["portal"] = portal;
            if (limit != null) args["limit"] = limit;
            return Forward(ConnectorProtocol.FindDefinitions, args, ShortCall, cancellation);
        }

        [McpServerTool(Name = ConnectorProtocol.GetSignature, ReadOnly = true, Idempotent = true),
         Description("Look up a PeopleCode signature (parameter names and types, optional / repeated / out parameters, return type) " +
                     "instead of guessing it: use it before calling a builtin function, a builtin object's method, an app class method " +
                     "or a function from a record program, whenever you aren't sure of the arguments. Kinds: 'function' (a builtin " +
                     "function, e.g. name \"Split\"; a %name gives a system variable's type), 'builtin_type' (a builtin object type, " +
                     "e.g. name \"Rowset\", \"Record\", \"Field\", \"SQL\", \"Array\", with 'member' the method or property), " +
                     "'app_class' (name the full path PKG:SUB:Class, 'member' the method or property, or the class name for its " +
                     "constructor; your changed files first, then the database; inherited members are included, each with declaredIn; " +
                     "'implements' is reported as extends; a builtin base's members need a second builtin_type call) and 'record_function' (name RECORD.FIELD, " +
                     "'event' FieldFormula by default: the functions that program defines, each with the exact 'Declare Function' line " +
                     "to paste). Leave 'member' out to list a type's or class's methods (one-line signatures) and properties, or a " +
                     "record program's functions: do that when unsure of a name. Names ignore case; a miss returns closeMatches. " +
                     "Long lists give name + one-liner only (and are cut past 200). Builtins work without a database connection; without " +
                     "one, classes and record programs come from your files (changed, project, .refs/). Changes nothing." + ChangedNote)]
        public Task<string> GetSignature(
            [Description("function, builtin_type, app_class or record_function.")] string kind,
            [Description("The function name (\"Split\"), builtin type (\"Rowset\"), class path (\"PKG:SUB:Class\") or record program (\"FUNCLIB_X.FIELD\").")] string name,
            [Description("The method, property or function within it. Omit to list them all.")] string? member = null,
            [Description("For record_function: the record field event the functions are in (default FieldFormula).")] string? @event = null,
            CancellationToken cancellation = default)
        {
            var args = new JsonObject { ["kind"] = kind, ["name"] = name };
            if (member != null) args["member"] = member;
            if (@event != null) args["event"] = @event;
            return Forward(ConnectorProtocol.GetSignature, args, ShortCall, cancellation);
        }

        [McpServerTool(Name = ConnectorProtocol.LayoutPage, Idempotent = true),
         Description("Lay out a classic page file (pages/<PAGE>/page.yaml, yours: new or edited) so you don't work out pixels. " +
                     "Every control without 'at' is placed (controls that have 'at' stay put, and the others avoid them): labels are " +
                     "measured in the page font, bound controls lined up in a column after the widest label of their list, one per row, " +
                     "on App Designer's 4 px grid, push buttons on their own row, group boxes sized to hold what they contain. A missing " +
                     "'size' is filled as Apply would (an edit box's width from the field's length). AppRefiner adds only the at / size " +
                     "keys to your file in place (a normal pending change; comments and order are kept): re-read it before editing further. " +
                     "Rewritten, a file you had submitted isn't submitted any more: the result says so (submitAgain), and you submit it again. " +
                     "Returns what it did, the layout problems left (overlaps, outside the page...) and a text sketch. To move a control, " +
                     "change its at, or delete its at / size and call this again. preview_page shows a picture." + ChangedNote)]
        public Task<string> LayoutPage(
            [Description("The page file, relative to the session folder, e.g. \"pages/ZZ_MY_PG/page.yaml\".")] string file,
            CancellationToken cancellation = default) =>
            Forward(ConnectorProtocol.LayoutPage, new JsonObject { ["file"] = file }, ShortCall, cancellation);

        [McpServerTool(Name = ConnectorProtocol.PreviewPage, ReadOnly = true, Idempotent = true),
         Description("See a classic page file (pages/<PAGE>/page.yaml, your version) as a picture: a PNG at 1:1 App Designer pixels, " +
                     "controls drawn as App Designer shows them (edit boxes with their labels to the left, buttons, check boxes, group " +
                     "boxes and grids with their titles and column headings), controls placed where Apply would put them. Beside it, as " +
                     "text: the layout problems (overlapping controls, controls outside the page size, a label running into another " +
                     "control, a control listed in a group box but placed outside it; those controls are outlined in red) and a text " +
                     "sketch. Use it to judge spacing and alignment before submitting. Changes nothing." + ChangedNote)]
        public async Task<IEnumerable<ContentBlock>> PreviewPage(
            [Description("The page file, relative to the session folder, e.g. \"pages/ZZ_MY_PG/page.yaml\".")] string file,
            CancellationToken cancellation = default)
        {
            var result = await Call(ConnectorProtocol.PreviewPage, new JsonObject { ["file"] = file }, ShortCall, cancellation).ConfigureAwait(false);
            var blocks = new List<ContentBlock>();
            var png = result["png"];
            result.Remove("png");
            if (png is JsonValue value && value.TryGetValue(out string? base64) && base64 != null)
            {
                try
                {
                    blocks.Add(ImageContentBlock.FromBytes(Convert.FromBase64String(base64), "image/png"));
                }
                catch (FormatException)
                {
                    result["pictureNote"] = "AppRefiner's picture couldn't be read; the sketch below shows the layout.";
                }
            }
            blocks.Add(new TextContentBlock { Text = result.ToJsonString(Pretty) });
            return blocks;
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
         Description("Ask the developer to accept changed files. Only files you submit can be applied: submit a file as soon as you're " +
                     "done with it, and know that changing a submitted file takes it back until you submit it again. " +
                     "A field's fields/FIELD.yaml or a record's records/REC/record.yaml (created, " +
                     "edited or deleted) is applied to the database by AppRefiner when the developer clicks Apply; a change it can't apply is " +
                     "refused, with why. Submit a new field with the record that uses it. " +
                     "AppRefiner checks them first: PeopleCode errors (as check_files) " +
                     "or a save in App Designer since your baseline refuse the submission, with what to fix (submitted: false). " +
                     "If you can't fix an error, submit with developerFix explaining what you tried: the files that fail a check are " +
                     "handed to the developer (handedToDeveloper), who fixes them in App Designer, and the call answers at once. " +
                     "To take a handed-off file back, fix it and submit it again without developerFix. " +
                     "A file the developer took over after a failed apply is theirs: submitting it is refused, so don't edit it; you'll get their fix when they save. " +
                     "Otherwise it opens a ticket and shows the change in the developer's review window, then waits up to a minute. " +
                     "The answer per file: accepted (saved in App Designer as you wrote it, or marked done), accepted with changes " +
                     "(saved differently: re-read the file), or declined (with the developer's reason if given). If the developer " +
                     "hasn't answered in time, the ticket is 'waiting for the developer' and the answer arrives in ticketsClosed " +
                     "on a later call. A file that fails to apply comes back once in returnedFiles with the error (outcome 'returned'): " +
                     "fix it and submit it again; if it fails again, the developer fixes it. The developer watches your changes in AppRefiner's review window as you work: submit each " +
                     "piece of code (.pcode, SQL, HTML) as soon as it's ready, files that belong together in one call, rather than " +
                     "everything at the end, and carry on with the next piece. Only submitted files can be applied, and only " +
                     "as they were submitted (the result's 'applies' says so): changing one takes it back until you submit it again. " +
                     "Nothing is saved to the database by this tool: the developer saves in App Designer." + ChangedNote)]
        public Task<string> SubmitChanges(
            [Description("Paths of the changed files to submit, relative to the session folder.")] string[] files,
            [Description("What the change does and why, in a sentence or two, for the developer reviewing it.")] string summary,
            [Description("Only when you can't fix an error in these files: what's wrong and what you tried (at most 1000 characters). " +
                         "The files that fail a check go to the developer to fix in App Designer instead of being refused.")] string? developerFix = null,
            CancellationToken cancellation = default)
        {
            var args = new JsonObject
            {
                ["files"] = new JsonArray(files.Select(f => (JsonNode?)f).ToArray()),
                ["summary"] = summary,
            };
            if (developerFix != null) args["developerFix"] = developerFix;
            return Forward(ConnectorProtocol.SubmitChanges, args, ShortCall, cancellation);
        }

        [McpServerTool(Name = ConnectorProtocol.ReportProgress, Idempotent = true),
         Description("Call this before you start editing a set of files, and again when you move to others: a short note " +
                     "(at most 200 characters) the developer sees in review as 'Agent working: <note>' until you submit them. A new note replaces the old one. " +
                     "Changes no files and saves nothing to the database." + ChangedNote)]
        public Task<string> ReportProgress(
            [Description("Paths of the files you're working on, relative to the session folder.")] string[] files,
            [Description("What you're doing with them, in a few words (at most 200 characters).")] string note,
            CancellationToken cancellation = default) =>
            Forward(ConnectorProtocol.ReportProgress, new JsonObject
            {
                ["files"] = new JsonArray(files.Select(f => (JsonNode?)f).ToArray()),
                ["note"] = note,
            }, ShortCall, cancellation);

        [McpServerTool(Name = ConnectorProtocol.FormatSql, Idempotent = true),
         Description("Lay out .sql files the way the project's SQL is synced (keywords upper case, one clause per line, " +
                     "meta-SQL such as %DateOut and :1 binds understood). AppRefiner rewrites the files in place: you don't " +
                     "write the result yourself, and you re-read a file before editing it further. Run it on SQL you changed " +
                     "before submit_changes, so the developer's diff shows only your change. Rewritten, a file you had submitted " +
                     "isn't submitted any more: the result says so (submitAgain), and you submit it again." + ChangedNote)]
        public Task<string> FormatSql(
            [Description("Paths of .sql files in the session folder.")] string[] files,
            CancellationToken cancellation = default) =>
            Forward(ConnectorProtocol.FormatSql, new JsonObject { ["files"] = new JsonArray(files.Select(f => (JsonNode?)f).ToArray()) },
                ShortCall, cancellation);

        [McpServerTool(Name = ConnectorProtocol.RequestDefinitionWork),
         Description("Ask the developer for App Designer work you can't do in files (fields and records are files: " +
                     "edit them and submit_changes): a new SQL object, adding a definition to the project, a page or component change... Write it as ordered steps a " +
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

        [McpServerTool(Name = ConnectorProtocol.ListTickets, ReadOnly = true, Idempotent = true),
         Description("Your submit_changes and request_definition_work tickets: those still open (waiting, or deferred), and recently closed ones with the outcome " +
                     "for each file (accepted, accepted with changes, declined with a reason, superseded, or returned to you with the error), " +
                     "or the answer to each request. " +
                     "Changes no files; tickets listed here count as reported and won't come again in ticketsClosed (nor their returned files in returnedFiles)." + ChangedNote)]
        public Task<string> ListTickets(CancellationToken cancellation) =>
            Forward(ConnectorProtocol.ListTickets, null, ShortCall, cancellation);

        /// <summary>Sends one call and returns AppRefiner's answer as indented JSON, or throws its refusal as a tool error.</summary>
        public async Task<string> Forward(string tool, JsonObject? args, TimeSpan timeout, CancellationToken cancellation) =>
            (await Call(tool, args, timeout, cancellation).ConfigureAwait(false)).ToJsonString(Pretty);

        /// <summary>Sends one call and returns AppRefiner's answer, or throws its refusal as a tool error.</summary>
        public async Task<JsonObject> Call(string tool, JsonObject? args, TimeSpan timeout, CancellationToken cancellation)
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
            return response.Result ?? new JsonObject();
        }
    }
}
