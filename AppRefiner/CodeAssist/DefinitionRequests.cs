using AppRefiner.CodeAssist.Connector;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.References;

namespace AppRefiner.CodeAssist
{
    public sealed record RequestDoneResult(bool Done, string Message);

    /// <summary>
    /// Done on a definition request: checks the database has every definition the request names, and
    /// re-syncs them (the project's through an incremental project sync when App Designer has this
    /// session's project open, others into .refs/), so the agent reads what was made. Nothing is
    /// answered until the check passes. Runs off the UI thread.
    /// </summary>
    public static class DefinitionRequests
    {
        /// <param name="doneBy">How it was done, for the agent ("applied by AppRefiner ..."); default: by the developer in App Designer.</param>
        public static async Task<RequestDoneResult> DoneAsync(CodeAssistSession session, Ticket ticket, string doneBy = "done in App Designer")
        {
            var request = ticket.Request ?? throw new ArgumentException($"Ticket {ticket.Id} isn't a definition request.");
            if (request.Verify.Count == 0)
            {
                session.Tickets.Answer(ticket.Id, RequestAnswer.Done, "done (nothing to check in the database)");
                return new RequestDoneResult(true, $"Done: #{ticket.Id} {ticket.Summary}.");
            }

            var dataManager = session.AppDesigner.DataManager;
            if (dataManager?.IsConnected != true)
                return new RequestDoneResult(false, "AppRefiner has no database connection to check the work. Connect, then click Done again.");

            await session.ResyncLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var references = request.Verify.Select(ConnectorTools.ParseReference).ToList();
                var state = session.AppDesigner.GetLiveProjectState(out _);
                if (state != null && state.Status != LiveProject.LiveProjectStatus.Ok) state = null;

                var fetched = new ReferenceLoader(dataManager, SyncFilter.FromSettings()).FetchDefinitions(session.Root, references, state);
                var missing = fetched.Where(f => f.Status == ReferenceStatus.NotFound).Select(f => f.Reference.Label).ToList();
                if (missing.Count > 0)
                    return new RequestDoneResult(false,
                        $"Not in the database yet: {string.Join(", ", missing)}. Save it in App Designer, then click Done again.");

                var synced = new List<string>();
                var notes = new List<string>();
                var refFiles = fetched.SelectMany(f => f.Files).ToList();
                if (refFiles.Count > 0)
                {
                    session.Repository.CommitPaths(refFiles, $"Fetched after definition request {ticket.Id} ({DateTime.Now:yyyy-MM-dd HH:mm})");
                    synced.AddRange(refFiles);
                }

                if (fetched.Any(f => f.Status == ReferenceStatus.InProject))
                {
                    var target = ConnectorTools.SessionSyncTarget(session, out string? problem);
                    if (target == null)
                        notes.Add($"the project wasn't re-synced ({problem}): call sync_project once it's open");
                    else
                    {
                        var report = ConnectorTools.RunProjectSync(session, target, $"definition request {ticket.Id}", CancellationToken.None);
                        synced.AddRange(report.Files
                            .Where(f => f.Action is SyncFileAction.Created or SyncFileAction.Updated or SyncFileAction.RemovedStale or SyncFileAction.MovedToReferences)
                            .Select(f => f.Path));
                        if (report.Errors.Count > 0) notes.Add($"the project sync reported {report.Errors.Count} error(s), see {SyncPaths.LastSyncReportFile}");
                    }
                }
                foreach (var f in fetched.Where(f => f.Status is ReferenceStatus.Filtered or ReferenceStatus.NotSupported))
                    notes.Add($"{f.Reference.Label} exists but isn't synced ({(f.Status == ReferenceStatus.Filtered ? "sync filter" : "not supported")})");

                string detail = doneBy + " and found in the database" +
                                (synced.Count > 0 ? $"; re-synced {synced.Count} file(s)" : "; no file changed") +
                                (notes.Count > 0 ? "; " + string.Join("; ", notes) : "");
                session.Tickets.Answer(ticket.Id, RequestAnswer.Done, detail, synced.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
                session.RefreshWindow();
                return new RequestDoneResult(true, $"Done: #{ticket.Id} {ticket.Summary}: {detail}.");
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"CodeAssist: checking definition request {ticket.Id} failed");
                return new RequestDoneResult(false, $"Couldn't check the database: {ex.Message}");
            }
            finally
            {
                session.ResyncLock.Release();
            }
        }
    }
}
