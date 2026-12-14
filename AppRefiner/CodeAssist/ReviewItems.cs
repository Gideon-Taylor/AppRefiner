using AppRefiner.Database;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.References;
using System.Text;

namespace AppRefiner.CodeAssist
{
    /// <summary>How a changed file is reviewed.</summary>
    public enum ReviewCategory
    {
        /// <summary>Editor-backed code (PeopleCode): accepted into an App Designer editor, unsaved.</summary>
        Code,
        /// <summary>Definition YAML: made in App Designer by hand, or applied through %Metadata for managed types (<see cref="ReviewItem.Managed"/>).</summary>
        Definition,
        /// <summary>Notes and anything else the agent wrote.</summary>
        Other,
    }

    /// <summary>Whether a code change can be accepted into App Designer now.</summary>
    public enum Readiness
    {
        Ready,
        /// <summary>Can be accepted, but something looks off (syntax errors, refers to definitions that don't exist yet).</summary>
        ReadyWithWarnings,
        /// <summary>What it goes into doesn't exist yet (record, field, class...): create that first, then check again.</summary>
        Waiting,
        /// <summary>Can't be applied automatically (deleted program, App Engine PeopleCode): do it by hand, then mark it done.</summary>
        Manual,
        /// <summary>Not code: look at it, make the change by hand if it calls for one, then mark it done.</summary>
        Review,
    }

    public sealed class ReviewItem
    {
        public ReviewItem(ChangedFile file, ReviewCategory category)
        {
            File = file;
            Category = category;
        }

        public ChangedFile File { get; }

        public string Path => File.Path;

        public ReviewCategory Category { get; }

        public ProgramKeys? Program { get; init; }

        /// <summary>A view or App Engine SQL or style sheet change, applied into its editor like a program (SQL objects and HTML are managed).</summary>
        public TextDefinition? TextDefinition { get; init; }

        /// <summary>A definition file AppRefiner applies itself (record.yaml...): what Apply would do.</summary>
        public AppRefiner.CodeAssist.Managed.ManagedPlan? Managed { get; set; }

        /// <summary>The editor the change goes into, if it's editor-backed.</summary>
        public IEditorTarget? Target => (IEditorTarget?)Program ?? TextDefinition;

        /// <summary>From .refs/: a definition that isn't in the project.</summary>
        public bool IsReference { get; init; }

        public Readiness Readiness { get; set; } = Readiness.Review;

        /// <summary>Waiting only because the program is open in an App Designer editor (close it, check again). Review-only: never part of <see cref="Managed"/>'s plan.</summary>
        public bool WaitingOnEditor { get; set; }

        /// <summary>The program is open in an App Designer editor (whatever else it's waiting on). Review-only, like <see cref="WaitingOnEditor"/>.</summary>
        public bool OpenInEditor { get; set; }

        /// <summary>
        /// Why a change open in an App Designer editor waits. <paramref name="holder"/>: the open definition that holds it
        /// (<see cref="OpenEditors.Holder"/>); when that's its record, page, component or menu rather than the program itself,
        /// the reason names it, so the developer closes that (not the program, which isn't open).
        /// </summary>
        public static string OpenEditorReason(string display, LiveProject.OpenDefinition? holder = null)
        {
            var keys = holder?.Keys.TakeWhile(k => k.ClassId != 0).ToList();
            string? kind = keys is { Count: > 0 } ? keys[0].ClassId switch
            {
                (int)Database.PSCLASSID.RECORD => "record",
                (int)Database.PSCLASSID.PAGE => "page",
                (int)Database.PSCLASSID.COMPONENT => "component",
                (int)Database.PSCLASSID.MENU => "menu",
                _ => null,
            } : null;
            // The definition itself, not a PeopleCode editor on it (that reports the event: METHOD).
            if (kind != null && keys!.Any(k => !string.IsNullOrWhiteSpace(k.Value)) && !keys!.Any(k => k.ClassId == (int)Database.PSCLASSID.METHOD))
            {
                string name = string.Join(".", keys.Where(k => !string.IsNullOrWhiteSpace(k.Value)).Select(k => k.Value.Trim()));
                return $"{char.ToUpperInvariant(kind[0])}{kind[1..]} {name} is open in App Designer, and an open {kind} holds its PeopleCode, " +
                       $"so {display} can't be saved under it. Close the {kind} there (save or discard your edits first), then check again.";
            }
            return $"{display} is open in App Designer. Close it there (save or discard your edits first), then check again.";
        }

        /// <summary>The agent still had the file open when it was planned: review plans it again on the next refresh.</summary>
        public bool BeingWritten { get; set; }

        /// <summary>
        /// Planning it threw (not because the file was busy): it has no program and no plan, so no check ran on it.
        /// <see cref="PlanError"/> says why.
        /// </summary>
        public bool PlanFailed { get; set; }

        /// <summary>What planning it threw (<see cref="PlanFailed"/>), else null.</summary>
        public string? PlanError { get; set; }

        /// <summary>Pending, applied into App Designer, or done (see <see cref="ReviewState"/>).</summary>
        public ReviewStatus Status { get; set; }

        /// <summary>Why it's waiting or manual.</summary>
        public string? Reason { get; set; }

        public List<string> Warnings { get; } = new();

        /// <summary>Notes that aren't problems ("new program: ...").</summary>
        public List<string> Notes { get; } = new();

        /// <summary>
        /// Whether the agent submitted the file as it is now (<see cref="SubmissionGate"/>). Stamped by
        /// <see cref="ReviewPlanner.Plan"/> and kept current by <see cref="ReviewPlanner.Restamp"/>, like the three members after it.
        /// </summary>
        public Submission Submission { get; set; }

        /// <summary>What the agent last said it's doing with the file (report_progress), if anything.</summary>
        public (string Note, DateTime AtUtc)? ProgressNote { get; set; }

        /// <summary>Why the file was last sent back to the agent, when its newest ticket entry is a returned one.</summary>
        public string? ReturnedDetail { get; set; }

        /// <summary>The developer's hold on the file (they're fixing it), if any.</summary>
        public SessionLedger.Hold? Hold { get; set; }

        /// <summary>
        /// The developer holds the file, but it isn't the content they took any more (<see cref="SessionLedger.Hold.Sha256"/>),
        /// and no ticket vouches for it as it is now: listed as the agent working on it, and not applied until the developer
        /// takes it as it is now (Fix It Myself) or treats it as submitted. The agent can't submit a file the developer holds.
        /// </summary>
        public bool HoldChanged => Hold is { HandedOffByAgent: false } && Submission is Submission.NotSubmitted or Submission.ChangedSinceSubmit;

        /// <summary>
        /// The content review showed of this change: the file's hash when it was last stamped (and its plan's content files'),
        /// which Apply compares the files with (<see cref="ReviewPin"/>). A file the agent changed and submitted again in
        /// between isn't applied until it is stamped again, which is when review shows it.
        /// </summary>
        public ReviewPin Reviewed { get; set; } = ReviewPin.None;

        /// <summary>
        /// The file (or one whose content its plan saves) isn't the content this item was planned from any more: what it
        /// shows (the plan's operations, its readiness and warnings) describes an older file. It isn't applied
        /// (<see cref="CanApply"/>) until review plans it again, which it does by itself once the change is submitted or
        /// held (<see cref="ReviewPlanner.NeedsReplan"/>). Set when a stamp moves <see cref="Reviewed"/>
        /// (<see cref="ReviewPlanner.ApplyStamps"/>), or when the file changed while it was being planned.
        /// </summary>
        public bool PlanStale { get; set; }

        /// <summary>Stamped at least once (<see cref="ReviewPlanner.ApplyStamps"/>): from then on a stamp that differs is the file moving on.</summary>
        internal bool Stamped { get; set; }

        /// <summary>What a stale plan's details say (<see cref="PlanStale"/>): seen only if planning it again failed, or hasn't run yet.</summary>
        public const string PlanStaleText = "The file changed since it was checked, so what's above describes an older version: Check Again before applying.";

        /// <summary>
        /// The first change this one needs that is in review but that the agent hasn't submitted: a file whose content its
        /// Apply saves too (<c>Managed.ContentFiles</c>: a view's view.sql), else one it waits on
        /// (<c>Managed.Waiting[i].SatisfiedBy</c>). It can't be applied, or follow, until that is submitted.
        /// </summary>
        public string? WaitsOnUnsubmitted { get; set; }

        /// <summary>
        /// Ready as a cycle (<see cref="ApplyOrder.MarkCycles"/>), but Waiting because a member isn't submitted: Ready again
        /// once every member is (<see cref="ReviewPlanner.Restamp"/>).
        /// </summary>
        internal bool CycleWaitsOnSubmission { get; set; }

        /// <summary>Submitted by the agent as it is now, or held by the developer as the content they took: the only changes review applies.</summary>
        public bool IsSubmitted => SubmissionGate.Allows(Submission);

        /// <summary>Can be put into App Designer (again, if already applied).</summary>
        public bool CanApply => ReadyToApply && IsSubmitted && WaitsOnUnsubmitted == null && !PlanStale;

        /// <summary>
        /// Something Apply would put into App Designer as far as the database goes, whether or not the agent has submitted
        /// it: what Mark Done asks about before settling it unapplied.
        /// </summary>
        public bool ReadyToApply => (Category == ReviewCategory.Code || Managed != null) && Status != ReviewStatus.Done &&
                                    (Readiness == Readiness.Ready || Readiness == Readiness.ReadyWithWarnings);

        /// <summary>
        /// Something to read, not to apply: a note under .docs/ (which needs no submitting), or another file that is no
        /// definition and no code once the agent has submitted it. Mark Done settles it.
        /// </summary>
        public bool IsToRead => Status == ReviewStatus.Pending && Category == ReviewCategory.Other && Readiness == Readiness.Review && !PlanFailed &&
                                (Submission == Submission.Submitted || Path.Replace('\\', '/').StartsWith(SyncPaths.NotesDir + "/", StringComparison.OrdinalIgnoreCase));

        public string StatusText => Status switch
        {
            // In App Designer's editor, not saved. "Applied" is what review's history rows read: settled this session.
            ReviewStatus.Applied => "In editor, unsaved",
            ReviewStatus.Done => "Done",
            _ when IsToRead => "To read",
            _ => Submission switch
            {
                Submission.Held => "You're fixing this",
                Submission.Returned => "Sent back",
                Submission.NotSubmitted or Submission.ChangedSinceSubmit =>
                    ProgressNote is { } progress && Shorten(progress.Note) is { Length: > 0 } note ? "Agent working: " + note : "Agent working…",
                // Would read Ready, but it was planned from an older version of the file: review is about to plan it again.
                _ when PlanStale && WaitsOnUnsubmitted == null && Readiness is Readiness.Ready or Readiness.ReadyWithWarnings => "Changed: checking",
                // Ready itself, but a file it's applied with isn't submitted. (Review and By hand aren't applied: they keep their text.)
                _ => WaitsOnUnsubmitted != null && Readiness is not (Readiness.Review or Readiness.Manual) ? "Waiting" : ReadinessText,
            },
        };

        private const int NoteLength = 40;

        /// <summary>One line, at most <see cref="NoteLength"/> characters (the last an ellipsis when it was cut).</summary>
        private static string Shorten(string note)
        {
            note = string.Join(" ", note.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return note.Length <= NoteLength ? note : note[..(NoteLength - 1)].TrimEnd() + "…";
        }

        public string ReadinessText => Readiness switch
        {
            Readiness.Ready => "Ready",
            Readiness.ReadyWithWarnings => $"Ready, {Warnings.Count} warning{(Warnings.Count == 1 ? "" : "s")}",
            Readiness.Waiting => "Waiting",
            Readiness.Manual => "By hand",
            _ => "Review",
        };

        public string Details()
        {
            var sb = new StringBuilder();
            if (Program != null) sb.AppendLine($"Program: {Program.Display}{(IsReference ? " (not in the project)" : "")}");
            if (TextDefinition != null) sb.AppendLine($"Definition: {TextDefinition.Display}");
            if (Managed != null)
            {
                sb.AppendLine($"{Managed.Display}: Apply makes this change in the database (%Metadata), then reads it back.");
                foreach (var p in Managed.Problems) sb.AppendLine("Can't apply: " + p);
                foreach (var w in Managed.Waiting) sb.AppendLine("Waiting: " + w.Message);
                if (Managed.Operations.Count > 0) sb.AppendLine("Apply will:");
                foreach (var o in Managed.Operations) sb.AppendLine("  - " + o);
                if (Managed.AfterApply != null) sb.AppendLine("Afterwards: " + Managed.AfterApply);
            }
            if (Reason != null) sb.AppendLine(Reason);
            if (WaitsOnUnsubmitted != null && IsSubmitted) sb.AppendLine($"Waiting: the agent is still working on {WaitsOnUnsubmitted}. It can be applied once the agent submits that.");
            if (PlanStale) sb.AppendLine(PlanStaleText);
            foreach (var w in Warnings) sb.AppendLine("Warning: " + w);
            foreach (var n in Notes) sb.AppendLine(n);
            return sb.ToString().TrimEnd();
        }
    }

    /// <summary>
    /// Turns the files the agent changed into review items and works out, from the database, whether
    /// each code change can go into App Designer now. Recomputed every time review opens or refreshes,
    /// so creating the record a waiting change needs and checking again moves it to ready.
    /// </summary>
    public static class ReviewPlanner
    {
        private const int MaxReferenceChecks = 25;

        public static List<ReviewItem> Plan(CodeAssistSession session, IReadOnlyList<ChangedFile> changes) =>
            Plan(session, changes, session.AppDesigner?.DataManager);

        /// <summary><see cref="Plan(CodeAssistSession, IReadOnlyList{ChangedFile})"/> against this database (the session's own, unless a test brings one).</summary>
        public static List<ReviewItem> Plan(CodeAssistSession session, IReadOnlyList<ChangedFile> changes, IDataManager? dataManager)
        {
            var paths = new ProgramPaths(session.Root);
            var state = ReviewState.Load(session.Root);
            var items = new List<ReviewItem>();
            var open = new Lazy<IReadOnlyList<AppRefiner.LiveProject.OpenDefinition>?>(() => OpenEditors.Read(session.AppDesigner));
            var changed = new HashSet<string>(changes.Select(c => c.Path), StringComparer.OrdinalIgnoreCase);
            // Before any file is read for its plan: a file written while it's planned gets a plan older than its stamp.
            var before = HashesBeforePlanning(session, changes);
            // Each database program read once for the whole pass (declared functions, the programs that declare them).
            using var pass = CodeAssist.Managed.DeclaredFunctions.Pass();
            var stubs = CodeAssist.Managed.StubJournal.Load(session.Root);
            foreach (var change in changes)
            {
                ReviewItem item;
                try
                {
                    item = PlanOne(session, paths, dataManager, change, open, changed);
                    item.Status = state.StatusOf(session.Root, change.Path);
                    // An interrupted cycle Apply left this program as a stub in the database.
                    if (stubs.FirstOrDefault(s => string.Equals(s.Path, change.Path, StringComparison.OrdinalIgnoreCase)) is { } stub &&
                        item.Program is { } stubbedProgram && dataManager?.IsConnected == true)
                    {
                        // Only while the database still has that stub: an entry someone saved over (or deleted) is stale. A read that
                        // failed says nothing: the entry stays for the next refresh.
                        var stubState = CodeAssist.Managed.StubJournal.Check(stub, CodeAssist.Managed.DeclaredFunctions.ReadProgram(dataManager, stubbedProgram));
                        if (stubState == CodeAssist.Managed.StubJournal.StubState.Stub)
                        {
                            item.Warnings.Add(CodeAssist.Managed.StubJournal.Warning(stub));
                            if (item.Readiness == Readiness.Ready) item.Readiness = Readiness.ReadyWithWarnings;
                        }
                        else if (stubState == CodeAssist.Managed.StubJournal.StubState.Stale) CodeAssist.Managed.StubJournal.Remove(session.Root, change.Path);
                        else Debug.Log($"CodeAssist: couldn't read {stub.Program} to check its stub journal entry; kept");
                    }
                }
                catch (AgentFileBusyException ex)
                {
                    // The agent is mid-write (it, or a file this one depends on): not an error, check again next refresh.
                    Debug.Log($"CodeAssist: planning {change.Path} deferred: {ex.Message}");
                    item = new ReviewItem(change, ReviewCategory.Other)
                    {
                        Readiness = Readiness.Waiting,
                        BeingWritten = true,
                        Reason = "The agent is still writing this file. It's checked again when it's done.",
                    };
                }
                catch (Exception ex)
                {
                    Debug.Log($"CodeAssist: planning {change.Path} failed: {ex}");
                    item = new ReviewItem(change, ReviewCategory.Other)
                    {
                        PlanFailed = true,
                        PlanError = ex.Message,
                        Reason = $"Couldn't check this change: {ex.Message}",
                    };
                    try { item.Status = state.StatusOf(session.Root, change.Path); }
                    catch (IOException) { }
                }
                items.Add(item);
            }
            // Classes that import each other, programs that declare each other's functions: Ready together once nothing outside the cycle stops them.
            ApplyOrder.MarkCycles(items);
            // Only what the agent submitted can be applied (after the cycles: one with an unsubmitted member waits).
            Restamp(session, items);
            MarkPlansOlderThan(items, before);
            foreach (var stub in stubs.Where(s => !changed.Contains(s.Path)))
                Debug.Log($"CodeAssist: {stub.Path} is still a stub in the database from an interrupted Apply, and isn't among the changes");
            int marks = state.Marks.Count;
            state.Prune(changes.Select(c => c.Path));
            if (state.Marks.Count != marks) state.Save(session.Root);
            return items
                .OrderBy(i => i.Category)
                .ThenBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// Brings each item's submission state up to date (<see cref="ReviewItem.Submission"/>, <see cref="ReviewItem.ProgressNote"/>,
        /// <see cref="ReviewItem.ReturnedDetail"/>, <see cref="ReviewItem.Hold"/>) and what follows from it
        /// (<see cref="ReviewItem.WaitsOnUnsubmitted"/>, a cycle with an unsubmitted member waiting); true if anything changed.
        /// Each item's <see cref="ReviewItem.Reviewed"/> is brought up to date too (the content Apply is pinned to). A pin
        /// that moves (the agent edited the file, or one its plan saves, and submitted it again) leaves the item with a plan
        /// made from the older content: it is marked <see cref="ReviewItem.PlanStale"/>, which counts as a change, and the
        /// caller plans again once it could otherwise be applied (<see cref="NeedsReplan"/>).
        /// Reads the tickets, the session ledger and the files only (no database, no App Designer), so it can run on every
        /// folder change: the agent edits and submits while review is open.
        /// </summary>
        public static bool Restamp(CodeAssistSession session, IReadOnlyList<ReviewItem> items) => ApplyStamps(items, ReadStamps(session, items));

        /// <summary>
        /// Whether any of these was planned from content its file doesn't have any more (<see cref="ReviewItem.PlanStale"/>):
        /// none of those is applied until it's planned again. See <see cref="NeedsReplan"/> for when review does that itself.
        /// </summary>
        public static bool HasStalePlan(IEnumerable<ReviewItem> items) => items.Any(i => i.PlanStale);

        /// <summary>
        /// Whether review should plan again by itself: a stale plan on a change that could otherwise be applied (submitted,
        /// or held). One the agent is still working on is stale too, but can't be applied, and every save of it would plan
        /// the whole list against the database: it waits until it's submitted, which stamps again.
        /// </summary>
        public static bool NeedsReplan(IEnumerable<ReviewItem> items) => items.Any(i => i.PlanStale && i.IsSubmitted);

        /// <summary>
        /// Each changed file's content hash (by normalized path; null for one that can't be read: it's being written),
        /// taken before <see cref="Plan(CodeAssistSession, IReadOnlyList{ChangedFile}, IDataManager?)"/> reads any of them
        /// for its plan. See <see cref="MarkPlansOlderThan"/>.
        /// </summary>
        public static IReadOnlyDictionary<string, string?> HashesBeforePlanning(CodeAssistSession session, IReadOnlyList<ChangedFile> changes)
        {
            var hashes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var change in changes)
            {
                string? hash = null;
                try { hash = ReviewState.HashOf(session.Root, change.Path); }
                catch (Exception ex) { Debug.Log($"CodeAssist: {change.Path} has no hash from before planning: {ex.Message}"); }
                hashes[TicketStore.NormalizePath(change.Path)] = hash;
            }
            return hashes;
        }

        /// <summary>
        /// Marks the items whose plan may be older than their stamp (<see cref="ReviewItem.PlanStale"/>): the file, or a
        /// changed file its plan saves, wasn't the stamped content before planning began (<paramref name="before"/>:
        /// <see cref="HashesBeforePlanning"/>), so it was written while the plan was being made. The stamp is the new
        /// content's; no later restamp would see it move. One that couldn't be read then but could be stamped counts as
        /// written. One whose stamp has no hash (it couldn't be read for the stamp) is left: the next stamp that reads it is
        /// a move, and marks it. A content file that isn't among the changes is what was synced: nothing of the agent's to compare.
        /// </summary>
        public static void MarkPlansOlderThan(IReadOnlyList<ReviewItem> items, IReadOnlyDictionary<string, string?> before)
        {
            foreach (var item in items)
            {
                if (item.PlanStale) continue;
                before.TryGetValue(TicketStore.NormalizePath(item.Path), out string? own);
                bool moved = item.Reviewed.Sha256 != null && own != item.Reviewed.Sha256 ||
                             item.Reviewed.Content.Any(c => before.TryGetValue(c.Key, out string? was) && was != c.Value);
                if (!moved) continue;
                item.PlanStale = true;
                Debug.Log($"CodeAssist: {item.Path} was written while it was being planned: planned again on the next refresh");
            }
        }

        /// <summary>
        /// The first file <paramref name="item"/> needs submitted that is among <paramref name="byPath"/> and isn't: one whose
        /// content its plan saves, else one it waits on.
        /// </summary>
        private static string? UnsubmittedNeed(ReviewItem item, IReadOnlyDictionary<string, ReviewItem> byPath)
        {
            if (item.Managed is not { } plan) return null;
            return plan.ContentFiles.Concat(plan.Waiting.Select(w => w.SatisfiedBy))
                .FirstOrDefault(s => s != null && byPath.TryGetValue(TicketStore.NormalizePath(s), out var other) && other != item && !other.IsSubmitted);
        }

        /// <summary>What <see cref="Restamp"/> stamps on one item.</summary>
        public sealed record SubmissionStamp(Submission Submission, (string Note, DateTime AtUtc)? ProgressNote, string? ReturnedDetail, SessionLedger.Hold? Hold,
            ReviewPin Reviewed);

        /// <summary>
        /// The reading half of <see cref="Restamp"/> (file hashes: off the UI thread), each item with its stamp; it changes
        /// nothing, so the items can be on screen meanwhile. <paramref name="items"/> must not change during the call: pass a
        /// copy of a list that can (review's own, which Reject removes from).
        /// </summary>
        public static IReadOnlyList<(ReviewItem Item, SubmissionStamp Stamp)> ReadStamps(CodeAssistSession session, IReadOnlyList<ReviewItem> items)
        {
            var stamps = new List<(ReviewItem, SubmissionStamp)>(items.Count);
            foreach (var item in items)
            {
                Submission submission;
                // The hash the state was worked out from: what Apply is pinned to.
                string? hash = null;
                try { submission = SubmissionGate.Evaluate(session, item.Path, out hash); }
                catch (Exception ex)
                {
                    // Unreadable for some other reason: nothing vouches for it, so it isn't applied.
                    Debug.Log($"CodeAssist: couldn't check whether {item.Path} is submitted: {ex.Message}");
                    submission = Submission.NotSubmitted;
                    hash = null;
                }
                var reviewed = ReviewPin.Read(session.Root, hash, item.Managed?.ContentFiles);
                string? returned = session.Tickets.LatestFor(item.Path) is { } latest && latest.File.Outcome == TicketOutcome.Returned
                    ? latest.File.Detail ?? string.Empty
                    : null;
                stamps.Add((item, new SubmissionStamp(submission, session.Ledger.ProgressFor(item.Path), returned, session.Ledger.HoldFor(item.Path), reviewed)));
            }
            return stamps;
        }

        /// <summary>
        /// The writing half of <see cref="Restamp"/>. Each stamp goes to the item it was read for, if that is still among
        /// <paramref name="items"/> (one rejected since is skipped; an item without a stamp keeps what it had).
        /// </summary>
        public static bool ApplyStamps(IReadOnlyList<ReviewItem> items, IReadOnlyList<(ReviewItem Item, SubmissionStamp Stamp)> stamps)
        {
            bool changed = false;
            var present = new HashSet<ReviewItem>(items);
            foreach (var (item, stamp) in stamps)
            {
                if (!present.Contains(item)) continue;
                // Always the newest: what Apply compares the file with. Moved (not an item's first stamp, which comes with
                // its plan): the plan is the older content's, so the item isn't applied until it's planned again.
                if (item.Stamped && !item.Reviewed.SameAs(stamp.Reviewed) && !item.PlanStale)
                {
                    item.PlanStale = true;
                    changed = true;
                    Debug.Log($"CodeAssist: {item.Path} changed since it was planned (its reviewed content moved): to be planned again");
                }
                item.Reviewed = stamp.Reviewed;
                item.Stamped = true;
                if (item.Submission == stamp.Submission && item.ProgressNote == stamp.ProgressNote &&
                    item.ReturnedDetail == stamp.ReturnedDetail && item.Hold == stamp.Hold) continue;
                item.Submission = stamp.Submission;
                item.ProgressNote = stamp.ProgressNote;
                item.ReturnedDetail = stamp.ReturnedDetail;
                item.Hold = stamp.Hold;
                changed = true;
            }

            var byPath = items.GroupBy(i => TicketStore.NormalizePath(i.Path), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                string? waitsOn = UnsubmittedNeed(item, byPath);
                if (!string.Equals(waitsOn, item.WaitsOnUnsubmitted, StringComparison.OrdinalIgnoreCase))
                {
                    item.WaitsOnUnsubmitted = waitsOn;
                    changed = true;
                }

                // A cycle is saved as one unit: every member must be submitted, or none of it goes.
                if (item.Managed is not { CycleWith.Count: > 0 } plan) continue;
                var others = plan.CycleWith.Select(p => byPath.TryGetValue(TicketStore.NormalizePath(p), out var m) ? m : null).Where(m => m != null).Select(m => m!).ToList();
                var working = others.FirstOrDefault(m => !m.IsSubmitted);
                if (working != null || !item.IsSubmitted)
                {
                    string reason = working != null
                        ? $"applied together with {working.Managed?.Name ?? working.Path}, which the agent is still working on"
                        : $"applied together with {string.Join(", ", others.Select(o => o.Managed?.Name ?? o.Path))}, once the agent submits it";
                    if (item.CycleWaitsOnSubmission && item.Readiness == Readiness.Waiting && item.Reason == reason) continue;
                    item.CycleWaitsOnSubmission = true;
                    item.Readiness = Readiness.Waiting;
                    item.Reason = reason;
                    changed = true;
                }
                else if (item.CycleWaitsOnSubmission)
                {
                    item.CycleWaitsOnSubmission = false;
                    item.Readiness = item.Warnings.Count > 0 ? Readiness.ReadyWithWarnings : Readiness.Ready;
                    item.Reason = null;
                    changed = true;
                }
            }
            return changed;
        }

        private static ReviewItem PlanOne(CodeAssistSession session, ProgramPaths paths, IDataManager? dataManager, ChangedFile change,
            Lazy<IReadOnlyList<AppRefiner.LiveProject.OpenDefinition>?> open, ISet<string> changed)
        {
            // The agent's version of another changed file (null when it deleted it).
            string? ReadChanged(string path)
            {
                return AgentFiles.ReadBytes(SyncPaths.Absolute(session.Root, path)) is { } bytes ? Decode(bytes) : null;
            }

            var program = paths.Find(change.Path, out bool isReference);
            if (program == null && TextDefinition.FromPath(change.Path, out string? manual) is { } textDefinition)
                return PlanText(dataManager, change, textDefinition, manual);
            if (program == null && TextDefinition.IsAppEngineSqlPath(change.Path, out _))
            {
                if (dataManager == null)
                    return new ReviewItem(change, ReviewCategory.Code)
                    { Readiness = Readiness.Waiting, Reason = "No database connection, so AppRefiner can't tell which App Engine statement this is." };
                if (TextDefinition.FromAppEnginePath(change.Path, dataManager, out string? why) is { } statement)
                    return PlanText(dataManager, change, statement, null);
                return new ReviewItem(change, ReviewCategory.Code) { Readiness = Readiness.Waiting, Reason = why };
            }
            if (program == null && !isReference && CodeAssist.Managed.ManagedDefinitions.For(change.Path) != null)
                return PlanManaged(session, dataManager, change, open);
            if (program == null)
            {
                var category = change.Path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) && !change.Path.StartsWith(SyncPaths.NotesDir + "/", StringComparison.OrdinalIgnoreCase)
                    ? ReviewCategory.Definition
                    : ReviewCategory.Other;
                var other = new ReviewItem(change, category);
                if (change.Path.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase))
                    other.Reason = "Not a PeopleCode location sync uses, so AppRefiner can't tell which program it is. Copy it by hand.";
                else if (category == ReviewCategory.Definition)
                    other.Reason = "Definition files are for reference: make this change in App Designer, then mark it done.";
                if (DefinitionNameProblem(change.Path) is string problem)
                    other.Warnings.Add(problem + " App Designer can't create it: ask the agent for a shorter name.");
                return other;
            }

            var item = new ReviewItem(change, ReviewCategory.Code) { Program = program, IsReference = isReference };
            if (isReference)
            {
                // The agent guide says .refs/ is read-only context that's never applied.
                item.Readiness = Readiness.Manual;
                item.Reason = "This is in .refs/ (not in the project), which is never applied. Reject it, or add the " +
                              "definition to the project and make the change there.";
                return item;
            }
            if (change.Change == FileChange.Deleted)
            {
                if (CodeAssist.Managed.ProgramDeletion.Supports(program) || CodeAssist.Managed.AppClassChanges.Supports(program))
                {
                    if (dataManager?.IsConnected != true)
                    {
                        item.Readiness = Readiness.Waiting;
                        item.Reason = "No database connection, so AppRefiner can't check this change.";
                        return item;
                    }
                    item.Managed = CodeAssist.Managed.ManagedDefinitions.Plan(session, change, dataManager);
                    if (item.Managed != null)
                    {
                        SetManagedReadiness(item, item.Managed);
                        if (item.Managed.NothingToDo) item.Reason = "The program is already gone from the database. Mark it done.";
                        return item;
                    }
                }
                item.Readiness = Readiness.Manual;
                item.Reason = "The agent deleted this program. Delete it in App Designer by hand and mark it done, or reject to keep it.";
                return item;
            }
            if (program.Root == Database.PSCLASSID.AEAPPLICATIONID)
            {
                item.Readiness = Readiness.Manual;
                item.Reason = "App Engine PeopleCode can't be applied automatically yet. Copy it into App Designer by hand, then mark it done.";
                return item;
            }

            // A name PeopleTools can't hold means the container can never be created: say so instead of "create it".
            var tooLong = program.Pairs.Select(p => NameLimits.TooLong(p.Id, p.Value)).FirstOrDefault(p => p != null);
            if (tooLong != null)
            {
                item.Readiness = Readiness.Manual;
                item.Reason = tooLong + " App Designer can't create it, so this can't be applied. Ask the agent to use a " +
                              "shorter name (in this file's path, the code that refers to it and .docs/changes.md), then reject this one.";
                return item;
            }

            if (dataManager == null)
            {
                item.Readiness = Readiness.Waiting;
                item.Reason = "No database connection, so AppRefiner can't check what this goes into.";
                return item;
            }

            // An app class that doesn't exist yet is created by Apply (PeopleCodeChanges plans it), so only other containers wait here.
            bool planned = CodeAssist.Managed.PeopleCodeChanges.Supports(program);
            string? missing = planned && program.Root == Database.PSCLASSID.APPLICATION_PACKAGE ? null : MissingContainer(dataManager, program);
            if (missing != null)
            {
                // A container the agent's own pending file creates: the save plan waits on that file, so it's applied after it
                // in the same Apply. Anything else waits for the developer, as before.
                var containers = planned ? Containers(dataManager, program, changed.Contains, ReadChanged) : default;
                if (planned && containers.Missing == null && containers.Supplied.Count > 0 &&
                    CodeAssist.Managed.ManagedDefinitions.Plan(session, change, dataManager) is { } waitingPlan)
                {
                    WaitOnContainers(item, waitingPlan, containers.Supplied);
                    CheckCode(dataManager, session, change, ReadText(session, change.Path), item);
                    return item;
                }
                item.Readiness = Readiness.Waiting;
                item.Reason = containers.Missing ?? missing;
                return item;
            }

            string text = ReadText(session, change.Path);
            if (planned && CodeAssist.Managed.ManagedDefinitions.Plan(session, change, dataManager) is { } plan)
            {
                item.Managed = plan;
                SetManagedReadiness(item, plan);
            }
            else item.Readiness = Readiness.Ready;
            CheckCode(dataManager, session, change, text, item);
            if (item.Readiness == Readiness.Ready && item.Warnings.Count > 0) item.Readiness = Readiness.ReadyWithWarnings;

            CheckOpenEditor(item, open.Value);
            return item;
        }

        /// <summary>
        /// Last step of planning a program change: an open editor (the program's own, or its record, page, component or menu)
        /// holds it, so it can't be saved until the developer closes it. Known even when it waits on something else: a class
        /// waiting on its cycle partner becomes Ready later (ApplyOrder.MarkCycles), which checks this. <paramref name="open"/>
        /// null: the open editors couldn't be read (nothing changes).
        /// </summary>
        public static void CheckOpenEditor(ReviewItem item, IReadOnlyList<AppRefiner.LiveProject.OpenDefinition>? open)
        {
            if (item.Program is not { } program) return;
            var holder = open != null ? OpenEditors.Holder(program, open) : null;
            item.OpenInEditor = holder != null;
            if ((item.Readiness == Readiness.Ready || item.Readiness == Readiness.ReadyWithWarnings) && item.OpenInEditor)
            {
                item.Readiness = Readiness.Waiting;
                item.WaitingOnEditor = true;
                item.Reason = ReviewItem.OpenEditorReason(program.Display, holder);
            }
        }

        /// <summary>A definition file AppRefiner applies through %Metadata (<see cref="Managed.ManagedDefinitions"/>).</summary>
        private static ReviewItem PlanManaged(CodeAssistSession session, IDataManager? dataManager, ChangedFile change,
            Lazy<IReadOnlyList<AppRefiner.LiveProject.OpenDefinition>?> open)
        {
            if (dataManager?.IsConnected != true)
                return new ReviewItem(change, ReviewCategory.Definition)
                { Readiness = Readiness.Waiting, Reason = "No database connection, so AppRefiner can't check this change." };
            var plan = CodeAssist.Managed.ManagedDefinitions.Plan(session, change, dataManager)!;
            var item = new ReviewItem(change, ReviewCategory.Definition) { Managed = plan };
            SetManagedReadiness(item, plan);
            if (plan.CanApply && ChecksOpenDefinition(plan) && OpenDefinitionWarning(plan, change.Path, open.Value) is { } openWarning)
            {
                item.Warnings.Add(openWarning);
                if (item.Readiness == Readiness.Ready) item.Readiness = Readiness.ReadyWithWarnings;
            }
            return item;
        }

        /// <summary>SQL objects and HTML: text definitions App Designer edits in its own window, which a save there would write back.</summary>
        private static bool ChecksOpenDefinition(CodeAssist.Managed.ManagedPlan plan) =>
            plan.Type is CodeAssist.Managed.SqlObjectChanges or CodeAssist.Managed.HtmlObjectChanges;

        /// <summary>
        /// A SQL object or HTML definition that's open in App Designer: Apply changes the database under that window, and saving
        /// the window afterwards would put its old text back. Matched by the window's keys or, failing those, its caption
        /// ("NAME (HTML)", "NAME.0 (SQL Definition)"). Null when it isn't open, the open editors are unknown, or the kind isn't one of those.
        /// </summary>
        public static string? OpenDefinitionWarning(CodeAssist.Managed.ManagedPlan plan, string path, IReadOnlyList<AppRefiner.LiveProject.OpenDefinition>? open)
        {
            if (open == null || !ChecksOpenDefinition(plan) || plan.Type.ItemFor(path) is not { Keys.Count: > 0 } item) return null;
            var first = item.Keys[0];
            foreach (var definition in open)
            {
                var keys = definition.Keys.TakeWhile(k => k.ClassId != 0).ToList();
                bool byKeys = keys.Count > 0 && keys[0].ClassId == first.ClassId &&
                              string.Equals(keys[0].Value?.Trim(), first.Value?.Trim(), StringComparison.OrdinalIgnoreCase) &&
                              (item.ObjectType != ProjectSync.ProjectObjectType.Sql || keys.Count < 2 || keys[1].Value?.Trim() is null or "" or "0");
                bool byCaption = !byKeys && SavedDefinition.FromCaption(definition.Title, out _) is { } saved && saved.ObjectType == item.ObjectType &&
                                 string.Equals(saved.Name.Trim(), first.Value?.Trim(), StringComparison.OrdinalIgnoreCase);
                if (byKeys || byCaption)
                    return $"{plan.Display} is open in App Designer. After Apply, close that window without saving it: " +
                           "saving it would put its old text back over this change.";
            }
            return null;
        }

        private static void SetManagedReadiness(ReviewItem item, CodeAssist.Managed.ManagedPlan plan)
        {
            item.Warnings.AddRange(plan.Warnings);
            if (plan.Problems.Count > 0)
            {
                item.Readiness = Readiness.Manual;
                item.Reason = "This can't be applied as written; reject it (with the reason) so the agent fixes it, or make the change by hand and mark it done.";
            }
            else if (plan.Waiting.Count > 0)
            {
                item.Readiness = Readiness.Waiting;
                item.Reason = string.Join(" ", plan.Waiting.Select(w => w.Message)) + " Then check again.";
            }
            else if (plan.NothingToDo)
            {
                item.Readiness = Readiness.Review;
                item.Reason = "Nothing here changes in the database (only keys that aren't applied). Mark it done or reject it.";
            }
            else item.Readiness = plan.Warnings.Count > 0 ? Readiness.ReadyWithWarnings : Readiness.Ready;
        }

        /// <summary>A view or App Engine SQL or style sheet: applied into its own editor, once it exists.</summary>
        private static ReviewItem PlanText(IDataManager? dataManager, ChangedFile change, TextDefinition text, string? manual)
        {
            var item = new ReviewItem(change, ReviewCategory.Code) { TextDefinition = text };
            if (manual != null)
            {
                item.Readiness = Readiness.Manual;
                item.Reason = manual;
                return item;
            }
            if (change.Change == FileChange.Deleted)
            {
                item.Readiness = Readiness.Manual;
                item.Reason = $"The agent deleted {text.Display}. Delete it in App Designer by hand and mark it done, or reject to keep it.";
                return item;
            }
            if (dataManager == null)
            {
                item.Readiness = Readiness.Waiting;
                item.Reason = "No database connection, so AppRefiner can't check that it exists.";
                return item;
            }
            if (text.Missing(dataManager) is string missing)
            {
                item.Readiness = Readiness.Waiting;
                item.Reason = missing;
                return item;
            }
            item.Readiness = Readiness.Ready;
            return item;
        }

        /// <summary>A too-long name in a definition file's path (records/REC/, fields/FIELD.yaml, pages/PAGE/, components/COMP.MKT/), or null.</summary>
        private static string? DefinitionNameProblem(string path)
        {
            var parts = path.Split('/');
            if (parts.Length < 2) return null;
            string name = parts[1];
            return parts[0] switch
            {
                "records" => NameLimits.TooLong(Database.PSCLASSID.RECORD, name),
                "fields" when name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) => NameLimits.TooLong(Database.PSCLASSID.FIELD, name[..^5]),
                "pages" => NameLimits.TooLong(Database.PSCLASSID.PAGE, name),
                "components" => NameLimits.TooLong(Database.PSCLASSID.COMPONENT, name.Split('.')[0]),
                _ => null,
            };
        }

        /// <summary>
        /// The record (and field), page, component (and its record) or menu a record, page, component or menu program goes into,
        /// when it doesn't exist yet. <c>Supplied</c>: each missing container a changed file of the agent's creates (its
        /// record.yaml listing the field, its page.yaml, component.yaml or menu.yaml), as a dependency on that file: the program
        /// waits for it and is applied after it in the same Apply. <c>Missing</c>: what nothing of the agent's creates (the
        /// program waits for the developer), or null. Other roots: (none, null). Throws on query failures.
        /// </summary>
        public static (List<CodeAssist.Managed.ManagedDependency> Supplied, string? Missing) Containers(IDataManager dm, ProgramKeys program,
            Func<string, bool> isChanged, Func<string, string?> readFile)
        {
            bool Row(string table, string[] columns, params string[] key) => DefinitionVersions.RowExists(dm, table, columns, key);
            string V(Database.PSCLASSID id) => program.Value(id);
            var supplied = new List<CodeAssist.Managed.ManagedDependency>();
            string? Pending(string path) => isChanged(path) ? readFile(path) : null;
            ProjectSync.Handlers.RecordDocument? AgentRecord(string rec) =>
                Pending(ProjectSync.Handlers.RecordSyncHandler.PathFor(rec)) is { } yaml &&
                CodeAssist.Managed.ManagedSql.TryParse(yaml, out ProjectSync.Handlers.RecordDocument? doc, out _) ? doc : null;
            bool Lists(ProjectSync.Handlers.RecordDocument doc, string fld) =>
                (doc.Fields ?? new()).Any(f => f.Subrecord != true && string.Equals((f.Name ?? "").Trim(), fld, StringComparison.OrdinalIgnoreCase));
            void Supply(string kind, string name, string message, string path) =>
                supplied.Add(new CodeAssist.Managed.ManagedDependency(kind, name, message, path));

            switch (program.Root)
            {
                case Database.PSCLASSID.RECORD:
                {
                    string rec = V(Database.PSCLASSID.RECORD), fld = V(Database.PSCLASSID.FIELD);
                    string path = ProjectSync.Handlers.RecordSyncHandler.PathFor(rec);
                    bool recordExists = Row("PSRECDEFN", new[] { "RECNAME" }, rec);
                    if (recordExists && Row("PSRECFIELD", new[] { "RECNAME", "FIELDNAME" }, rec, fld)) return (supplied, null);
                    if (AgentRecord(rec) is { } doc && Lists(doc, fld))
                    {
                        Supply("record", rec, recordExists
                            ? $"{rec}.{fld} isn't on record {rec} yet: apply {path} first."
                            : $"Record {rec} doesn't exist yet: apply {path} first.", path);
                        return (supplied, null);
                    }
                    return (supplied, recordExists
                        ? $"Record {rec} has no field {fld}. Add it to the record (and save), then check again."
                        : $"Record {rec} doesn't exist yet. Create it in App Designer, then check again.");
                }
                case Database.PSCLASSID.PAGE:
                {
                    string page = V(Database.PSCLASSID.PAGE);
                    if (Row("PSPNLDEFN", new[] { "PNLNAME" }, page)) return (supplied, null);
                    string path = ProjectSync.Handlers.PageSyncHandler.PathFor(page);
                    if (Pending(path) == null) return (supplied, $"Page {page} doesn't exist yet. Create it, then check again.");
                    Supply("page", page, $"Page {page} doesn't exist yet: apply {path} first.", path);
                    return (supplied, null);
                }
                case Database.PSCLASSID.COMPONENT:
                {
                    string comp = V(Database.PSCLASSID.COMPONENT), market = V(Database.PSCLASSID.MARKET);
                    if (!Row("PSPNLGRPDEFN", new[] { "PNLGRPNAME", "MARKET" }, comp, market))
                    {
                        string path = ProjectSync.Handlers.ComponentSyncHandler.PathFor(comp, market);
                        if (Pending(path) == null) return (supplied, $"Component {comp}.{market} doesn't exist yet. Create it, then check again.");
                        Supply("component", $"{comp}.{market}", $"Component {comp}.{market} doesn't exist yet: apply {path} first.", path);
                    }
                    string record = V(Database.PSCLASSID.RECORD);
                    if (record.Length > 0 && !Row("PSRECDEFN", new[] { "RECNAME" }, record))
                    {
                        string path = ProjectSync.Handlers.RecordSyncHandler.PathFor(record);
                        if (AgentRecord(record) == null) return (supplied, $"Record {record} doesn't exist yet. Create it and add it to the component, then check again.");
                        Supply("record", record, $"Record {record} doesn't exist yet: apply {path} first.", path);
                    }
                    return (supplied, null);
                }
                case Database.PSCLASSID.MENU:
                {
                    string menu = V(Database.PSCLASSID.MENU);
                    if (Row("PSMENUDEFN", new[] { "MENUNAME" }, menu)) return (supplied, null);
                    string path = CodeAssist.Managed.MenuChanges.PathFor(menu);
                    if (Pending(path) == null) return (supplied, $"Menu {menu} doesn't exist yet. Create it, then check again.");
                    Supply("menu", menu, $"Menu {menu} doesn't exist yet: apply {path} first.", path);
                    return (supplied, null);
                }
                default:
                    return (supplied, null);
            }
        }

        /// <summary>
        /// Gives a program change whose container is <paramref name="supplied"/> by the agent's own files its save plan, waiting on
        /// those files (<see cref="CodeAssist.Managed.ManagedDependency.SatisfiedBy"/>): Apply All Ready and the rounds
        /// (<see cref="ApplyOrder"/>) then apply it after them in the same Apply, where it's planned again and saved (or put into
        /// the editor if it doesn't compile). With nothing supplied it's the plan's own readiness.
        /// </summary>
        public static void WaitOnContainers(ReviewItem item, CodeAssist.Managed.ManagedPlan plan, IReadOnlyList<CodeAssist.Managed.ManagedDependency> supplied)
        {
            foreach (var dependency in supplied)
                if (!plan.Waiting.Any(w => w.SatisfiedBy == dependency.SatisfiedBy && w.Message == dependency.Message)) plan.Waiting.Add(dependency);
            item.Managed = plan;
            SetManagedReadiness(item, plan);
        }

        /// <summary>What the program needs that doesn't exist yet, or null. Opening a missing container shows a blocking App Designer error.</summary>
        private static string? MissingContainer(IDataManager dm, ProgramKeys program)
        {
            bool Row(string table, string[] columns, params string[] key) => DefinitionVersions.RowExists(dm, table, columns, key);
            string V(Database.PSCLASSID id) => program.Value(id);

            switch (program.Root)
            {
                case Database.PSCLASSID.APPLICATION_PACKAGE:
                {
                    var classKey = program.Pairs.Where(p => p.Id != Database.PSCLASSID.METHOD).Select(p => p.Value).ToArray();
                    var columns = Enumerable.Range(1, 7).Select(i => $"OBJECTVALUE{i}").ToArray();
                    if (Row("PSPCMPROG", columns, classKey)) return null;
                    // A class with no code yet (made by AppClassChanges, or saved empty) has a PSAPPCLASSDEFN row but no program.
                    if (CodeAssist.Managed.AppClassChanges.Supports(program))
                    {
                        var packages = CodeAssist.Managed.AppClassChanges.Packages(program);
                        if (CodeAssist.Managed.AppClassChanges.ClassExists(dm, packages[0],
                                CodeAssist.Managed.AppClassChanges.ClassQualifyPath(packages, packages.Count - 1), V(Database.PSCLASSID.APPLICATION_CLASS)))
                            return null;
                    }
                    string package = string.Join(":", classKey.SkipLast(1));
                    return $"Application class {program.Display} doesn't exist yet. Create class {classKey[^1]} in package {package} in App Designer, then check again.";
                }
                case Database.PSCLASSID.RECORD:
                case Database.PSCLASSID.PAGE:
                case Database.PSCLASSID.COMPONENT:
                case Database.PSCLASSID.MENU:
                    return Containers(dm, program, _ => false, _ => null).Missing;

                case Database.PSCLASSID.COMPONENTINTERFACE:
                    return Row("PSBCDEFN", new[] { "BCNAME" }, V(Database.PSCLASSID.COMPONENTINTERFACE))
                        ? null : $"Component interface {V(Database.PSCLASSID.COMPONENTINTERFACE)} doesn't exist yet. Create it, then check again.";

                case Database.PSCLASSID.MESSAGE:
                    return Row("PSMSGDEFN", new[] { "MSGNAME" }, V(Database.PSCLASSID.MESSAGE))
                        ? null : $"Message {V(Database.PSCLASSID.MESSAGE)} doesn't exist yet. Create it, then check again.";

                default:
                    return $"AppRefiner doesn't know what {program.Display} goes into, so it won't open it.";
            }
        }

        /// <summary>Syntax errors, and definitions the agent's version refers to (that the baseline didn't) which don't exist.</summary>
        private static void CheckCode(IDataManager dm, CodeAssistSession session, ChangedFile change, string text, ReviewItem item)
        {
            ReferenceScan scan;
            try
            {
                scan = ReferenceScanner.ScanPeopleCode(text);
            }
            catch (Exception ex)
            {
                item.Warnings.Add($"AppRefiner's parser couldn't read it: {ex.Message}");
                return;
            }
            if (scan.ParseErrors > 0)
                item.Warnings.Add($"{scan.ParseErrors} syntax error{(scan.ParseErrors == 1 ? "" : "s")} (AppRefiner's parser). App Designer won't save it until they're fixed.");

            var before = new HashSet<DefinitionReference>();
            byte[]? baseline = session.Repository.BaselineContent(change.Path);
            if (baseline != null)
            {
                try { before = ReferenceScanner.ScanPeopleCode(Decode(baseline)).References; }
                catch (Exception) { /* compare against nothing */ }
            }

            var missing = new List<string>();
            var impossible = new List<string>();
            foreach (var reference in scan.References.Where(r => !before.Contains(r)))
            {
                if (NameLimits.TooLong(reference) is string problem) impossible.Add(problem);
            }
            if (impossible.Count > 0)
                item.Warnings.Add($"Refers to names too long to ever exist: {string.Join("; ", impossible)}. App Designer may save it, but it can't work until the names are shortened.");
            // App class references and declared functions are handled by the PeopleCodeChanges plan (missing or pending
            // classes and programs; DeclaredFunctions), which waits rather than letting the save fail.
            bool planned = item.Managed?.Type is CodeAssist.Managed.PeopleCodeChanges;
            foreach (var reference in scan.References.Where(r => !before.Contains(r) && r.Kind != ReferenceKind.AppClass &&
                         !(planned && r.Kind == ReferenceKind.FunctionLibrary) && NameLimits.TooLong(r) == null).Take(MaxReferenceChecks))
            {
                if (DefinitionVersions.Exists(dm, reference) == false) missing.Add(reference.Label);
            }
            if (missing.Count > 0)
                item.Warnings.Add($"Refers to definitions that don't exist yet: {string.Join(", ", missing)}. It can go in now; create them before you run it.");
        }

        /// <summary>The agent's version of the file ("" when it isn't there). Throws <see cref="AgentFileBusyException"/> while the agent is still writing it.</summary>
        public static string ReadText(CodeAssistSession session, string relativePath) =>
            AgentFiles.ReadText(SyncPaths.Absolute(session.Root, relativePath));

        public static string BaselineText(CodeAssistSession session, string relativePath)
        {
            var bytes = session.Repository.BaselineContent(relativePath);
            return bytes == null ? string.Empty : Decode(bytes);
        }

        /// <summary>UTF-8 (BOM dropped).</summary>
        public static string Decode(byte[] bytes)
        {
            string text = Encoding.UTF8.GetString(bytes);
            return text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
        }
    }
}
