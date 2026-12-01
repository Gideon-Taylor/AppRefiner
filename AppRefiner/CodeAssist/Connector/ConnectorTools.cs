using AppRefiner.Commands.BuiltIn;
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
                var repository = session.Repository;
                var pendingBefore = repository.Changes().Select(c => c.Path).ToList();

                // The project only: .refs/ holds what the agent fetched with get_definition.
                var report = new ProjectSyncEngine().Sync(target.State, target.DataManager, target.Context, null, cancellation);

                // What sync wrote is the database's: it becomes baseline. The agent's changes stay pending.
                repository.CommitAllExcept(pendingBefore, $"Synced for the agent (sync_project) ({DateTime.Now:yyyy-MM-dd HH:mm})");
                session.RefreshWindow();
                Debug.Log($"Connector: sync_project for {session.ProjectName}: {report.Mode}, {report.DefinitionsSynced} read");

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
            if (files == null && check.Files.Count == 0)
                result["note"] = "No PeopleCode file differs from the baseline: nothing to check.";
            return Task.FromResult(result);
        }

        /// <summary>"kind:name", e.g. "record:PSOPRDEFN", "app_class:PKG:SUB:Class", "function_library:REC.FIELD.FieldFormula".</summary>
        private static DefinitionReference ParseReference(string text)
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
