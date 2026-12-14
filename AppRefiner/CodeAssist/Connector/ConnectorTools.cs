using AppRefiner.CodeAssist.Managed;
using AppRefiner.Commands.BuiltIn;
using AppRefiner.Database.Models;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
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
                    ["conflicts"] = Array(report.Files
                        .Where(f => f.Action == SyncFileAction.KeptLocalChanges && f.Detail == ProjectSyncEngine.ConflictDetail)
                        .Select(f => f.Path).Take(MaxListed)),
                    ["conflictNote"] = "conflicts: changed by you and in the database since the sync. Your version is kept and the database's " +
                                       "isn't merged in, so your change would undo theirs: tell the developer.",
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

                // In the project: re-read into the session folder itself (your changes kept), not .refs/.
                var refreshed = new Dictionary<ReferenceLoader.FetchedDefinition, RefreshedDefinition>();
                foreach (var f in fetched.Where(f => f.Status == ReferenceStatus.InProject))
                {
                    try
                    {
                        refreshed[f] = ProjectRefresh.Refresh(session, f.Reference, state, dataManager);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogException(ex, $"Connector: re-reading {f.Reference.Label} failed");
                        refreshed[f] = new RefreshedDefinition { Note = $"re-reading it failed: {ex.Message}" };
                    }
                }
                if (refreshed.Count > 0) session.RefreshWindow();

                return new JsonObject
                {
                    ["definitions"] = Array(fetched.Select(f =>
                    {
                        var entry = new JsonObject
                        {
                            ["kind"] = ReferenceLoader.KindKey(f.Reference.Kind),
                            ["name"] = f.Reference.Name,
                        };
                        if (refreshed.TryGetValue(f, out var r))
                        {
                            entry["status"] = r.Files.Count + r.KeptYourChanges.Count + r.Conflicts.Count == 0
                                ? "in the project: not re-read"
                                : "in the project: re-read into the session folder (not .refs/)";
                            entry["files"] = Array(r.Files);
                            if (r.KeptYourChanges.Count > 0) entry["keptYourChanges"] = Array(r.KeptYourChanges);
                            if (r.Conflicts.Count > 0)
                            {
                                entry["conflicts"] = Array(r.Conflicts);
                                entry["conflictNote"] = "Changed by you and in the database since the sync: your version is kept, the " +
                                                        "database's isn't merged in. Your change would undo theirs: tell the developer.";
                            }
                            entry["note"] = r.Note;
                            return entry;
                        }
                        entry["status"] = f.Status switch
                        {
                            ReferenceStatus.Loaded => "fetched",
                            ReferenceStatus.NotFound => "not found in the database",
                            ReferenceStatus.Filtered => "skipped by AppRefiner's sync filter",
                            ReferenceStatus.NotSupported => "can't be synced yet",
                            _ => "failed",
                        };
                        entry["files"] = Array(f.Files);
                        entry["note"] = f.Note;
                        return entry;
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
        internal static TimeSpan SubmitWait { get; set; } = TimeSpan.FromSeconds(60);

        public const int MaxSummaryLength = 2000;
        public const int MaxDeveloperFixLength = 1000;
        public const int MaxProgressNoteLength = 200;

        private const string DeveloperFixHint = " If you can't tell how to fix it, submit it again with developerFix explaining what you tried: " +
                                                "the developer fixes it in App Designer.";

        /// <summary>
        /// Asks the developer to accept changed files: checks them (PeopleCode errors refuse the
        /// submission), checks nobody saved them in App Designer since the baseline, opens a ticket with each
        /// file's hash (review applies only that content) and brings review forward, then waits a while for the
        /// answer. A file the developer is fixing refuses the call. With <paramref name="developerFix"/> (what the
        /// agent tried), the files that fail a check aren't refused: they're handed to the developer (a hold in the
        /// session ledger) and the call answers at once. Nothing is saved to the database here.
        /// </summary>
        public async Task<JsonObject> SubmitChangesAsync(CodeAssistSession session, IReadOnlyList<string> files, string summary,
            string? developerFix, CancellationToken cancellation)
        {
            if (files.Count == 0) throw new ConnectorRefusal("'files' is empty.", ConnectorProtocol.ErrorInvalid);
            summary = summary.Trim();
            if (summary.Length == 0)
                throw new ConnectorRefusal("'summary' is required: a sentence or two the developer reads, saying what the change does and why.",
                    ConnectorProtocol.ErrorInvalid);
            if (summary.Length > MaxSummaryLength)
                throw new ConnectorRefusal($"'summary' is too long ({summary.Length} characters, at most {MaxSummaryLength}).", ConnectorProtocol.ErrorInvalid);
            developerFix = string.IsNullOrWhiteSpace(developerFix) ? null : developerFix.Trim();
            if (developerFix?.Length > MaxDeveloperFixLength)
                throw new ConnectorRefusal($"'developerFix' is too long ({developerFix.Length} characters, at most {MaxDeveloperFixLength}).",
                    ConnectorProtocol.ErrorInvalid);

            var paths = new List<string>();
            foreach (string file in files)
            {
                try { paths.Add(SessionPaths.Relative(session.Root, file)); }
                catch (ArgumentException ex) { throw new ConnectorRefusal(ex.Message, ConnectorProtocol.ErrorInvalid); }
            }
            paths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            // The developer took the file over (a failed Apply, Fix It Myself): it isn't the agent's to submit until that's settled.
            if (DeveloperHeld(session, paths) is { } heldRefusal) return heldRefusal;

            var changes = session.Repository.Changes();
            var changed = paths.Select(p => changes.FirstOrDefault(c => string.Equals(c.Path, p, StringComparison.OrdinalIgnoreCase))
                                             ?? throw new ConnectorRefusal($"{p} doesn't differ from the baseline: there's nothing to submit.",
                                                 ConnectorProtocol.ErrorInvalid)).ToList();

            // Each file's hash before it's checked: the ticket may only record content the checks below saw.
            var checkedHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                if (HashOrBusy(session, path) is not { } hash) return ChangedWhileChecked(path);
                checkedHashes[path] = hash;
            }

            var items = ReviewPlanner.Plan(session, changed);
            // Busy while it was planned: the planner gave up on it, so none of the checks below would see it.
            if (BeingWrittenPath(items) is { } unplanned) return ChangedWhileChecked(unplanned);
            // Planning it failed some other way: nothing below would check it either.
            if (PlanFailedItem(items) is { } failed) return CouldNotCheck(failed);
            if (items.FirstOrDefault(i => i.IsReference) is { } reference)
                throw new ConnectorRefusal($"{reference.Path} is in .refs/, which is read-only context and never applied.", ConnectorProtocol.ErrorInvalid);

            // Files that fail a check: refused, or with developerFix handed to the developer.
            var failing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Definition files AppRefiner applies itself (record.yaml...): refuse what Apply couldn't do.
            var definitionProblems = new JsonArray();
            var changedPaths = new HashSet<string>(changes.Select(c => c.Path), StringComparer.OrdinalIgnoreCase);
            foreach (var item in items.Where(i => i.Managed != null))
            {
                var plan = item.Managed!;
                int before = definitionProblems.Count;
                foreach (string problem in plan.Problems)
                    definitionProblems.Add(new JsonObject { ["file"] = item.Path, ["problem"] = problem });
                foreach (var waiting in plan.Waiting.Where(w => w.SatisfiedBy == null || !changedPaths.Contains(w.SatisfiedBy)))
                    definitionProblems.Add(new JsonObject { ["file"] = item.Path, ["problem"] = waiting.Message +
                        (waiting.SatisfiedBy != null ? $" Write {waiting.SatisfiedBy} and submit it too." : "") });
                if (definitionProblems.Count > before) failing.Add(item.Path);
            }
            if (definitionProblems.Count > 0 && developerFix == null)
            {
                return new JsonObject
                {
                    ["submitted"] = false,
                    ["why"] = "These definition changes can't be applied as written. Fix them, then submit again." + DeveloperFixHint,
                    ["problems"] = definitionProblems,
                };
            }

            // The same check check_files runs: an error refuses the submission.
            var peopleCode = items.Where(i => i.Program != null && i.File.Change != FileChange.Deleted).Select(i => i.Path).ToList();
            if (peopleCode.Count > 0)
            {
                var check = CodeChecker.Check(session, peopleCode);
                if (!check.Passes && developerFix == null)
                {
                    var refused = CheckJson(check);
                    refused["submitted"] = false;
                    refused["why"] = "check_files finds errors in these files. Fix them (warnings are fine), then submit again." + DeveloperFixHint;
                    return refused;
                }
                foreach (var file in check.Files.Where(f => !f.Passes)) failing.Add(file.Path);
            }
            var handed = paths.Where(failing.Contains).ToList();

            // Saved in App Designer since the baseline? Then the agent's change was made on an old version.
            var conflicts = new JsonArray();
            string? conflictNote = null;
            var dataManager = session.AppDesigner?.DataManager;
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

            // Each file's hash as submitted: review applies only that content. It must still be what was checked.
            var submitted = new List<(string Path, string Sha256)>();
            var handedText = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                try
                {
                    // What the agent wrote, for the developer who takes it over (read before the hash that vouches for it).
                    if (handed.Contains(path))
                        handedText[path] = AgentFiles.ReadBytes(SyncPaths.Absolute(session.Root, path)) is { } bytes ? ReviewPlanner.Decode(bytes) : null;
                }
                catch (AgentFileBusyException) { return ChangedWhileChecked(path); }
                if (HashOrBusy(session, path) is not { } hash || hash != checkedHashes[path]) return ChangedWhileChecked(path);
                submitted.Add((path, hash));
            }

            // The developer may have taken a file over (Fix It Myself) while this call checked it.
            if (DeveloperHeld(session, paths) is { } heldNow) return heldNow;

            // Holds first: a file handed to the developer never shows as the agent's submitted file in between.
            var now = DateTime.UtcNow;
            foreach (string path in handed)
                session.Ledger.SetHold(path, new SessionLedger.Hold(developerFix!, handedText[path], now, HandedOffByAgent: true));
            var ticket = session.Tickets.Create(summary, submitted);
            foreach (string path in paths)
            {
                // Handed off before and submitted again without a hand-off (the agent fixed it after all): the agent's again.
                if (!handed.Contains(path) && session.Ledger.HoldFor(path) is { HandedOffByAgent: true }) session.Ledger.ReleaseHold(path);
                session.Ledger.ClearProgress(path);
            }
            Debug.Log($"Connector: ticket {ticket.Id} for {session.ProjectName}: {string.Join(", ", paths)}" +
                      (handed.Count > 0 ? $"; handed to the developer: {string.Join(", ", handed)}" : ""));
            session.ShowSubmission(ticket);

            JsonArray FilesJson(Ticket of) => Array(of.Files.Select(f =>
            {
                var json = TicketFileJson(f);
                var item = items.First(i => string.Equals(i.Path, f.Path, StringComparison.OrdinalIgnoreCase));
                json["review"] = handed.Contains(f.Path, StringComparer.OrdinalIgnoreCase) ? "handed to the developer, who fixes it in App Designer"
                    : item.Target != null ? $"{item.ReadinessText}{(item.Reason != null ? ": " + item.Reason : "")}"
                    : item.Managed != null ? $"applied to the database by AppRefiner when the developer clicks Apply ({item.ReadinessText}" +
                                             $"{(item.Managed.Waiting.Count > 0 ? ": waits for " + string.Join(", ", item.Managed.Waiting.Select(w => w.Name)) : "")})" +
                                             (item.Managed.AfterApply != null ? $"; then: {item.Managed.AfterApply}" : "")
                    : item.Category == ReviewCategory.Definition ? "made by hand in App Designer, then marked done" : "kept as you wrote it when marked done";
                return json;
            }));

            if (handed.Count > 0)
            {
                // Handed over: the developer's fix takes as long as it takes, so there's no answer to wait for.
                var handedResult = TicketJson(ticket);
                handedResult["submitted"] = true;
                handedResult["files"] = FilesJson(ticket);
                handedResult["applies"] = AppliesNote;
                handedResult["handedToDeveloper"] = Array(handed);
                handedResult["note"] = "The developer fixes the files in handedToDeveloper in App Designer; the answer comes in ticketsClosed on a " +
                                       "later call (or ask list_tickets). To take one back, fix it and submit it again without developerFix." +
                                       (handed.Count < paths.Count ? " The other files were submitted as usual." : "");
                if (conflictNote != null) handedResult["checkNote"] = conflictNote;
                return handedResult;
            }

            // Only waiting from here (ticket state is locked on its own): the agent's other calls run meanwhile.
            ConnectorTurn.Release();
            var answered = await session.Tickets.WaitAsync(ticket.Id, SubmitWait, cancellation).ConfigureAwait(false);
            // This call reports its own ticket's returned files: taken in one step, so a call running meanwhile doesn't too.
            var returned = session.Tickets.TakeReturnedFor(answered.Id);
            if (!answered.IsOpen) session.Tickets.MarkReported(answered.Id);

            var result = TicketJson(answered);
            result["submitted"] = true;
            result["files"] = FilesJson(answered);
            if (returned.Count > 0) result["returnedFiles"] = Array(returned.Select(f => (JsonNode?)ReturnedFileJson(answered.Id, f)));
            var back = answered.Files.Where(f => f.Outcome == TicketOutcome.Returned).ToList();
            string? note = back.Count > 0
                ? "Sent back to you, because applying failed: " + string.Join("; ", back.Take(MaxListed).Select(f => $"{f.Path}: {f.Detail}")) +
                  ". Fix and submit again." + (answered.IsOpen ? " The other files in this ticket still wait for the developer." : "")
                : answered.IsOpen
                    ? $"The developer hasn't answered within {SubmitWait.TotalSeconds:F0} seconds. Carry on with other work; the answer comes " +
                      "in ticketsClosed on a later call (or ask list_tickets). Changing one of these files takes it back until you submit it again."
                    : null;
            if (developerFix != null) note = "developerFix was ignored: no file fails a check." + (note != null ? " " + note : "");
            result["note"] = note;
            result["applies"] = AppliesNote;
            if (conflictNote != null) result["checkNote"] = conflictNote;
            return result;
        }

        /// <summary>What every submit_changes result that opened a ticket says about what the developer can apply.</summary>
        internal const string AppliesNote =
            "Only submitted files can be applied, and only as they were when you submitted them: a file you change after this " +
            "(or that format_sql or layout_page rewrites) is taken back until you submit it again.";

        /// <summary>The refusal for the first of these files the developer took over (a hold the agent didn't hand off), else null.</summary>
        private static JsonObject? DeveloperHeld(CodeAssistSession session, IEnumerable<string> paths) =>
            paths.FirstOrDefault(p => session.Ledger.HoldFor(p) is { HandedOffByAgent: false }) is { } held
                ? new JsonObject
                {
                    ["submitted"] = false,
                    ["why"] = $"The developer is fixing {held} in App Designer. Don't edit it: you'll get their fix when they save.",
                }
                : null;

        /// <summary>The first file the planner couldn't read because the agent was writing it (so it was never checked), else null.</summary>
        internal static string? BeingWrittenPath(IEnumerable<ReviewItem> items) => items.FirstOrDefault(i => i.BeingWritten)?.Path;

        /// <summary>The first item the planner couldn't plan (it threw, not busy), so no check ran on it, else null.</summary>
        internal static ReviewItem? PlanFailedItem(IEnumerable<ReviewItem> items) => items.FirstOrDefault(i => i.PlanFailed);

        /// <summary>Planning the file threw: it can't be vouched for, so nothing is submitted.</summary>
        internal static JsonObject CouldNotCheck(ReviewItem item) => new()
        {
            ["submitted"] = false,
            ["why"] = $"AppRefiner couldn't check {item.Path} ({item.PlanError}); fix it or submit it again.",
        };

        /// <summary>The file's hash (<see cref="ReviewState.HashOf"/>), or null while the agent is still writing it.</summary>
        private static string? HashOrBusy(CodeAssistSession session, string path)
        {
            try { return ReviewState.HashOf(session.Root, path); }
            catch (AgentFileBusyException) { return null; }
        }

        /// <summary>The file wasn't the same from the checks to the ticket: nothing is submitted.</summary>
        private static JsonObject ChangedWhileChecked(string path) => new()
        {
            ["submitted"] = false,
            ["why"] = $"{path} changed (or is still being written) while AppRefiner checked it; submit again when you're done writing it.",
        };

        /// <summary>
        /// Stores a short note on what the agent is working on, per file: review shows it as "Agent working: note" until the
        /// file is submitted or settled. Optional for the agent; changes no file.
        /// </summary>
        public Task<JsonObject> ReportProgressAsync(CodeAssistSession session, IReadOnlyList<string> files, string note, CancellationToken cancellation)
        {
            if (files.Count == 0) throw new ConnectorRefusal("'files' is empty.", ConnectorProtocol.ErrorInvalid);
            note = note.Trim();
            if (note.Length == 0)
                throw new ConnectorRefusal("'note' is required: a few words on what you're doing with these files.", ConnectorProtocol.ErrorInvalid);
            if (note.Length > MaxProgressNoteLength)
                throw new ConnectorRefusal($"'note' is too long ({note.Length} characters, at most {MaxProgressNoteLength}).", ConnectorProtocol.ErrorInvalid);

            var paths = new List<string>();
            foreach (string file in files)
            {
                try { paths.Add(SessionPaths.Relative(session.Root, file)); }
                catch (ArgumentException ex) { throw new ConnectorRefusal(ex.Message, ConnectorProtocol.ErrorInvalid); }
            }
            paths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // The review window restamps on the ledger's Changed.
            session.Ledger.SetProgress(paths, note);
            return Task.FromResult(new JsonObject { ["recorded"] = paths.Count });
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
            ConnectorTurn.Release(); // only waiting from here, like submit_changes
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
        /// 'kind:name' get_definition takes. The portal_folder kind (only when asked for) lists a portal's folders
        /// (<paramref name="portal"/>, EMPLOYEE by default) by object name and/or label, with the directory a content
        /// reference in each goes in (<see cref="PortalFolderSearch"/>). The tablespace kind (only when asked for) lists the
        /// tablespaces a record.yaml's <c>tablespace</c> can name, by name (<see cref="TablespaceSearch"/>). Changes nothing.
        /// </summary>
        public Task<JsonObject> FindDefinitionsAsync(CodeAssistSession session, IReadOnlyList<string>? kinds, string? name, string? description,
            string? portal, int? limit, CancellationToken cancellation)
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
            bool folders = false, spaces = false;
            foreach (string kind in kinds ?? FindKinds.Select(k => k.Kind).ToList())
            {
                if (string.Equals(kind.Trim(), PortalFolderSearch.Kind, StringComparison.OrdinalIgnoreCase))
                {
                    folders = true;
                    continue;
                }
                if (string.Equals(kind.Trim(), TablespaceSearch.Kind, StringComparison.OrdinalIgnoreCase))
                {
                    spaces = true;
                    continue;
                }
                var match = FindKinds.FirstOrDefault(k => string.Equals(k.Kind, kind.Trim(), StringComparison.OrdinalIgnoreCase));
                if (match.Kind == null)
                    throw new ConnectorRefusal($"find_definitions can't search '{kind}'. Kinds: {string.Join(", ", FindKinds.Select(k => k.Kind))}, " +
                        $"{PortalFolderSearch.Kind}, {TablespaceSearch.Kind}.", ConnectorProtocol.ErrorInvalid);
                if (!selected.Contains(match)) selected.Add(match);
            }
            string portalName = string.IsNullOrWhiteSpace(portal) ? PortalFolderSearch.DefaultPortal : portal.Trim().ToUpperInvariant();
            if (folders && !System.Text.RegularExpressions.Regex.IsMatch(portalName, "^[A-Z0-9_]+$"))
                throw new ConnectorRefusal($"'portal' {portalName} may only use A-Z, 0-9 and _.", ConnectorProtocol.ErrorInvalid);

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

            if (folders)
            {
                cancellation.ThrowIfCancellationRequested();
                var found = PortalFolderSearch.Find(dataManager, portalName, pattern, description, perKind, out bool truncated);
                anyTruncated |= truncated;
                total += found.Count;
                if (found.Count > 0)
                    groups.Add(new JsonObject
                    {
                        ["kind"] = PortalFolderSearch.Kind,
                        ["count"] = found.Count,
                        ["truncated"] = truncated ? true : null,
                        ["matches"] = Array(found.Select(f => (JsonNode?)new JsonObject
                        {
                            ["portal"] = f.Portal,
                            ["folder"] = f.Folder,
                            ["label"] = f.Label.Length > 0 ? f.Label : null,
                            ["parent"] = f.Parent.Length > 0 ? f.Parent : null,
                            ["contentReferenceDirectory"] = f.CrefDirectory,
                        })),
                    });
            }

            if (spaces)
            {
                // The tablespaces App Designer offers (PSTBLSPCCAT): by name only, they have no description.
                cancellation.ThrowIfCancellationRequested();
                var found = TablespaceSearch.Find(session.Tablespaces(dataManager), pattern, perKind, out bool truncated);
                anyTruncated |= truncated;
                total += found.Count;
                if (found.Count > 0)
                    groups.Add(new JsonObject
                    {
                        ["kind"] = TablespaceSearch.Kind,
                        ["count"] = found.Count,
                        ["truncated"] = truncated ? true : null,
                        ["matches"] = Array(found.Select(t => (JsonNode?)new JsonObject { ["tablespace"] = t.Name, ["dbName"] = t.DbName })),
                    });
            }

            var result = new JsonObject
            {
                ["searched"] = Array(selected.Select(k => k.Kind).Concat(folders ? new[] { PortalFolderSearch.Kind } : System.Array.Empty<string>())
                    .Concat(spaces ? new[] { TablespaceSearch.Kind } : System.Array.Empty<string>())),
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
        /// The signature of a builtin function, a builtin object's method or property, an app class's members, or a
        /// function a record program defines (<see cref="SignatureLookup"/>): the agent's changed files first, then the
        /// database. Builtins need no database. Changes nothing.
        /// </summary>
        public Task<JsonObject> GetSignatureAsync(CodeAssistSession session, string kind, string name, string? member, string? evt,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult(SignatureLookup.Get(kind, name, member, evt, new SessionSignatureSources(session)));
        }

        /// <summary>
        /// Fills the missing <c>at</c> / <c>size</c> of a page file's controls (<see cref="PageLayoutHelper.Layout"/>: labels
        /// measured, bound controls lined up after the widest label, one per row, group boxes sized to hold them) and writes
        /// them into the agent's file in place, as format_sql does: a change in the session folder like the agent's own,
        /// shown in review. Returns what it did, the problems still there and the sketch.
        /// </summary>
        public Task<JsonObject> LayoutPageAsync(CodeAssistSession session, string file, CancellationToken cancellation)
        {
            var page = ReadPageFile(session, file);
            var lookups = new PageLookups(session);
            Func<string, int> width = t => PageLayoutHelper.MeasureText(t, page.Doc.StyleSheet);
            // Measured with the labels the fields show; WriteLayout adds only at / size to the file.
            var labelled = PageLayoutHelper.WithLabels(page.Doc, lookups.DefaultLabel);
            var laidOut = PageLayoutHelper.Layout(labelled, width, lookups.FieldLength, lookups.PageSize);
            string text;
            int filled;
            try
            {
                (text, filled) = PageLayoutHelper.WriteLayout(page.Text, laidOut);
            }
            catch (Exception ex)
            {
                throw new ConnectorRefusal($"{page.Path} doesn't read as YAML: {ex.Message}", ConnectorProtocol.ErrorInvalid);
            }
            bool changed = filled > 0 && text != page.Text;
            string? submitAgain = null;
            if (changed)
            {
                // Before the write: the ticket that holds the file as it was submitted.
                submitAgain = SubmitAgainNote(session, page.Path);
                File.WriteAllBytes(page.FullPath, page.Encoding.GetPreamble().Concat(page.Encoding.GetBytes(text)).ToArray());
                session.RefreshWindow();
                Debug.Log($"Connector: layout_page placed {filled} controls in {page.Path}" + (submitAgain != null ? " (it was submitted: to submit again)" : ""));
            }
            int notWritten = CountMissing(ParseWritten(text) ?? laidOut) - CountMissing(laidOut);
            string flowNote = $"{notWritten} control(s) without at are written as flow mappings ({{edit_box: ...}}) and were left as they are: " +
                              "write them as block mappings and call layout_page again.";
            var problems = PageLayoutHelper.Check(laidOut, width, lookups.FieldLength);
            var laidOutResult = new JsonObject
            {
                ["path"] = page.Path,
                ["result"] = changed
                    ? $"{filled} control(s) given at and/or size; {page.Path} was rewritten in place (only those keys added). Read it again before editing it further." +
                      (notWritten > 0 ? " " + flowNote : "") + (submitAgain != null ? " " + submitAgain : "")
                    : notWritten > 0 ? "Nothing written. " + flowNote
                    : "Every control already has at and size: nothing changed.",
                ["problems"] = Array(problems),
                ["sketch"] = PageSyncHandler.Sketch(laidOut, lookups.FieldLength),
                ["note"] = "Controls that already had at keep it; to move one, change its at, or delete its at / size and call layout_page again. " +
                           "Text is measured in MS Sans Serif 8 pt (the style sheet's font isn't read); a control without label: is measured with its field's label. " +
                           "preview_page shows a picture.",
            };
            if (submitAgain != null) laidOutResult["submitAgain"] = submitAgain;
            return Task.FromResult(laidOutResult);
        }

        /// <summary>
        /// For a tool about to rewrite the agent's file (format_sql, layout_page): when an open ticket holds the file, what
        /// the tool's result says, since the rewritten file isn't the content that was submitted any more (review shows it as
        /// the agent working on it until it's submitted again). Null when no open ticket holds it. Call it before the write.
        /// A file the developer took over (<see cref="DeveloperHeld"/>) can't be submitted again, so for one the note says
        /// that instead: the developer is fixing it, and the agent gets their fix when they save.
        /// </summary>
        internal static string? SubmitAgainNote(CodeAssistSession session, string path)
        {
            if (session.Tickets.OpenFor(path) is not { } ticket) return null;
            return session.Ledger.HoldFor(path) is { HandedOffByAgent: false }
                ? $"{path} was submitted (ticket {ticket.Id}) and has changed, but the developer is fixing it in App Designer: " +
                  "don't submit it again (submit_changes refuses it) and don't edit it. You'll get their fix when they save."
                : $"{path} was submitted (ticket {ticket.Id}); it changed, so submit it again (submit_changes) when you're done.";
        }

        /// <summary>
        /// A picture of a page file as Apply would place it (<see cref="PageLayoutHelper.PlaceLikeApply"/>), PNG as base64 in
        /// <c>png</c> (the MCP server turns it into image content), with <see cref="PageLayoutHelper.Check"/>'s problems and
        /// the sketch. Changes nothing. When drawing fails, the answer has no picture and says why; the rest still comes.
        /// </summary>
        public Task<JsonObject> PreviewPageAsync(CodeAssistSession session, string file, CancellationToken cancellation)
        {
            var page = ReadPageFile(session, file);
            var lookups = new PageLookups(session);
            Func<string, int> width = t => PageLayoutHelper.MeasureText(t, page.Doc.StyleSheet);
            var labelled = PageLayoutHelper.WithLabels(page.Doc, lookups.DefaultLabel);
            var placed = PageLayoutHelper.PlaceLikeApply(labelled, lookups.FieldLength, width, lookups.PageSize);
            var problems = PageLayoutHelper.Check(placed, width, lookups.FieldLength);
            string? png = null, pictureNote = null;
            try
            {
                png = Convert.ToBase64String(PageLayoutHelper.RenderPng(placed, problems));
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"Connector: preview_page couldn't draw {page.Path}");
                pictureNote = $"AppRefiner couldn't draw the picture ({ex.Message}); the problems and the sketch below still hold.";
            }
            int missing = CountMissing(page.Doc);
            return Task.FromResult(new JsonObject
            {
                ["path"] = page.Path,
                ["png"] = png,
                ["pictureNote"] = pictureNote,
                ["problems"] = Array(problems),
                ["sketch"] = PageSyncHandler.Sketch(placed, lookups.FieldLength),
                ["note"] = (missing > 0
                               ? $"{missing} control(s) have no at: drawn where Apply would put them (8 px below the control before, same left, " +
                                 "right of its label). layout_page gives them proper positions. "
                               : "") +
                           "1:1 App Designer pixels (image x / y = page x / y); edit box, drop-down and long edit labels sit left of the box; " +
                           "problem controls are outlined in red. Text is drawn in MS Sans Serif 8 pt; a control without label: shows its field's label.",
            });
        }

        private sealed record PageFile(string Path, string FullPath, string Text, System.Text.Encoding Encoding, PageDocument Doc);

        /// <summary>The agent's pages/PAGE/page.yaml, read and parsed; refused when it isn't one or doesn't read.</summary>
        private static PageFile ReadPageFile(CodeAssistSession session, string file)
        {
            string path;
            try { path = SessionPaths.Relative(session.Root, file); }
            catch (ArgumentException ex) { throw new ConnectorRefusal(ex.Message, ConnectorProtocol.ErrorInvalid); }
            if (PageChanges.Parse(path) is not { IsLayout: false })
                throw new ConnectorRefusal($"{path} isn't a page file: give pages/<PAGE>/page.yaml.", ConnectorProtocol.ErrorInvalid);
            string full = SyncPaths.Absolute(session.Root, path);
            if (!File.Exists(full)) throw new ConnectorRefusal($"{path} doesn't exist.", ConnectorProtocol.ErrorInvalid);
            byte[] bytes = File.ReadAllBytes(full);
            bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            string text = ReviewPlanner.Decode(bytes);
            if (!ManagedSql.TryParse(text, out PageDocument? doc, out string? why))
                throw new ConnectorRefusal($"{path} doesn't read as a page file: {why}", ConnectorProtocol.ErrorInvalid);
            return new PageFile(path, full, text, new System.Text.UTF8Encoding(bom), doc!);
        }

        private static PageDocument? ParseWritten(string text) => ManagedSql.TryParse(text, out PageDocument? doc, out _) ? doc : null;

        /// <summary>Controls (not grid columns) without at.</summary>
        private static int CountMissing(PageDocument doc)
        {
            static int Count(List<PageControlDocument>? controls) =>
                (controls ?? new()).Where(c => c != null).Sum(c => (c.At == null ? 1 : 0) + Count(c.Controls));
            return Count(doc.Controls);
        }

        /// <summary>
        /// What page layout needs from the session, cached for one call: a field's length (the session's fields/FIELD.yaml,
        /// the agent's version or the synced one, else PSDBFIELD.LENGTH), the label a bound control shows without label:
        /// (<see cref="PageFieldLabels"/>: the session's fields/FIELD.yaml and record file, else PSRECFIELD / PSDBFLDLABL), and a subpage's size (the session's
        /// pages/SUB/page.yaml, else PSPNLDEFN). Each is null when it doesn't read; no database connection is fine.
        /// </summary>
        private sealed class PageLookups
        {
            private readonly CodeAssistSession session;
            private readonly Database.IDataManager? dataManager;
            private readonly Dictionary<string, object?> cache = new(StringComparer.OrdinalIgnoreCase);
            private readonly PageFieldLabels labels;

            public PageLookups(CodeAssistSession session)
            {
                this.session = session;
                var dm = session.AppDesigner?.DataManager;
                dataManager = dm?.IsConnected == true ? dm : null;
                labels = new PageFieldLabels(path => SessionText(path), dataManager);
            }

            private T? Cached<T>(string key, Func<T?> read)
            {
                if (cache.TryGetValue(key, out var known)) return (T?)known;
                T? value = default;
                try { value = read(); }
                catch (Exception ex) { Debug.Log($"Connector: page layout lookup {key} failed: {ex.Message}"); }
                cache[key] = value;
                return value;
            }

            /// <summary>A file in the session folder (the agent's version, or the synced one), or null.</summary>
            private string? SessionText(string path)
            {
                string full = SyncPaths.Absolute(session.Root, path);
                return File.Exists(full) ? ReviewPlanner.Decode(File.ReadAllBytes(full)) : null;
            }

            private T? SessionFile<T>(string path) where T : class, new() =>
                SessionText(path) is { } text && ManagedSql.TryParse(text, out T? doc, out _) ? doc : null;

            private System.Data.DataRow? Row(string table, string[] columns, string[] values) =>
                dataManager == null ? null : ManagedSql.Rows(dataManager, table, columns, values, 1).FirstOrDefault();

            public int? FieldLength(string field)
            {
                field = field.Trim().ToUpperInvariant();
                return Cached<int?>($"fl|{field}", () =>
                    SessionFile<FieldDocument>(FieldSyncHandler.PathFor(field))?.Length is int l && l > 0 ? l
                    : Row("PSDBFIELD", new[] { "FIELDNAME" }, new[] { field }) is { } row && int.TryParse(ManagedSql.Text(row, "LENGTH"), out int db) && db > 0 ? db
                    : null);
            }

            /// <summary>The label a bound control without label: shows: <see cref="PageFieldLabels"/> over the session's files, then the database.</summary>
            public string? DefaultLabel(string rec, string field) => labels.DefaultLabel(rec, field);

            public (int, int)? PageSize(string page) => Cached<(int, int)?>($"ps|{page}", () =>
                SessionFile<PageDocument>(PageSyncHandler.PathFor(page))?.Size is { Width: int w, Height: int h } && w > 0 && h > 0 ? (w, h)
                : Row("PSPNLDEFN", new[] { "PNLNAME" }, new[] { page }) is { } row && int.TryParse(ManagedSql.Text(row, "PANELRIGHT"), out int pw)
                  && int.TryParse(ManagedSql.Text(row, "PANELBOTTOM"), out int ph) && pw > 0 && ph > 0 ? (pw, ph)
                : null);
        }

        /// <summary>
        /// Lays out .sql files in the session folder the way sync writes SQL (AppRefiner's Format SQL),
        /// rewriting them in place, so the agent's SQL and the synced SQL diff cleanly.
        /// </summary>
        public Task<JsonObject> FormatSqlAsync(CodeAssistSession session, IReadOnlyList<string> files, CancellationToken cancellation)
        {
            if (files.Count == 0) throw new ConnectorRefusal("'files' is empty.", ConnectorProtocol.ErrorInvalid);
            var results = new JsonArray();
            var submitAgain = new List<string>();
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
                // Before the write: the ticket that holds the file as it was submitted.
                string? again = changed ? SubmitAgainNote(session, path) : null;
                if (changed) File.WriteAllBytes(full, bytes);
                var entry = new JsonObject { ["path"] = path, ["result"] = changed ? "formatted" : "already formatted" };
                if (again != null)
                {
                    entry["submitAgain"] = again;
                    submitAgain.Add(again);
                }
                results.Add(entry);
            }
            if (submitAgain.Count > 0) session.RefreshWindow();
            return Task.FromResult(new JsonObject
            {
                ["files"] = results,
                ["note"] = "Formatted files were rewritten in place: read them again before editing further." +
                           (submitAgain.Count > 0 ? " " + string.Join(" ", submitAgain) : ""),
            });
        }

        public Task<JsonObject> ListTicketsAsync(CodeAssistSession session, CancellationToken cancellation)
        {
            var (open, closed) = session.Tickets.List();
            foreach (var ticket in closed.Where(t => !t.Reported)) session.Tickets.MarkReported(ticket.Id);
            // Files sent back show here with their error: they don't come again in returnedFiles.
            foreach (var ticket in open.Concat(closed).Where(t => t.AnyReturned)) session.Tickets.MarkFilesReported(ticket.Id);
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
            // The agent may still be writing it: wait a moment (busy-friendly), and give up before anything moves.
            byte[]? agent = AgentFiles.ReadBytesWaiting(full, AgentFiles.SaveReadWait);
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
                ["kind"] = ticket.Request == null ? "changes" : "definition work",
                ["summary"] = ticket.Summary,
                ["state"] = !ticket.IsOpen ? "closed"
                    : ticket.Request?.Answer == RequestAnswer.Deferred ? "deferred by the developer"
                    : ticket.AnyReturned ? "files sent back to you (outcome returned); the rest waiting for the developer"
                    : "waiting for the developer",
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
                TicketOutcome.Returned => "returned",
                _ => "waiting",
            },
            ["detail"] = file.Detail,
        };

        /// <summary>A file sent back to the agent, as returnedFiles lists it: its ticket, path and what went wrong.</summary>
        internal static JsonObject ReturnedFileJson(int ticketId, TicketFile file) => new()
        {
            ["ticket"] = ticketId,
            ["path"] = file.Path,
            ["error"] = file.Detail,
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
            if (kind == ReferenceKind.Document && DefinitionReference.DocumentKeys(name) == null)
                throw new ConnectorRefusal($"'{text}': a document is document:PACKAGE/DOCUMENT.VERSION, e.g. document:ZZ_PKG/OrderUri.v1.", ConnectorProtocol.ErrorInvalid);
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
