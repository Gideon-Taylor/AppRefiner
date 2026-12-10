using AppRefiner.Commands.BuiltIn;
using AppRefiner.Database.Models;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.References;
using PeopleCodeParser.SelfHosted.Compilation;
using System.Text.Json.Nodes;

namespace AppRefiner.CodeAssist.Connector
{
    /// <summary>
    /// The read-only tools, against the session's App Designer and database. None of them saves to
    /// the database; sync_project and get_definition write the session folder and move the baseline
    /// of what they wrote (never of the agent's changes), so review keeps showing only the agent's work.
    /// Runs on a pool thread, one call at a time.
    /// </summary>
    public sealed class ConnectorTools : IConnectorBackend
    {
        private const int MaxListed = 200;

        public Task<JsonObject> StatusAsync(CodeAssistSession session, CancellationToken cancellation)
        {
            var appDesigner = session.AppDesigner;
            var dataManager = appDesigner.DataManager;
            bool running = IsRunning(appDesigner.ProcessId);

            JsonObject? openProject = null;
            if (running)
            {
                var state = appDesigner.GetLiveProjectState(out string? failure);
                openProject = state == null || state.Status != LiveProject.LiveProjectStatus.Ok
                    ? new JsonObject { ["readable"] = false, ["why"] = failure ?? state?.Status.ToString() }
                    : new JsonObject
                    {
                        ["readable"] = true,
                        ["name"] = state.Name,
                        ["isThisSession"] = string.Equals(state.Name.Trim(), session.ProjectName.Trim(), StringComparison.OrdinalIgnoreCase),
                    };
            }

            var changes = session.Repository.Changes();
            var result = new JsonObject
            {
                ["project"] = session.ProjectName,
                ["database"] = appDesigner.DBName,
                ["appDesigner"] = new JsonObject
                {
                    ["processId"] = appDesigner.ProcessId,
                    ["running"] = running,
                    ["connected"] = dataManager?.IsConnected == true,
                    ["openProject"] = openProject,
                },
                ["typeChecking"] = dataManager?.IsConnected == true && appDesigner.TypeResolver is { } resolver
                                   && resolver is not NullTypeMetadataResolver
                    ? "full: types resolve from your changed files, then the database"
                    : "syntax and local checks only: AppRefiner has no database connection for this App Designer",
                ["pendingChanges"] = new JsonObject
                {
                    ["count"] = changes.Count,
                    ["files"] = Array(changes.Take(MaxListed).Select(c => new JsonObject { ["path"] = c.Path, ["change"] = c.Change.ToString() })),
                },
                ["notes"] = Array(new[]
                {
                    "Paths are relative to this session's folder. .refs/ holds definitions the project's code uses (read-only for you).",
                    "Nothing you write is saved to the database by these tools: the developer reviews your changes in AppRefiner.",
                }),
            };
            return Task.FromResult(result);
        }

        public async Task<JsonObject> SyncProjectAsync(CodeAssistSession session, CancellationToken cancellation)
        {
            var target = SyncTarget.Resolve(session.AppDesigner, out string? problem)
                         ?? throw new ConnectorRefusal(problem ?? "No sync folder is set in AppRefiner.");
            if (!SameFolder(target.Root, session.Root))
                throw new ConnectorRefusal($"App Designer has a different project open now ({target.State.Name}). " +
                                           $"The developer opens {session.ProjectName} in App Designer to sync it.");

            await session.ResyncLock.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                var report = RunProjectSync(session, target, "sync_project", cancellation);
                return new JsonObject
                {
                    ["mode"] = report.Mode,
                    ["definitionsRead"] = report.DefinitionsSynced,
                    ["definitionsUnchanged"] = report.DefinitionsUnchanged,
                    ["changed"] = FileList(report, SyncFileAction.Created, SyncFileAction.Updated, SyncFileAction.RemovedStale,
                        SyncFileAction.MovedToReferences),
                    ["keptYourChanges"] = FileList(report, SyncFileAction.KeptLocalChanges, SyncFileAction.KeptLocalDelete,
                        SyncFileAction.KeptStaleLocalChanges, SyncFileAction.KeptUnownedFile),
                    ["errors"] = Array(report.Errors.Take(MaxListed)),
                    ["warnings"] = Array(report.Warnings.Take(MaxListed)),
                    ["notSynced"] = report.Unsupported.Count + report.Missing.Count,
                    ["report"] = SyncPaths.LastSyncReportFile,
                    ["cancelled"] = report.Cancelled,
                };
            }
            finally
            {
                session.ResyncLock.Release();
            }
        }

        /// <summary>
        /// Incremental project sync into the session folder (not .refs/): what it wrote becomes baseline,
        /// the agent's changes stay pending. The caller holds the resync lock.
        /// </summary>
        internal static SyncReport RunProjectSync(CodeAssistSession session, SyncTarget target, string why, CancellationToken cancellation)
        {
            var repository = session.Repository;
            var pendingBefore = repository.Changes().Select(c => c.Path).ToList();
            var report = new ProjectSyncEngine().Sync(target.State, target.DataManager, target.Context, null, cancellation);
            repository.CommitAllExcept(pendingBefore, $"Synced for the agent ({why}) ({DateTime.Now:yyyy-MM-dd HH:mm})");
            session.RefreshWindow();
            Debug.Log($"Connector: {why} for {session.ProjectName}: {report.Mode}, {report.DefinitionsSynced} read");
            return report;
        }

        /// <summary>The project open in App Designer is this session's: a sync target for it, else null and why not.</summary>
        internal static SyncTarget? SessionSyncTarget(CodeAssistSession session, out string? problem)
        {
            var target = SyncTarget.Resolve(session.AppDesigner, out problem);
            if (target == null) return null;
            if (SameFolder(target.Root, session.Root)) return target;
            problem = $"App Designer has a different project open ({target.State.Name}), not {session.ProjectName}.";
            return null;
        }

        public async Task<JsonObject> GetDefinitionAsync(CodeAssistSession session, IReadOnlyList<string> definitions, CancellationToken cancellation)
        {
            if (definitions.Count == 0) throw new ConnectorRefusal("'definitions' is empty.", ConnectorProtocol.ErrorInvalid);
            if (definitions.Count > ConnectorProtocol.MaxDefinitionsPerCall)
                throw new ConnectorRefusal($"At most {ConnectorProtocol.MaxDefinitionsPerCall} definitions per call.", ConnectorProtocol.ErrorInvalid);

            var references = definitions.Select(ParseReference).ToList();
            var dataManager = session.AppDesigner.DataManager;
            if (dataManager?.IsConnected != true)
                throw new ConnectorRefusal("AppRefiner has no database connection for this App Designer; the developer connects it first.");

            var state = session.AppDesigner.GetLiveProjectState(out _);
            if (state != null && state.Status != LiveProject.LiveProjectStatus.Ok) state = null;

            await session.ResyncLock.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                var loader = new ReferenceLoader(dataManager, SyncFilter.FromSettings());
                var fetched = loader.FetchDefinitions(session.Root, references, state);
                var written = fetched.SelectMany(f => f.Files).ToList();
                if (written.Count > 0)
                    session.Repository.CommitPaths(written, $"Fetched for the agent (get_definition): " +
                        $"{string.Join(", ", fetched.Where(f => f.Files.Count > 0).Select(f => f.Reference.Label))} ({DateTime.Now:yyyy-MM-dd HH:mm})");

                return new JsonObject
                {
                    ["definitions"] = Array(fetched.Select(f => new JsonObject
                    {
                        ["kind"] = ReferenceLoader.KindKey(f.Reference.Kind),
                        ["name"] = f.Reference.Name,
                        ["status"] = f.Status switch
                        {
                            ReferenceStatus.Loaded => "fetched",
                            ReferenceStatus.InProject => "in the project: read its files in the session folder",
                            ReferenceStatus.NotFound => "not found in the database",
                            ReferenceStatus.Filtered => "skipped by AppRefiner's sync filter",
                            ReferenceStatus.NotSupported => "can't be synced yet",
                            _ => "failed",
                        },
                        ["files"] = Array(f.Files),
                        ["note"] = f.Note,
                    })),
                };
            }
            finally
            {
                session.ResyncLock.Release();
            }
        }

        public Task<JsonObject> CheckFilesAsync(CodeAssistSession session, IReadOnlyList<string>? files, CancellationToken cancellation)
        {
            CheckResult check;
            try
            {
                check = CodeChecker.Check(session, files);
            }
            catch (ArgumentException ex)
            {
                throw new ConnectorRefusal(ex.Message, ConnectorProtocol.ErrorInvalid);
            }

            var result = CheckJson(check);
            if (files == null && check.Files.Count == 0)
                result["note"] = "No PeopleCode file differs from the baseline: nothing to check.";
            return Task.FromResult(result);
        }

        /// <summary>How long submit_changes waits for the developer before answering "waiting".</summary>
        public static readonly TimeSpan SubmitWait = TimeSpan.FromSeconds(60);

        public const int MaxSummaryLength = 2000;

        /// <summary>
        /// Asks the developer to accept changed files: checks them (PeopleCode errors refuse the
        /// submission), checks nobody saved them in App Designer since the baseline, opens a ticket and
        /// brings review forward, then waits a while for the answer. Nothing is saved to the database here.
        /// </summary>
        public async Task<JsonObject> SubmitChangesAsync(CodeAssistSession session, IReadOnlyList<string> files, string summary,
            CancellationToken cancellation)
        {
            if (files.Count == 0) throw new ConnectorRefusal("'files' is empty.", ConnectorProtocol.ErrorInvalid);
            summary = summary.Trim();
            if (summary.Length == 0)
                throw new ConnectorRefusal("'summary' is required: a sentence or two the developer reads, saying what the change does and why.",
                    ConnectorProtocol.ErrorInvalid);
            if (summary.Length > MaxSummaryLength)
                throw new ConnectorRefusal($"'summary' is too long ({summary.Length} characters, at most {MaxSummaryLength}).", ConnectorProtocol.ErrorInvalid);

            var paths = new List<string>();
            foreach (string file in files)
            {
                try { paths.Add(SessionPaths.Relative(session.Root, file)); }
                catch (ArgumentException ex) { throw new ConnectorRefusal(ex.Message, ConnectorProtocol.ErrorInvalid); }
            }
            paths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var changes = session.Repository.Changes();
            var changed = paths.Select(p => changes.FirstOrDefault(c => string.Equals(c.Path, p, StringComparison.OrdinalIgnoreCase))
                                             ?? throw new ConnectorRefusal($"{p} doesn't differ from the baseline: there's nothing to submit.",
                                                 ConnectorProtocol.ErrorInvalid)).ToList();
            var items = ReviewPlanner.Plan(session, changed);
            if (items.FirstOrDefault(i => i.IsReference) is { } reference)
                throw new ConnectorRefusal($"{reference.Path} is in .refs/, which is read-only context and never applied.", ConnectorProtocol.ErrorInvalid);

            // The same check check_files runs: an error refuses the submission.
            var peopleCode = items.Where(i => i.Program != null && i.File.Change != FileChange.Deleted).Select(i => i.Path).ToList();
            if (peopleCode.Count > 0)
            {
                var check = CodeChecker.Check(session, peopleCode);
                if (!check.Passes)
                {
                    var refused = CheckJson(check);
                    refused["submitted"] = false;
                    refused["why"] = "check_files finds errors in these files. Fix them (warnings are fine), then submit again.";
                    return refused;
                }
            }

            // Saved in App Designer since the baseline? Then the agent's change was made on an old version.
            var conflicts = new JsonArray();
            string? conflictNote = null;
            var dataManager = session.AppDesigner.DataManager;
            if (dataManager?.IsConnected == true)
            {
                await session.ResyncLock.WaitAsync(cancellation).ConfigureAwait(false);
                try
                {
                    foreach (var item in items)
                    {
                        var (known, database) = ReviewResolver.DatabaseFile(session, item, dataManager);
                        if (!known) continue;
                        byte[]? baseline = session.Repository.BaselineContent(item.Path);
                        bool same = baseline == null ? database == null : database != null && database.AsSpan().SequenceEqual(baseline);
                        if (same) continue;
                        conflicts.Add(Rebase(session, item.Path, database));
                    }
                }
                finally
                {
                    session.ResyncLock.Release();
                }
            }
            else conflictNote = "AppRefiner has no database connection, so it couldn't check for saves since your baseline.";
            if (conflicts.Count > 0)
            {
                session.RefreshWindow();
                return new JsonObject
                {
                    ["submitted"] = false,
                    ["why"] = "These files were saved in App Designer since your baseline, so your change is on an old version. " +
                              "Your files are as you left them; the baseline now has the database's version, copied to the path given. " +
                              "Merge it into your file (keep their change and yours), then submit again.",
                    ["conflicts"] = conflicts,
                };
            }

            var ticket = session.Tickets.Create(summary, paths);
            Debug.Log($"Connector: ticket {ticket.Id} for {session.ProjectName}: {string.Join(", ", paths)}");
            session.ShowSubmission(ticket);
            var answered = await session.Tickets.WaitAsync(ticket.Id, SubmitWait, cancellation).ConfigureAwait(false);
            if (!answered.IsOpen) session.Tickets.MarkReported(answered.Id);

            var result = TicketJson(answered);
            result["submitted"] = true;
            result["files"] = Array(answered.Files.Select(f =>
            {
                var json = TicketFileJson(f);
                var item = items.First(i => string.Equals(i.Path, f.Path, StringComparison.OrdinalIgnoreCase));
                json["review"] = item.Target != null ? $"{item.ReadinessText}{(item.Reason != null ? ": " + item.Reason : "")}"
                    : item.Category == ReviewCategory.Definition ? "made by hand in App Designer, then marked done" : "kept as you wrote it when marked done";
                return json;
            }));
            result["note"] = answered.IsOpen
                ? $"The developer hasn't answered within {SubmitWait.TotalSeconds:F0} seconds. Carry on with other work; the answer comes " +
                  "in ticketsClosed on a later call (or ask list_tickets). Don't change these files meanwhile: submit again if you must."
                : null;
            if (conflictNote != null) result["checkNote"] = conflictNote;
            return result;
        }

        public const int MaxTitleLength = 200;
        public const int MaxSteps = 30;
        public const int MaxStepLength = 1000;

        /// <summary>
        /// Asks the developer for App Designer work the agent can't do (new fields, record changes...):
        /// shows the steps in AppRefiner and waits a while for Done (checked against the database and
        /// re-synced), Later or Decline.
        /// </summary>
        public async Task<JsonObject> RequestDefinitionWorkAsync(CodeAssistSession session, string title, string reason,
            IReadOnlyList<string> steps, IReadOnlyList<string>? files, IReadOnlyList<string>? verify, bool canDefer,
            CancellationToken cancellation)
        {
            title = title.Trim();
            reason = reason.Trim();
            if (title.Length == 0 || title.Length > MaxTitleLength)
                throw new ConnectorRefusal($"'title' is required, at most {MaxTitleLength} characters.", ConnectorProtocol.ErrorInvalid);
            if (reason.Length == 0 || reason.Length > MaxSummaryLength)
                throw new ConnectorRefusal($"'reason' is required (why the code needs this), at most {MaxSummaryLength} characters.",
                    ConnectorProtocol.ErrorInvalid);
            if (steps.Count == 0 || steps.Count > MaxSteps)
                throw new ConnectorRefusal($"'steps' needs 1 to {MaxSteps} steps.", ConnectorProtocol.ErrorInvalid);
            if (steps.FirstOrDefault(s => s.Length > MaxStepLength) is { } longStep)
                throw new ConnectorRefusal($"A step is too long ({longStep.Length} characters, at most {MaxStepLength}): split it.",
                    ConnectorProtocol.ErrorInvalid);

            var dependent = new List<string>();
            foreach (string file in files ?? System.Array.Empty<string>())
            {
                try { dependent.Add(SessionPaths.Relative(session.Root, file)); }
                catch (ArgumentException ex) { throw new ConnectorRefusal(ex.Message, ConnectorProtocol.ErrorInvalid); }
            }
            var checks = (verify ?? System.Array.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (checks.Count > ConnectorProtocol.MaxDefinitionsPerCall)
                throw new ConnectorRefusal($"At most {ConnectorProtocol.MaxDefinitionsPerCall} definitions in 'verify'.", ConnectorProtocol.ErrorInvalid);
            foreach (string check in checks) ParseReference(check);

            var ticket = session.Tickets.CreateRequest(title, new DefinitionRequest
            {
                Reason = reason,
                Steps = steps.ToList(),
                DependentFiles = dependent.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Verify = checks,
                CanDefer = canDefer,
            });
            Debug.Log($"Connector: definition request {ticket.Id} for {session.ProjectName}: {title}");
            session.ShowRequest(ticket);
            var answered = await session.Tickets.WaitAsync(ticket.Id, SubmitWait, cancellation).ConfigureAwait(false);
            if (answered.IsAnswered) session.Tickets.MarkAnswerReported(answered.Id);

            var result = TicketJson(answered);
            result["note"] = answered.Request!.Answer switch
            {
                null => $"The developer hasn't answered within {SubmitWait.TotalSeconds:F0} seconds. Carry on with work that doesn't " +
                        "need this; the answer comes in ticketsClosed (or ticketsDeferred) on a later call, or ask list_tickets.",
                RequestAnswer.Done => answered.Request.Synced.Count > 0 ? "Read the re-synced files before relying on the new definitions." : null,
                RequestAnswer.Deferred => "The developer will do this later: the request stays open and its answer comes in ticketsClosed. " +
                                          "Don't submit code that needs it until then.",
                _ => "Declined: find another way, or ask the developer.",
            };
            return result;
        }

        /// <summary>What find_definitions searches: its kind key (as get_definition takes it) and the open-target types behind it.</summary>
        private static readonly (string Kind, OpenTargetType[] Types)[] FindKinds =
        {
            ("field", new[] { OpenTargetType.Field }),
            ("record", new[] { OpenTargetType.Record }),
            ("page", new[] { OpenTargetType.Page, OpenTargetType.PageFluid }),
            ("component", new[] { OpenTargetType.Component }),
            ("sql", new[] { OpenTargetType.SQL }),
            ("html", new[] { OpenTargetType.HTML }),
            ("image", new[] { OpenTargetType.Image }),
            ("menu", new[] { OpenTargetType.Menu }),
            ("message", new[] { OpenTargetType.Message }),
            ("app_engine", new[] { OpenTargetType.AppEngineProgram }),
            ("app_class", new[] { OpenTargetType.ApplicationClass }),
        };

        public const int DefaultFindPerKind = 100;

        /// <summary>
        /// Searches the database for definitions by name (a prefix: "ZZ_" finds ZZ_..., % or * as wildcards,
        /// _ literal) and/or description (contains), through the open-definition search. Each match is a
        /// 'kind:name' get_definition takes. Changes nothing.
        /// </summary>
        public Task<JsonObject> FindDefinitionsAsync(CodeAssistSession session, IReadOnlyList<string>? kinds, string? name, string? description,
            int? limit, CancellationToken cancellation)
        {
            name = name?.Trim() ?? string.Empty;
            description = description?.Trim() ?? string.Empty;
            if (name.Length == 0 && description.Length == 0)
                throw new ConnectorRefusal("Give 'name' (a prefix, e.g. \"ZZ_\"), 'description' (text it contains), or both.", ConnectorProtocol.ErrorInvalid);
            if (name.Trim('%', '*').Length == 0 && description.Length == 0)
                throw new ConnectorRefusal("'name' needs at least one character besides wildcards.", ConnectorProtocol.ErrorInvalid);
            int perKind = limit ?? DefaultFindPerKind;
            if (perKind < 1 || perKind > ConnectorProtocol.MaxFindPerKind)
                throw new ConnectorRefusal($"'limit' is 1 to {ConnectorProtocol.MaxFindPerKind} per kind.", ConnectorProtocol.ErrorInvalid);

            var selected = new List<(string Kind, OpenTargetType[] Types)>();
            foreach (string kind in kinds ?? FindKinds.Select(k => k.Kind).ToList())
            {
                var match = FindKinds.FirstOrDefault(k => string.Equals(k.Kind, kind.Trim(), StringComparison.OrdinalIgnoreCase));
                if (match.Kind == null)
                    throw new ConnectorRefusal($"find_definitions can't search '{kind}'. Kinds: {string.Join(", ", FindKinds.Select(k => k.Kind))}.",
                        ConnectorProtocol.ErrorInvalid);
                if (!selected.Contains(match)) selected.Add(match);
            }

            var dataManager = session.AppDesigner.DataManager;
            if (dataManager?.IsConnected != true)
                throw new ConnectorRefusal("AppRefiner has no database connection. Ask the developer to connect.");

            string pattern = name.Replace('*', '%');
            var groups = new JsonArray();
            int total = 0;
            bool anyTruncated = false;
            foreach (var (kind, types) in selected)
            {
                cancellation.ThrowIfCancellationRequested();
                // One more than asked for, to tell whether there were more.
                var options = new OpenTargetSearchOptions(types, perKind + 1, sortByDate: false, pattern, description);
                var found = dataManager.GetOpenTargets(options)
                    .Where(t => t.Name.Trim().Length > 0)
                    .GroupBy(t => t.Name.Trim(), StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                    .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (found.Count == 0) continue;
                bool truncated = found.Count > perKind;
                anyTruncated |= truncated;
                var shown = found.Take(perKind).ToList();
                total += shown.Count;
                groups.Add(new JsonObject
                {
                    ["kind"] = kind,
                    ["count"] = shown.Count,
                    ["truncated"] = truncated ? true : null,
                    ["matches"] = Array(shown.Select(t => (JsonNode?)new JsonObject
                    {
                        ["definition"] = kind + ":" + t.Name.Trim(),
                        ["description"] = string.IsNullOrWhiteSpace(t.Description) ? null : t.Description.Trim(),
                    })),
                });
            }

            var result = new JsonObject
            {
                ["searched"] = Array(selected.Select(k => k.Kind)),
                ["total"] = total,
                ["results"] = groups,
            };
            if (anyTruncated)
                result["note"] = $"Some kinds have more matches than shown ({perKind} each): narrow 'name', or raise 'limit' (at most {ConnectorProtocol.MaxFindPerKind}).";
            else if (total == 0)
                result["note"] = "Nothing matched. 'name' is a prefix (use % or * for anything before or between, e.g. \"%STATUS\"); 'description' is text it contains.";
            return Task.FromResult(result);
        }

        /// <summary>
        /// Queues a field create or change for the developer: a definition request whose Apply has AppRefiner
        /// make it through %Metadata in App Designer (<see cref="FieldChanges.ApplyAsync"/>), then re-sync the
        /// field. Checked now against the database; answers at once with the ticket, without waiting.
        /// </summary>
        public Task<JsonObject> RequestFieldChangeAsync(CodeAssistSession session, FieldChange change, string reason,
            IReadOnlyList<string>? files, CancellationToken cancellation)
        {
            reason = reason.Trim();
            if (reason.Length == 0 || reason.Length > MaxSummaryLength)
                throw new ConnectorRefusal($"'reason' is required (why the code needs this), at most {MaxSummaryLength} characters.",
                    ConnectorProtocol.ErrorInvalid);
            var dataManager = session.AppDesigner.DataManager;
            if (dataManager?.IsConnected != true)
                throw new ConnectorRefusal("AppRefiner has no database connection, so it can't check the field. Ask the developer to connect.");

            string field = (change.Field ?? string.Empty).Trim().ToUpperInvariant();
            var open = session.Tickets.OpenRequests()
                .Where(t => t.Request?.FieldChange is { } f && string.Equals(f.Field, field, StringComparison.OrdinalIgnoreCase)).ToList();
            FieldChanges.CurrentField? current;
            try
            {
                current = field.Length == 0 ? null : FieldChanges.ReadCurrent(dataManager, field);
                // An update may follow a create still waiting to be applied.
                int? pendingType = open.Select(t => t.Request!.FieldChange!)
                    .Where(f => f.Action == FieldChange.Create && f.AppliedUtc == null && f.Type != null)
                    .Select(f => (int?)FieldChanges.Types[f.Type!]).FirstOrDefault();
                string action = (change.Action ?? string.Empty).Trim().ToLowerInvariant();
                if (action == FieldChange.Create && pendingType != null)
                    throw new ArgumentException($"An open request already creates {field}: change that one with action \"update\" once it's applied, or wait for its answer.");
                if (action == FieldChange.Delete && pendingType != null)
                    throw new ArgumentException($"{field} only exists as an open create request (ticket {open.First(t => t.Request!.FieldChange!.Action == FieldChange.Create).Id}): ask the developer to decline that instead.");
                if (open.FirstOrDefault(t => t.Request!.FieldChange is { Action: FieldChange.Delete, AppliedUtc: null }) is { } deleting)
                    throw new ArgumentException($"Ticket {deleting.Id} already asks to delete {field}; wait for its answer.");
                FieldChanges.Validate(change, current, pendingType);
                if (change.Action == FieldChange.Delete)
                {
                    var records = FieldChanges.RecordsUsing(dataManager, change.Field, 20);
                    if (records.Count > 0)
                        throw new ArgumentException($"{change.Field} is on {(records.Count >= 20 ? "20 or more" : records.Count.ToString())} record(s) " +
                            $"({string.Join(", ", records.Take(10))}{(records.Count > 10 ? ", ..." : "")}). A field can only be deleted once no record uses it: " +
                            "ask for it to be removed from those records first (request_definition_work).");
                }
            }
            catch (ArgumentException ex)
            {
                throw new ConnectorRefusal(ex.Message, ConnectorProtocol.ErrorInvalid);
            }

            var dependent = new List<string>();
            foreach (string file in files ?? System.Array.Empty<string>())
            {
                try { dependent.Add(SessionPaths.Relative(session.Root, file)); }
                catch (ArgumentException ex) { throw new ConnectorRefusal(ex.Message, ConnectorProtocol.ErrorInvalid); }
            }

            var ticket = session.Tickets.CreateRequest(FieldChanges.Title(change), new DefinitionRequest
            {
                Reason = reason,
                Steps = FieldChanges.Describe(change),
                DependentFiles = dependent.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                // A delete is checked by its own completion (the field must be gone), not by Done's verify.
                Verify = change.Action == FieldChange.Delete ? new List<string>() : new List<string> { "field:" + change.Field },
                CanDefer = true,
                FieldChange = change,
            });
            Debug.Log($"Connector: field change {ticket.Id} for {session.ProjectName}: {ticket.Summary}");
            session.ShowRequest(ticket);

            var result = TicketJson(ticket);
            result["note"] = $"Queued as ticket {ticket.Id}. The developer reviews it and clicks Apply (AppRefiner then makes the change in the " +
                             (change.Action == FieldChange.Delete
                                 ? $"database and removes the field's synced files) or declines it."
                                 : $"database and re-syncs field:{change.Field}) or declines it.") +
                             $" The answer comes in ticketsClosed on a later call, or ask " +
                             "list_tickets. Don't submit code that needs this until the ticket is done.";
            return Task.FromResult(result);
        }

        /// <summary>
        /// Lays out .sql files in the session folder the way sync writes SQL (AppRefiner's Format SQL),
        /// rewriting them in place, so the agent's SQL and the synced SQL diff cleanly.
        /// </summary>
        public Task<JsonObject> FormatSqlAsync(CodeAssistSession session, IReadOnlyList<string> files, CancellationToken cancellation)
        {
            if (files.Count == 0) throw new ConnectorRefusal("'files' is empty.", ConnectorProtocol.ErrorInvalid);
            var results = new JsonArray();
            foreach (string file in files)
            {
                string path;
                try { path = SessionPaths.Relative(session.Root, file); }
                catch (ArgumentException ex) { throw new ConnectorRefusal(ex.Message, ConnectorProtocol.ErrorInvalid); }
                if (!path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
                    throw new ConnectorRefusal($"{path} isn't a .sql file.", ConnectorProtocol.ErrorInvalid);
                if (path.StartsWith(SyncPaths.ReferencesDir + "/", StringComparison.OrdinalIgnoreCase))
                    throw new ConnectorRefusal($"{path} is in .refs/, which is read-only context.", ConnectorProtocol.ErrorInvalid);

                string full = SyncPaths.Absolute(session.Root, path);
                if (!File.Exists(full))
                {
                    results.Add(new JsonObject { ["path"] = path, ["result"] = "not found" });
                    continue;
                }
                string text = ReviewPlanner.Decode(File.ReadAllBytes(full));
                string formatted;
                try
                {
                    formatted = Shared.SQL.SqlTextFormatter.Format(text);
                }
                catch (Exception ex)
                {
                    results.Add(new JsonObject { ["path"] = path, ["result"] = $"not formatted: the formatter couldn't read it ({ex.Message})" });
                    continue;
                }
                byte[] bytes = new System.Text.UTF8Encoding(false).GetBytes(SyncPaths.NormalizeLineEndings(formatted));
                bool changed = !File.ReadAllBytes(full).AsSpan().SequenceEqual(bytes);
                if (changed) File.WriteAllBytes(full, bytes);
                results.Add(new JsonObject { ["path"] = path, ["result"] = changed ? "formatted" : "already formatted" });
            }
            return Task.FromResult(new JsonObject
            {
                ["files"] = results,
                ["note"] = "Formatted files were rewritten in place: read them again before editing further.",
            });
        }

        public Task<JsonObject> ListTicketsAsync(CodeAssistSession session, CancellationToken cancellation)
        {
            var (open, closed) = session.Tickets.List();
            foreach (var ticket in closed.Where(t => !t.Reported)) session.Tickets.MarkReported(ticket.Id);
            return Task.FromResult(new JsonObject
            {
                ["open"] = Array(open.Select(TicketJson)),
                ["recentlyClosed"] = Array(closed.Select(TicketJson)),
            });
        }

        /// <summary>
        /// Moves the file's baseline to the database's version and puts the agent's file back, so review
        /// shows the agent's change against what's saved now; copies the database's version where the agent
        /// can read it (it has no git). Under the resync lock.
        /// </summary>
        private static JsonObject Rebase(CodeAssistSession session, string path, byte[]? database)
        {
            string full = SyncPaths.Absolute(session.Root, path);
            byte[]? agent = File.Exists(full) ? File.ReadAllBytes(full) : null;
            if (database == null) { if (File.Exists(full)) File.Delete(full); }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, database);
            }
            session.Repository.CommitPaths(new[] { path }, $"Saved in App Designer since the baseline (found on submit): {path} ({DateTime.Now:yyyy-MM-dd HH:mm})");
            if (agent == null) { if (File.Exists(full)) File.Delete(full); }
            else File.WriteAllBytes(full, agent);

            string? copy = null;
            if (database != null)
            {
                copy = SyncPaths.MetaDir + "/conflicts/" + path;
                string copyFull = SyncPaths.Absolute(session.Root, copy);
                Directory.CreateDirectory(Path.GetDirectoryName(copyFull)!);
                File.WriteAllBytes(copyFull, database);
            }
            Debug.Log($"Connector: {path} was saved since the baseline; baseline moved, database version at {copy ?? "(deleted)"}");
            return new JsonObject
            {
                ["path"] = path,
                ["databaseVersion"] = copy,
                ["why"] = database == null ? "deleted from the database since your baseline" : "saved in App Designer since your baseline",
            };
        }

        /// <summary>A ticket for the agent: what it submitted and what happened to each file.</summary>
        public static JsonObject TicketJson(Ticket ticket)
        {
            var json = new JsonObject
            {
                ["ticket"] = ticket.Id,
                ["kind"] = ticket.Request == null ? "changes" : ticket.Request.FieldChange != null ? "field change" : "definition work",
                ["summary"] = ticket.Summary,
                ["state"] = !ticket.IsOpen ? "closed"
                    : ticket.Request?.Answer == RequestAnswer.Deferred ? "deferred by the developer" : "waiting for the developer",
                ["submitted"] = ticket.SubmittedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                ["closed"] = ticket.ClosedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            };
            if (ticket.Request is { } request)
            {
                json["answer"] = request.Answer switch
                {
                    RequestAnswer.Done => "done",
                    RequestAnswer.Deferred => "later",
                    RequestAnswer.Declined => "declined",
                    _ => "waiting",
                };
                json["detail"] = request.Detail;
                json["resynced"] = request.Synced.Count > 0 ? Array(request.Synced.Take(MaxListed)) : null;
                if (request.FieldChange is { } field)
                {
                    json["change"] = Array(request.Steps);
                    if (field.AppliedUtc != null) json["applied"] = field.AppliedUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                    if (field.ApplyLog != null) json["applyLog"] = field.ApplyLog;
                }
            }
            else json["files"] = Array(ticket.Files.Select(TicketFileJson));
            return json;
        }

        private static JsonObject TicketFileJson(TicketFile file) => new()
        {
            ["path"] = file.Path,
            ["outcome"] = file.Outcome switch
            {
                TicketOutcome.Accepted => "accepted",
                TicketOutcome.AcceptedWithChanges => "accepted with changes",
                TicketOutcome.Declined => "declined",
                TicketOutcome.Superseded => "superseded",
                _ => "waiting",
            },
            ["detail"] = file.Detail,
        };

        /// <summary>A check's result as check_files (and a submit_changes that failed it) return it.</summary>
        private static JsonObject CheckJson(CheckResult check)
        {
            var result = new JsonObject
            {
                ["passes"] = check.Passes,
                ["typeChecked"] = check.TypeChecked,
                ["files"] = Array(check.Files.Select(f => new JsonObject
                {
                    ["path"] = f.Path,
                    ["program"] = f.Program?.Display,
                    ["passes"] = f.Passes,
                    ["errors"] = f.Errors,
                    ["warnings"] = f.Warnings,
                    ["skipped"] = f.Skipped,
                    ["diagnostics"] = Array(f.Diagnostics.Take(MaxListed).Select(d => new JsonObject
                    {
                        ["severity"] = d.Severity == DiagnosticSeverity.Error ? "error" : "warning",
                        ["code"] = d.Code.ToString(),
                        ["line"] = d.Span.Start.Line + 1,
                        ["column"] = d.Span.Start.Column + 1,
                        ["message"] = d.Message,
                        ["secondary"] = d.IsSecondary ? true : null,
                    })),
                })),
                ["rule"] = "Errors (fails App Designer's compile, or compiles but is clearly wrong) reject a change; warnings never do.",
            };
            if (!check.TypeChecked)
                result["note"] = "No database connection: only syntax and checks that need no types were run.";
            return result;
        }

        /// <summary>"kind:name", e.g. "record:PSOPRDEFN", "app_class:PKG:SUB:Class", "function_library:REC.FIELD.FieldFormula".</summary>
        internal static DefinitionReference ParseReference(string text)
        {
            int colon = text.IndexOf(':');
            var kind = colon > 0 ? ReferenceLoader.KindFromKey(text[..colon]) : null;
            string name = colon > 0 ? text[(colon + 1)..].Trim() : string.Empty;
            if (kind == null || name.Length == 0)
                throw new ConnectorRefusal($"'{text}' isn't kind:name. Kinds: " +
                    string.Join(", ", Enum.GetValues<ReferenceKind>().Select(ReferenceLoader.KindKey)) + ".", ConnectorProtocol.ErrorInvalid);
            return new DefinitionReference(kind.Value, name);
        }

        private static JsonArray FileList(SyncReport report, params SyncFileAction[] actions) =>
            Array(report.Files.Where(f => actions.Contains(f.Action)).Take(MaxListed)
                .Select(f => new JsonObject { ["path"] = f.Path, ["action"] = f.Action.ToString(), ["detail"] = f.Detail }));

        private static JsonArray Array(IEnumerable<JsonNode?> nodes) => new(nodes.ToArray());

        private static JsonArray Array(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

        private static bool SameFolder(string a, string b) =>
            string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

        private static bool IsRunning(uint processId)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById((int)processId);
                return !process.HasExited;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
