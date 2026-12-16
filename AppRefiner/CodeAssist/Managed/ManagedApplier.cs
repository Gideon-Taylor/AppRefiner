using AppRefiner.Database.SqlProxy;
using AppRefiner.Database;
using AppRefiner.LiveProject;
using AppRefiner.ProjectSync;
using AppRefiner.Metadata;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>What caused a failed Apply (<see cref="FailureRouting"/> decides who gets the file from it).</summary>
    public enum ApplyFailureCause
    {
        /// <summary>
        /// Not the change's fault: no database or proxy, the definition saved since the sync or open in App Designer, a
        /// wait, an "already exists" conflict, a run that failed at a stage or wasn't committed, an exception. Not counted.
        /// </summary>
        Environment = 0,
        /// <summary>The agent's content: the plan has problems, a %Metadata step didn't return OK, the code doesn't compile.</summary>
        Content,
        /// <summary>Something was committed although the change isn't applied.</summary>
        Partial,
    }

    /// <summary>
    /// How a failed cycle Apply (<see cref="CycleApplier"/>) left the database. <paramref name="FailedPath"/>: the member whose
    /// step failed. <paramref name="LeftPartlyChanged"/>: some member was saved in full, or a stub couldn't be put back (or
    /// putting the stubs back failed), or a step threw after an earlier one had committed; false when everything that was
    /// saved along the way was put back (a new class created empty doesn't count, as for a single new class).
    /// <paramref name="LeftSaved"/> and <paramref name="LeftStubbed"/>: the members left saved in full, and still a stub.
    /// </summary>
    public sealed record CycleOutcome(string FailedPath, bool LeftPartlyChanged, IReadOnlyList<string> LeftSaved, IReadOnlyList<string> LeftStubbed);

    public sealed record ManagedApplyResult(bool Applied, string Message, string? Log = null)
    {
        /// <summary>
        /// Why it failed, as the applier knows it where it fails (the default is <see cref="ApplyFailureCause.Environment"/>).
        /// <see cref="FailureRouting.Classify"/> gives the cause to act on: a compile error or a database change counts first.
        /// </summary>
        public ApplyFailureCause Cause { get; init; }

        /// <summary>A PeopleCode save that didn't compile: nothing was saved; the code goes into the editor with this range selected.</summary>
        public CompileError? Compile { get; init; }

        /// <summary>The text the PeopleCode save submitted (what <see cref="Compile"/>'s offsets refer to), from the plan made at Apply.</summary>
        public string? SubmittedText { get; init; }

        /// <summary>Something was committed even though the change isn't applied (a new class created, its code not saved).</summary>
        public bool ChangedDatabase { get; init; }

        /// <summary>
        /// <see cref="Compile"/>'s offsets don't refer to the text that goes into the editor (a cycle member's stub didn't
        /// compile): show the message, select nothing.
        /// </summary>
        public bool NoSelection { get; init; }

        /// <summary>
        /// A self-committing save (<see cref="ManagedPlan.SelfCommits"/>) went through before a later step failed: the program said
        /// so (<see cref="ManagedApplier.SavedMarker"/>). <see cref="ChangedDatabase"/> is set too; review re-reads the item's
        /// baseline from the database (<see cref="ReviewResolver.RebaselineAsync"/>) so the next plan only does what's still missing.
        /// </summary>
        public bool SelfCommitted { get; init; }

        /// <summary>
        /// A cycle (<see cref="CycleApplier"/>): each member's own result, in path order. A cycle refused before anything ran
        /// because one member's plan has problems carries just that member's (its <see cref="Cause"/> is Content).
        /// </summary>
        public IReadOnlyList<(string Path, ManagedApplyResult Result)>? Members { get; init; }

        /// <summary>A cycle that ran and failed: what it left behind (<see cref="CycleOutcome"/>). Null for anything else.</summary>
        public CycleOutcome? Cycle { get; init; }
    }

    /// <summary>
    /// Apply in review for a managed definition file (<see cref="IManagedDefinition"/>), the same for every type:
    /// plans the change again from the files and the database as they are now, checks nobody saved the definition
    /// since it was synced, runs the %Metadata program in App Designer (committed only if every step returned OK),
    /// adds a new definition to the open project, then reads the definition back so the change settles as Done.
    /// Only a file the agent submitted as it is now (or the developer holds) is applied: checked again here, since review's
    /// own check may be a moment old, and only as the content review showed (<see cref="ReviewPin"/>): a file the agent
    /// changed and submitted again since isn't applied until review shows it
    /// (<see cref="SubmissionGate.RefuseUnlessSubmitted(CodeAssistSession, string, string?, ReviewPin)"/>).
    /// </summary>
    public static class ManagedApplier
    {
        /// <summary>
        /// Runs off the UI thread. Doesn't open the applied definition: the developer opens it from review when they want to
        /// (<see cref="ReviewOpen"/>). An open record, page, component or menu holds its PeopleCode
        /// (<see cref="OpenEditors.IsOpenIn"/>), so opening it would make a program on it that a later Apply saves wait on the editor.
        /// <paramref name="reviewed"/>: the content the developer confirmed, when the item was planned again since (a later
        /// round of one Apply); else the item's own stamp. The plan built here isn't compared with the one the developer
        /// confirmed: by now earlier changes of the same Apply may have changed the database (the first class of a new
        /// package created it), so that is checked once, before the first of them runs (<see cref="Preflight"/>).
        /// </summary>
        public static async Task<ManagedApplyResult> ApplyAsync(CodeAssistSession session, ReviewItem item, ReviewPin? reviewed = null)
        {
            reviewed ??= item.Reviewed;
            var dataManager = session.AppDesigner.DataManager;
            if (dataManager?.IsConnected != true)
                return new ManagedApplyResult(false, "No database connection. Connect, then apply again.");
            var proxy = MetadataRunner.GetProxy(session.AppDesigner, out string failure);
            if (proxy == null) return new ManagedApplyResult(false, failure);

            ManagedPlan? plan;
            RunOutcome first;
            RunOutcome? second = null;
            await session.ResyncLock.WaitAsync().ConfigureAwait(false);
            try
            {
                string? gateDisplay = item.Managed?.Display;
                if (SubmissionGate.RefuseUnlessSubmitted(session, item.Path, gateDisplay, reviewed) is { } notSubmitted)
                    return new ManagedApplyResult(false, notSubmitted);
                plan = ManagedDefinitions.Plan(session, item.File, dataManager);
                // Again now the plan has read the file: what it applies is then what was submitted, not an edit made in between.
                if (SubmissionGate.RefuseUnlessSubmitted(session, item.Path, plan?.Display ?? gateDisplay, reviewed) is { } changedMeanwhile)
                    return new ManagedApplyResult(false, changedMeanwhile);
                if (plan == null) return new ManagedApplyResult(false, $"AppRefiner can't apply {item.Path}.");
                // So must the other files whose content the plan saves (a view's view.sql): read by the plan, checked after it.
                if (SubmissionGate.RefuseUnlessContentSubmitted(session, plan.Display, plan.ContentFiles, reviewed) is { } contentNotSubmitted)
                    return new ManagedApplyResult(false, contentNotSubmitted);
                // Problems are in what the agent wrote; a wait alone is for something that isn't there yet (not its fault).
                if (plan.Problems.Count > 0 || plan.Waiting.Count > 0)
                    return new ManagedApplyResult(false, $"{plan.Display} can't be applied: " +
                        string.Join(" ", plan.Problems.Concat(plan.Waiting.Select(w => w.Message))))
                    { Cause = plan.Problems.Count > 0 ? ApplyFailureCause.Content : ApplyFailureCause.Environment };
                if (plan.Program == null)
                    return new ManagedApplyResult(false, $"Nothing in {plan.Display} changes in the database (only keys that aren't applied). Mark it done or reject it.");

                if (plan.Action != ManagedAction.Create && StaleMessage(session, item, dataManager, plan.Display, out _) is { } stale)
                    return new ManagedApplyResult(false, stale);

                if (OpenEditorMessage(plan, OpenEditors.Read(session.AppDesigner)) is { } openEditor)
                    return new ManagedApplyResult(false, openEditor);

                first = Run(session.AppDesigner, proxy, plan, plan.Program, item.Path, "");
                // A new class: the package and class are committed first, then its code is saved in its own run.
                if (first.Ok && plan.SecondProgram != null)
                {
                    try
                    {
                        second = Run(session.AppDesigner, proxy, plan, plan.SecondProgram, item.Path, " (save)");
                    }
                    catch (Exception ex)
                    {
                        // Run 1 is committed: say the class was created rather than lose that with the exception.
                        Debug.LogException(ex, $"CodeAssist: saving the code of {item.Path} after creating its class failed");
                        second = new RunOutcome(false, $"running the save failed ({ex.Message})", ex.Message);
                    }
                }
            }
            finally
            {
                session.ResyncLock.Release();
            }

            string log = CombinedLog(first, second);
            if (Outcome(plan.Display, first, second, plan.SecondProgram != null) is { } failed)
                return SelfCommitOutcome(plan.SelfCommits, plan.Display, FailedRun(first, second), failed) with { SubmittedText = plan.SubmittedText };

            // Saved (or deleted) on its own: a stub an interrupted cycle Apply left for it is gone.
            if (plan.SettlesFile) StubJournal.Remove(session.Root, item.Path);

            if (!plan.SettlesFile)
            {
                // Only made what the file goes into (a new class): the file is planned again and applied next.
                return new ManagedApplyResult(true, $"Applied: {plan.Display}. {plan.AfterApply}".Trim(), log);
            }

            var notes = new List<string>();
            if (plan.Action == ManagedAction.Create && plan.SavesProgram is { } created)
                notes.AddRange(await AddProgramToProjectAsync(session, item.Path, plan.Display, created).ConfigureAwait(false));
            else if (plan.Action == ManagedAction.Create && plan.AddsToProject && plan.Type.ItemFor(item.Path) is { } projectItem)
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

            // Settle it like Mark Done: the file becomes what the database now has.
            // The database is saved: a file the agent is writing right now doesn't make that a failed apply; the item is
            // left for the next refresh to settle.
            try
            {
                var settled = await ReviewResolver.MarkDoneAsync(session, item).ConfigureAwait(false);
                if (plan.Action == ManagedAction.Delete) await SettleDeletedSiblingsAsync(session, plan, item.Path).ConfigureAwait(false);
                if (!settled.Resolved) notes.Add($"Reading it back didn't settle it: {settled.Message}");
                if (plan.Related.Count > 0) notes.AddRange(await ReadBackRelatedAsync(session, plan, dataManager).ConfigureAwait(false));
            }
            catch (AgentFileBusyException ex)
            {
                Debug.Log($"CodeAssist: {plan.Display} saved; settling deferred: {ex.Message}");
                notes.Add($"The agent is still writing {Path.GetFileName(ex.FilePath)}; its review state updates on the next refresh.");
            }
            if (plan.AfterApply != null) notes.Add(plan.AfterApply);
            return new ManagedApplyResult(true, $"Applied: {plan.Display}. {string.Join(" ", notes)}".Trim(), log);
        }

        /// <summary>
        /// Null when <paramref name="built"/> (a plan made from the files and the database as they are now) does what the
        /// developer confirmed (<paramref name="confirmed"/>: the <see cref="ManagedPlan.Fingerprint"/> of the plan the
        /// confirmation listed), else why it isn't applied. Null too when nothing was confirmed for it
        /// (<paramref name="confirmed"/> null: a change that follows in a later round, whose plan the confirmation only named).
        /// Only meaningful before the Apply has changed anything: see <see cref="Preflight"/>, its one caller.
        /// </summary>
        public static string? RefuseUnlessConfirmed(ManagedPlan built, string? confirmed)
        {
            if (confirmed == null || built.Fingerprint == confirmed) return null;
            Debug.Log($"CodeAssist: {built.Display} not applied: the plan built at Apply isn't the one that was confirmed.\n" +
                      $"confirmed: {confirmed.Replace('\u001e', '|')}\nbuilt:     {built.Fingerprint.Replace('\u001e', '|')}");
            return WouldDoChanged(built.Display);
        }

        /// <summary>
        /// Why a change whose file is still the reviewed one isn't applied: the plan built from it now isn't the one the
        /// confirmation listed, so the database (or another file the plan reads) moved on since.
        /// </summary>
        public static string WouldDoChanged(string display) =>
            $"What applying {display} would do has changed since you confirmed it: check it again before applying.";

        /// <summary>
        /// The check behind review's own re-planning, made once per Apply: after the confirmation and before the first
        /// change runs, every change whose operations the confirmation listed is planned again, and one whose plan isn't the
        /// confirmed one is refused (its path, with why). It can't be made later: within a round nothing is planned again, so
        /// by the time a change's own Apply builds its plan the earlier ones have changed the database, and plans
        /// legitimately differ (the second class of a new package no longer creates the package; the last class deleted
        /// from one also deletes the package). <paramref name="confirmedPlanOf"/>: the confirmed fingerprint, null for a
        /// change that wasn't listed with its operations (not checked). <paramref name="fileRefusal"/>: why the file itself
        /// can't be applied as reviewed (not submitted any more, or not the reviewed content), which is said instead.
        /// <paramref name="build"/>: the plan now, null when no type applies the file. A plan that can't be built (a busy
        /// file, a failed query) is left to the change's own Apply, which says so.
        /// </summary>
        public static Dictionary<string, string> Preflight(IEnumerable<ReviewItem> items, Func<ReviewItem, string?> confirmedPlanOf,
            Func<ReviewItem, string?> fileRefusal, Func<ReviewItem, ManagedPlan?> build)
        {
            var refused = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (confirmedPlanOf(item) is not { } confirmed) continue;
                try
                {
                    if (fileRefusal(item) is { } moved)
                    {
                        refused[item.Path] = moved;
                        continue;
                    }
                    if (build(item) is { } plan && RefuseUnlessConfirmed(plan, confirmed) is { } changed) refused[item.Path] = changed;
                }
                catch (Exception ex)
                {
                    Debug.Log($"CodeAssist: couldn't plan {item.Path} before applying (left to its own Apply): {ex.Message}");
                }
            }
            return refused;
        }

        /// <summary><see cref="Preflight(IEnumerable{ReviewItem}, Func{ReviewItem, string?}, Func{ReviewItem, string?}, Func{ReviewItem, ManagedPlan?})"/> against the session's files and database. Off the UI thread.</summary>
        public static Dictionary<string, string> Preflight(CodeAssistSession session, IReadOnlyList<ReviewItem> items,
            Func<ReviewItem, string?> confirmedPlanOf, Func<ReviewItem, ReviewPin> reviewedOf)
        {
            var dataManager = session.AppDesigner.DataManager;
            // No database: every Apply says so itself.
            if (dataManager?.IsConnected != true) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            return Preflight(items, confirmedPlanOf,
                item => SubmissionGate.RefuseUnlessSubmitted(session, item.Path, item.Managed?.Display, reviewedOf(item)),
                item => ManagedDefinitions.Plan(session, item.File, dataManager));
        }

        /// <summary>What App Designer opens to show the plan's definition (Open in App Designer), or null (a delete, or a type with nothing to open).</summary>
        public static string? OpenTargetFor(ManagedPlan plan) =>
            plan.Action != ManagedAction.Delete ? plan.Type.OpenTarget(plan.Name) : null;

        /// <summary>
        /// Keys sync started writing after files were first synced: page.yaml <c>style:</c> on a hyperlink and record.yaml
        /// <c>tablespace:</c> on tables (both 2026-12-11).
        /// </summary>
        private static readonly string[] SyncFormatAdditions = { "style", "tablespace" };

        /// <summary>
        /// Whether <paramref name="current"/> (the definition as sync writes it now) differs from <paramref name="baseline"/> (as
        /// it was synced) only by keys sync has started writing since (<see cref="SyncFormatAdditions"/>): every baseline value is
        /// still there and the same. Such a difference may be the newer sync format rather than a database change: the baseline
        /// bytes don't carry the database state, so it can't be re-exported to tell.
        /// </summary>
        public static bool OnlySyncFormatAdditions(string baseline, string current) => SyncFormatKeys(baseline, current) != null;

        /// <summary>
        /// The <see cref="SyncFormatAdditions"/> keys that make up the whole difference, or null when it isn't only those. A
        /// component.yaml synced before its toolbar keys were named (2026-12-11) is first rewritten in the new format
        /// (<see cref="AppRefiner.ProjectSync.Handlers.ComponentSyncHandler.UpgradeOldFormat"/>); then only <c>multi_page_navigation</c> (not in the old format)
        /// may be added, and the keys named are the ones whose format changed.
        /// </summary>
        private static List<string>? SyncFormatKeys(string baseline, string current)
        {
            if (AppRefiner.ProjectSync.Handlers.ComponentSyncHandler.UpgradeOldFormat(baseline) is { } upgraded)
            {
                if (YamlDefaults.FilledIn(upgraded, current) is not { } filled) return null;
                return filled.All(p => p == "multi_page_navigation" || p.StartsWith("multi_page_navigation.", StringComparison.Ordinal))
                    ? AppRefiner.ProjectSync.Handlers.ComponentSyncHandler.ToolbarFormatKeys.ToList()
                    : null;
            }
            if (YamlDefaults.FilledIn(baseline, current) is not { Count: > 0 } added) return null;
            var keys = new List<string>();
            foreach (string path in added)
            {
                string? key = SyncFormatAdditions.FirstOrDefault(k => path == k || path.EndsWith("." + k, StringComparison.Ordinal));
                if (key == null) return null;
                if (!keys.Contains(key)) keys.Add(key);
            }
            return keys;
        }

        /// <summary>The stale-baseline message: a sync format difference (see <see cref="OnlySyncFormatAdditions"/>) says so, naming its keys.</summary>
        public static string StaleText(string display, string? baseline, string? current)
        {
            if (baseline != null && current != null && SyncFormatKeys(baseline, current) is { } keys)
                return $"{display} as AppRefiner syncs it now has keys its synced copy doesn't ({string.Join(", ", keys.Select(k => k + ":"))}): " +
                       "AppRefiner's sync now writes them, or the definition changed in the database. Either way the agent's version is based " +
                       "on the older copy. Ask the agent to get it again (get_definition) and redo the change.";
            return $"{display} was changed in the database since it was synced, so the agent's " +
                   "version is based on an old one. Ask the agent to get it again (get_definition) and redo the change.";
        }

        /// <summary>
        /// The stale-baseline check: a message if the definition changed in the database since it was synced (the agent's
        /// version is based on an old one), else null. <paramref name="database"/> is what the database has now (its file
        /// as sync writes it), or null when there's none or AppRefiner can't tell. Throws on query failures.
        /// </summary>
        internal static string? StaleMessage(CodeAssistSession session, ReviewItem item, Database.IDataManager dataManager, string display, out byte[]? database)
        {
            var (known, current) = ReviewResolver.DatabaseFile(session, item, dataManager);
            database = known ? current : null;
            // AppRefiner's own stub, left by an interrupted cycle Apply: not a change someone made. What it had before the stub counts.
            if (known && current != null && StubJournal.Find(session.Root, item.Path) is { } stub && StubJournal.IsStillStub(stub, ReviewPlanner.Decode(current)))
            {
                database = stub.DatabaseText == null ? null : System.Text.Encoding.UTF8.GetBytes(stub.DatabaseText);
                return null;
            }
            byte[]? baseline = session.Repository.BaselineContent(item.Path);
            if (known && (current == null || baseline == null || !current.AsSpan().SequenceEqual(baseline)))
                return StaleText(display, baseline == null ? null : ReviewPlanner.Decode(baseline), current == null ? null : ReviewPlanner.Decode(current));
            return null;
        }

        /// <summary>
        /// Saving under an open editor would be overwritten or refused: the item was Ready when planned, but the developer
        /// may have opened it since. A message if the plan's program is open now; null if not, or if the open list
        /// couldn't be read (<paramref name="open"/> null: planning checked it).
        /// </summary>
        internal static string? OpenEditorMessage(ManagedPlan plan, IReadOnlyList<OpenDefinition>? open) =>
            plan.SavesProgram is { } saves && open != null && OpenEditors.Holder(saves, open) is { } holder
                ? ReviewItem.OpenEditorReason(plan.Display, holder).Replace("then check again.", "then apply again.")
                : null;

        /// <summary>
        /// The project item of a PeopleCode program (its type and keys), or null for a kind this can't map with
        /// confidence. A project item's keys are the program's key pairs (at most four); an app class's drop the
        /// implicit OnExecute. Record field, page and component (record) programs map; the rest are inserted by hand.
        /// </summary>
        public static LiveProjectItem? ProjectItemForProgram(ProgramKeys program)
        {
            var pairs = program.Pairs.ToList();
            if (pairs.Count == 0) return null;
            int type;
            switch (program.Root)
            {
                case PSCLASSID.APPLICATION_PACKAGE:
                    type = AppPackagePathCompleter.AppPackagePeopleCodeType;
                    pairs = pairs.Where(p => p.Id != PSCLASSID.METHOD).ToList();
                    break;
                case PSCLASSID.RECORD:
                    if (pairs.Any(p => p.Id != PSCLASSID.RECORD && p.Id != PSCLASSID.FIELD && p.Id != PSCLASSID.METHOD)) return null;
                    type = ProjectObjectType.RecordPeopleCode;
                    break;
                case PSCLASSID.PAGE:
                    if (pairs.Any(p => p.Id != PSCLASSID.PAGE && p.Id != PSCLASSID.METHOD)) return null;
                    type = ProjectObjectType.PagePeopleCode;
                    break;
                case PSCLASSID.COMPONENT:
                    if (pairs.Any(p => p.Id != PSCLASSID.COMPONENT && p.Id != PSCLASSID.MARKET && p.Id != PSCLASSID.RECORD && p.Id != PSCLASSID.METHOD)) return null;
                    type = pairs.Any(p => p.Id == PSCLASSID.RECORD) ? ProjectObjectType.ComponentRecordPeopleCode : ProjectObjectType.ComponentPeopleCode;
                    break;
                default:
                    return null;
            }
            if (pairs.Count == 0 || pairs.Count > 4) return null;
            return new LiveProjectItem { ObjectType = type, Keys = pairs.Select(p => new LiveProjectKey((int)p.Id, p.Value)).ToList() };
        }

        /// <summary>
        /// Adds a created PeopleCode program to the open project; for an app class also its package and every parent
        /// package up to the root (root first, skipping any already there: a class without its packages won't import
        /// into another database). No project open is one note, before anything is inserted. A package that fails to
        /// insert is re-checked against a fresh snapshot (the package watcher may have added it); the chain stops at a
        /// package that is still missing.
        /// </summary>
        internal static async Task<List<string>> AddProgramToProjectAsync(CodeAssistSession session, string path, string display, ProgramKeys program)
        {
            var notes = new List<string>();
            bool isClass = AppClassChanges.Supports(program);
            try
            {
                var snap = await SnapshotAsync(session).ConfigureAwait(false);
                if (snap?.Status == LiveProjectStatus.NoProject)
                {
                    notes.Add("No project is open: add it to a project by hand.");
                    return notes;
                }

                // The sync manifest knows only programs sync wrote; one created just now is built from its keys.
                var projectItem = new ProgramPaths(session.Root).ItemFor(path) ?? ProjectItemForProgram(program);
                if (projectItem == null)
                {
                    notes.Add("Couldn't work out its project item: insert it by hand.");
                    return notes;
                }

                var inserted = await session.AppDesigner.RestoreProjectItemAsync(projectItem.ObjectType, projectItem.Keys).ConfigureAwait(false);
                if (!inserted.Succeeded)
                {
                    notes.Add($"Couldn't add it to the project ({inserted.Status} {inserted.Error}): insert it by hand.");
                    return notes;
                }
                if (!isClass)
                {
                    notes.Add("Added to the project (save the project in App Designer).");
                    return notes;
                }
                if (snap == null)
                {
                    notes.Add("Added to the project, but its packages couldn't be checked: add them by hand (save the project in App Designer).");
                    return notes;
                }

                var packages = AppClassChanges.Packages(program);
                foreach (var (packagePath, packageKeys) in AppPackagePathCompleter.MissingPackagesFor(snap, packages))
                {
                    // Our own insert raised a change the package watcher may be acting on: look again before each insert.
                    var fresh = await SnapshotAsync(session).ConfigureAwait(false);
                    if (fresh != null && !AppPackagePathCompleter.MissingPackagesFor(fresh, packages).Any(m => m.Path == packagePath)) continue;

                    var result = await session.AppDesigner.RestoreProjectItemAsync(AppPackagePathCompleter.AppPackageType, packageKeys).ConfigureAwait(false);
                    if (result.Succeeded) continue;

                    var after = await SnapshotAsync(session).ConfigureAwait(false);
                    if (after != null && !AppPackagePathCompleter.MissingPackagesFor(after, packages).Any(m => m.Path == packagePath)) continue;

                    Debug.Log($"CodeAssist: couldn't add package {packagePath} [{LiveProjectKeyText.Format(packageKeys)}]: {result.Status} {result.Error}");
                    notes.Add($"Added to the project, but not package {packagePath} ({result.Status} {result.Error}): add its packages by hand.");
                    return notes;
                }
                notes.Add("Added to the project with its packages (save the project in App Designer).");
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"CodeAssist: adding {display} to the project failed");
                notes.Add($"Couldn't add it to the project ({ex.Message}): insert it by hand.");
            }
            return notes;
        }

        private static async Task<LiveProjectState?> SnapshotAsync(CodeAssistSession session)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var snap = session.AppDesigner.GetLiveProjectState(out string? failure);
                if (snap == null)
                {
                    Debug.Log($"CodeAssist: project snapshot failed - {failure}");
                    return null;
                }
                if (snap.Status != LiveProjectStatus.Busy) return snap.Status == LiveProjectStatus.Ok || snap.Status == LiveProjectStatus.NoProject ? snap : null;
                await Task.Delay(200).ConfigureAwait(false);
            }
            return null;
        }

        /// <summary>
        /// One run of a %Metadata program: committed (every step returned OK), why not, and its log. <paramref name="StepsRan"/>
        /// is false when the run itself failed (compile, execute, time-out), so the log may not say how far it got.
        /// <paramref name="CommitFailed"/>: every step returned OK but the run wasn't committed.
        /// </summary>
        public sealed record RunOutcome(bool Ok, string Why, string Log, bool StepsRan = true, bool CommitFailed = false);

        /// <summary>
        /// What a failed run says about the change: its steps ran and one didn't return OK, so %Metadata refused what the
        /// file asks for (<see cref="ApplyFailureCause.Content"/>). A run that failed at a stage (compile of the generated
        /// program, execute, time-out, proxy) or whose steps all returned OK but that wasn't committed says nothing about it.
        /// </summary>
        public static ApplyFailureCause CauseOf(RunOutcome failedRun) =>
            !failedRun.Ok && failedRun.StepsRan && !failedRun.CommitFailed ? ApplyFailureCause.Content : ApplyFailureCause.Environment;

        /// <summary>The run whose failure the result reports: the first, unless it committed and a second run failed.</summary>
        public static RunOutcome FailedRun(RunOutcome first, RunOutcome? second) => first.Ok && second != null ? second : first;

        /// <summary>
        /// What a self-committing type's program returns for a failure after its save (pages, content references): "ERR: " then
        /// this, then what failed. The save committed, so the database changed even though the run didn't. The kinds emit it from
        /// this constant; <see cref="SelfCommitOutcome"/> reads it back from the run log.
        /// </summary>
        public const string SavedMarker = "saved (the save commits), but";

        /// <summary>
        /// A failed run of a self-committing type (<paramref name="selfCommits"/>), told apart by the program's own output rather
        /// than guessed: a step that returned "ERR: <see cref="SavedMarker"/> ..." saved before it failed, so the result says so
        /// and sets <see cref="ManagedApplyResult.ChangedDatabase"/> and <see cref="ManagedApplyResult.SelfCommitted"/> (review
        /// re-baselines the item). Any other ERR came before the save (the programs check and look up everything first): nothing
        /// changed, the result stands. A run that stopped without step output (<see cref="RunOutcome.StepsRan"/> false) can't say:
        /// not re-baselined (the stale check on the next Apply catches a save), but the message says to check; the same for a run
        /// whose steps all returned OK but that wasn't committed (<see cref="RunOutcome.CommitFailed"/>). Other types and
        /// compile errors come back unchanged.
        /// </summary>
        public static ManagedApplyResult SelfCommitOutcome(bool selfCommits, string display, RunOutcome run, ManagedApplyResult failed)
        {
            if (!selfCommits || failed.Applied || failed.Compile != null) return failed;
            if (SavedThenFailed(run.Log) is { } after)
                return failed with
                {
                    Message = $"{display} was saved (its save commits by itself), but {after}. The database has changed.",
                    ChangedDatabase = true,
                    SelfCommitted = true,
                };
            if (!run.StepsRan || run.CommitFailed)
                return failed with
                {
                    Message = $"{failed.Message} Its save commits by itself, so it may have saved before the run stopped: " +
                              "check it in App Designer before applying again.",
                };
            return failed;
        }

        /// <summary>
        /// What failed after the save, from the first step whose own result (after the ScriptBuilder log line's "(expect OK): ")
        /// is "ERR: <see cref="SavedMarker"/> ...", or null. The marker quoted inside another message doesn't count.
        /// </summary>
        private static string? SavedThenFailed(string log)
        {
            const string Marker = "(expect OK): ERR: " + SavedMarker;
            foreach (string line in log.Split('\n'))
            {
                int at = line.IndexOf(Marker, StringComparison.Ordinal);
                if (at < 0) continue;
                string rest = line[(at + Marker.Length)..].Trim().TrimEnd('.');
                return rest.Length > 0 ? rest : "a step after it failed";
            }
            return null;
        }

        private static RunOutcome Run(AppDesignerProcess appDesigner, SqlProxy proxy, ManagedPlan plan, string program, string path, string what) =>
            RunProgram(appDesigner, proxy, plan, program, path, what, $"{plan.Action} {plan.Display}");

        /// <summary>
        /// One <c>ExecPeopleCode</c> of a %Metadata program of <paramref name="plan"/> (its own, or one made for it: a cycle's
        /// stub, save or restore), committed only if every step returned OK (plus patch mode for application package saves),
        /// logged as "apply {path}{what} ({action})". The caller holds <c>session.ResyncLock</c>.
        /// Every managed write goes through here, so this is where AppRefiner forgets what it cached about the plan's
        /// definition (<see cref="ManagedWriteCaches.AfterManagedWrite(AppDesignerProcess, ManagedPlan)"/>): after the run,
        /// whatever came of it (a failed or thrown run may still have committed).
        /// </summary>
        internal static RunOutcome RunProgram(AppDesignerProcess appDesigner, SqlProxy proxy, ManagedPlan plan, string program, string path, string what, string action)
        {
            try
            {
                return RunProgramCore(proxy, program, plan.PatchMode, path, what, action);
            }
            finally
            {
                ManagedWriteCaches.AfterManagedWrite(appDesigner, plan);
            }
        }

        private static RunOutcome RunProgramCore(SqlProxy proxy, string program, bool patchMode, string path, string what, string action)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = proxy.ExecPeopleCode(program,
                PeopleCodeRunFlags.CommitOnOk | (patchMode ? PeopleCodeRunFlags.PatchMode : PeopleCodeRunFlags.None));
            Debug.Log($"CodeAssist: apply {path}{what} ({action}): status={result.Status} stage={result.Stage} " +
                      $"evalRc={result.EvalRc} committed={result.Committed} in {sw.ElapsedMilliseconds} ms");
            if (result.Stage == PeopleCodeRunStage.Compile) Debug.Log($"CodeAssist: {path}{what} program:\n{program}");
            string log = result.ResultText.Replace("\r\n", "\n").Trim();
            if (result.Message.Length > 0) log += (log.Length > 0 ? "\n" : "") + result.Message;
            Debug.Log($"CodeAssist: apply {path}{what} log:\n{log}");
            bool ok = result.ResultIsOk && result.WasCommitted;
            bool commitFailed = result.Succeeded && result.ResultIsOk && !result.WasCommitted;
            string why = ok ? "" : !result.Succeeded ? $"the run failed at {result.Stage} ({result.Status})"
                : commitFailed ? "every step returned OK, but the run wasn't committed"
                : "a step didn't return OK, so nothing was saved (rolled back)";
            return new RunOutcome(ok, why, log, result.Succeeded, commitFailed);
        }

        /// <summary>Both runs' logs (one run: just its log).</summary>
        public static string CombinedLog(RunOutcome first, RunOutcome? second) =>
            second == null ? first.Log : $"Run 1 (create the class):\n{first.Log}\n\nRun 2 (save the code):\n{second.Log}";

        /// <summary>
        /// What the runs add up to: null when everything committed, else the not-applied result. A compile error is read
        /// from the save run's log (the second run when there are two, else the only one); with two runs, a failed save
        /// after the class was created says so (the item comes back as an edit of an existing class).
        /// </summary>
        public static ManagedApplyResult? Outcome(string display, RunOutcome first, RunOutcome? second, bool twoRuns)
        {
            string log = CombinedLog(first, second);
            var save = twoRuns ? second : first;
            if (save != null && PeopleCodeSave.ParseCompileError(save.Log) is { } compile)
                return new ManagedApplyResult(false, $"{display} doesn't compile: {compile.Message}. It's in the editor to fix.", log)
                    { Compile = compile, ChangedDatabase = twoRuns };
            if (!twoRuns && !first.Ok && PeopleCodeSave.IsAlreadyExists(first.Log))
                return new ManagedApplyResult(false, $"{display} not applied: it already exists in the database (created since review checked it). " +
                    "Get it (get_definition) and edit that instead.", log);
            if (!first.Ok) return new ManagedApplyResult(false, $"{display} not applied: {first.Why}.", log) { Cause = CauseOf(first) };
            if (twoRuns && second is { Ok: false })
                return new ManagedApplyResult(false, $"{display} not applied: {second.Why}. The class was created, but its code wasn't saved: " +
                    "apply it again (it's now a change to an existing class).", log) { ChangedDatabase = true, Cause = CauseOf(second) };
            return null;
        }

        /// <summary>Re-reads the other files the Apply changed (read-only keys), keeping the agent's own changes.</summary>
        private static async Task<List<string>> ReadBackRelatedAsync(CodeAssistSession session, ManagedPlan plan, Database.IDataManager dataManager)
        {
            var notes = new List<string>();
            var present = plan.Related.Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(p => !AgentFiles.IsTempFile(p) && File.Exists(ProjectSync.SyncPaths.Absolute(session.Root, p))).ToList();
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
        /// Whether an agent-deleted <paramref name="candidate"/> goes with the applied delete of <paramref name="path"/>: a file in
        /// the same folder that isn't another definition of the kind, except for SQL objects (all in <c>sql/</c>), where only the
        /// deleted object's own variant files do, and a removed variant takes no other file; and content references, which take
        /// only their own files (not the other crefs, subfolders or _folder.yaml of their folder); and portal folders, which take none.
        /// </summary>
        public static bool SettlesWithDelete(ManagedPlan plan, string path, string candidate)
        {
            if (candidate.Equals(path, StringComparison.OrdinalIgnoreCase)) return false;
            if (plan.Type is SqlObjectChanges)
            {
                var deleted = SqlObjectChanges.Parse(path, out _);
                var other = SqlObjectChanges.Parse(candidate, out _);
                return deleted is { IsBase: true } && other != null && other.Name == deleted.Name && plan.Type.Owns(candidate);
            }
            string folder = path[..(path.LastIndexOf('/') + 1)];
            if (!candidate.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) return false;
            // A folder is deleted only once it is empty: its directory's other files are its children's, settled by their own applies.
            if (plan.Type is PortalFolderChanges) return false;
            if (plan.Type is ContentReferenceChanges)
            {
                // Content references share their folder with other crefs, subfolders and _folder.yaml: only the cref's own files.
                string rest = candidate[folder.Length..];
                string stem = path[folder.Length..^".yaml".Length];
                return !rest.Contains('/') && rest.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase) && !plan.Type.Owns(candidate);
            }
            // Flat folders (permission_lists/, fields/, ...) hold other definitions of the kind: those aren't this one's.
            return !(plan.Type.ItemFor(candidate) is { } candidateItem && plan.Type.ItemFor(path) is { } mine && !SameItem(candidateItem, mine));
        }

        private static bool SameItem(LiveProjectItem a, LiveProjectItem b) =>
            a.ObjectType == b.ObjectType && a.Keys.Count == b.Keys.Count &&
            a.Keys.Zip(b.Keys).All(k => k.First.ClassId == k.Second.ClassId && string.Equals(k.First.Value?.Trim(), k.Second.Value?.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// After a delete: the definition's other files the agent deleted too (a view's view.sql) are gone from the database
        /// as well. With <paramref name="removeFolder"/> (a record), files the agent left there (its PeopleCode) went with it:
        /// they're removed first, so they settle the same way.
        /// </summary>
        private static async Task SettleDeletedSiblingsAsync(CodeAssistSession session, ManagedPlan plan, string path)
        {
            bool removeFolder = plan.RemovesFolder;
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
                .Where(c => c.Change == FileChange.Deleted && SettlesWithDelete(plan, path, c.Path))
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
