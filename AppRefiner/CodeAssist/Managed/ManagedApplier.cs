using AppRefiner.Database.SqlProxy;
using AppRefiner.Metadata;

namespace AppRefiner.CodeAssist.Managed
{
    public sealed record ManagedApplyResult(bool Applied, string Message, string? Log = null);

    /// <summary>
    /// Apply in review for a managed definition file (<see cref="IManagedDefinition"/>), the same for every type:
    /// plans the change again from the files and the database as they are now, checks nobody saved the definition
    /// since it was synced, runs the %Metadata program in App Designer (committed only if every step returned OK),
    /// adds a new definition to the open project, then reads the definition back so the change settles as Done.
    /// </summary>
    public static class ManagedApplier
    {
        /// <summary>Runs off the UI thread.</summary>
        public static async Task<ManagedApplyResult> ApplyAsync(CodeAssistSession session, ReviewItem item)
        {
            var dataManager = session.AppDesigner.DataManager;
            if (dataManager?.IsConnected != true)
                return new ManagedApplyResult(false, "No database connection. Connect, then apply again.");
            var proxy = MetadataRunner.GetProxy(session.AppDesigner, out string failure);
            if (proxy == null) return new ManagedApplyResult(false, failure);

            ManagedPlan? plan;
            PeopleCodeRunResult result;
            await session.ResyncLock.WaitAsync().ConfigureAwait(false);
            try
            {
                plan = ManagedDefinitions.Plan(session, item.File, dataManager);
                if (plan == null) return new ManagedApplyResult(false, $"AppRefiner can't apply {item.Path}.");
                if (plan.Problems.Count > 0 || plan.Waiting.Count > 0)
                    return new ManagedApplyResult(false, $"{plan.Display} can't be applied: " +
                        string.Join(" ", plan.Problems.Concat(plan.Waiting.Select(w => w.Message))));
                if (plan.Program == null)
                    return new ManagedApplyResult(false, $"Nothing in {plan.Display} changes in the database (only keys that aren't applied). Mark it done or reject it.");

                if (plan.Action != ManagedAction.Create)
                {
                    var (known, database) = ReviewResolver.DatabaseFile(session, item, dataManager);
                    byte[]? baseline = session.Repository.BaselineContent(item.Path);
                    if (known && (database == null || baseline == null || !database.AsSpan().SequenceEqual(baseline)))
                        return new ManagedApplyResult(false, $"{plan.Display} was changed in the database since it was synced, so the agent's " +
                            "version is based on an old one. Ask the agent to get it again (get_definition) and redo the change.");
                }

                var sw = System.Diagnostics.Stopwatch.StartNew();
                result = proxy.ExecPeopleCode(plan.Program,
                    PeopleCodeRunFlags.CommitOnOk | (plan.PatchMode ? PeopleCodeRunFlags.PatchMode : PeopleCodeRunFlags.None));
                Debug.Log($"CodeAssist: apply {item.Path} ({plan.Action} {plan.Display}): status={result.Status} stage={result.Stage} " +
                          $"evalRc={result.EvalRc} committed={result.Committed} in {sw.ElapsedMilliseconds} ms");
                if (result.Stage == PeopleCodeRunStage.Compile) Debug.Log($"CodeAssist: {item.Path} program:\n{plan.Program}");
            }
            finally
            {
                session.ResyncLock.Release();
            }

            string log = result.ResultText.Replace("\r\n", "\n").Trim();
            if (result.Message.Length > 0) log += (log.Length > 0 ? "\n" : "") + result.Message;
            Debug.Log($"CodeAssist: apply {item.Path} log:\n{log}");
            if (!(result.ResultIsOk && result.WasCommitted))
            {
                string why = !result.Succeeded ? $"the run failed at {result.Stage} ({result.Status})" : "a step didn't return OK, so nothing was saved (rolled back)";
                return new ManagedApplyResult(false, $"{plan.Display} not applied: {why}.", log);
            }

            if (!plan.SettlesFile)
            {
                // Only made what the file goes into (a new class): the file is planned again and applied next.
                return new ManagedApplyResult(true, $"Applied: {plan.Display}. {plan.AfterApply}".Trim(), log);
            }

            var notes = new List<string>();
            if (plan.Action == ManagedAction.Create && plan.Type.ItemFor(item.Path) is { } projectItem)
            {
                try
                {
                    // Typed insert: the keys alone don't say the type for every kind (a Document's keys classify as a
                    // Dependency Document), so pass the type the definition type knows.
                    var inserted = await session.AppDesigner.RestoreProjectItemAsync(projectItem.ObjectType, projectItem.Keys).ConfigureAwait(false);
                    notes.Add(inserted.Succeeded ? "Added to the project (save the project in App Designer)."
                        : $"Couldn't add it to the project ({inserted.Status} {inserted.Error}): insert it by hand.");
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, $"CodeAssist: adding {plan.Display} to the project failed");
                    notes.Add($"Couldn't add it to the project ({ex.Message}): insert it by hand.");
                }
            }

            // Show what changed: open the new or changed definition in App Designer.
            if (plan.Action != ManagedAction.Delete && plan.Type.OpenTarget(plan.Name) is { } target)
            {
                try
                {
                    if (!session.AppDesigner.SetOpenTarget(target)) Debug.Log($"CodeAssist: couldn't ask App Designer to open {target}");
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, $"CodeAssist: opening {target} failed");
                }
            }

            // Settle it like Mark Done: the file becomes what the database now has.
            var settled = await ReviewResolver.MarkDoneAsync(session, item).ConfigureAwait(false);
            if (plan.Action == ManagedAction.Delete) await SettleDeletedSiblingsAsync(session, item.Path, plan.RemovesFolder).ConfigureAwait(false);
            if (!settled.Resolved) notes.Add($"Reading it back didn't settle it: {settled.Message}");
            if (plan.Related.Count > 0) notes.AddRange(await ReadBackRelatedAsync(session, plan, dataManager).ConfigureAwait(false));
            if (plan.AfterApply != null) notes.Add(plan.AfterApply);
            return new ManagedApplyResult(true, $"Applied: {plan.Display}. {string.Join(" ", notes)}".Trim(), log);
        }

        /// <summary>Re-reads the other files the Apply changed (read-only keys), keeping the agent's own changes.</summary>
        private static async Task<List<string>> ReadBackRelatedAsync(CodeAssistSession session, ManagedPlan plan, Database.IDataManager dataManager)
        {
            var notes = new List<string>();
            var present = plan.Related.Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(p => File.Exists(ProjectSync.SyncPaths.Absolute(session.Root, p))).ToList();
            if (present.Count == 0) return notes;
            await session.ResyncLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var refreshed = CodeAssist.ProjectRefresh.RefreshFiles(session, present, dataManager, $"after applying {plan.Display}");
                Debug.Log($"CodeAssist: after {plan.Display}, re-read {string.Join(", ", refreshed.Files)}; kept {string.Join(", ", refreshed.KeptYourChanges.Concat(refreshed.Conflicts))}");
                if (refreshed.Files.Count > 0) notes.Add($"Re-read {string.Join(", ", refreshed.Files)}.");
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"CodeAssist: re-reading files related to {plan.Display} failed");
                notes.Add($"Couldn't re-read {string.Join(", ", present)} ({ex.Message}): get them again (get_definition).");
            }
            finally
            {
                session.ResyncLock.Release();
            }
            return notes;
        }

        /// <summary>
        /// After a delete: the definition's other files the agent deleted too (a view's view.sql) are gone from the database
        /// as well. With <paramref name="removeFolder"/> (a record), files the agent left there (its PeopleCode) went with it:
        /// they're removed first, so they settle the same way.
        /// </summary>
        private static async Task SettleDeletedSiblingsAsync(CodeAssistSession session, string path, bool removeFolder)
        {
            string folder = path[..(path.LastIndexOf('/') + 1)];
            if (removeFolder && folder.Length > 0)
            {
                string full = ProjectSync.SyncPaths.Absolute(session.Root, folder.TrimEnd('/'));
                if (Directory.Exists(full))
                {
                    foreach (string file in Directory.GetFiles(full, "*", SearchOption.AllDirectories))
                    {
                        try { File.Delete(file); }
                        catch (Exception ex) { Debug.Log($"CodeAssist: couldn't remove {file}: {ex.Message}"); }
                    }
                }
            }
            var siblings = session.Repository.Changes()
                .Where(c => c.Change == FileChange.Deleted && c.Path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) &&
                            !c.Path.Equals(path, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (siblings.Count == 0) return;
            foreach (var sibling in ReviewPlanner.Plan(session, siblings))
            {
                var settled = await ReviewResolver.MarkDoneAsync(session, sibling).ConfigureAwait(false);
                Debug.Log($"CodeAssist: after delete, {sibling.Path}: {settled.Message}");
            }
        }
    }
}
