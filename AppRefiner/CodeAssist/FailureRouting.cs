using AppRefiner.CodeAssist.Managed;

namespace AppRefiner.CodeAssist
{
    /// <summary>Who a failed Apply goes to.</summary>
    public enum FailureRoute
    {
        /// <summary>The developer takes the file over (a hold): "You're fixing this".</summary>
        Developer,
        /// <summary>Back to the agent with the error (ticket outcome Returned).</summary>
        Agent,
        /// <summary>Nobody: the environment's failure. Not counted; the developer acts on the message as before.</summary>
        None,
    }

    /// <summary>What <see cref="FailureRouting.Handle"/> made of a failed Apply: its cause, where it went, and the error it went with.</summary>
    public sealed record FailureDecision(ApplyFailureCause Cause, FailureRoute Route, string Error);

    /// <summary>
    /// What happens to a file whose Apply failed in review: a failure its content caused goes back to the agent once (with
    /// the exact error), a second one to the developer; a failure that left something changed in the database, a file that
    /// didn't come from the agent, and a file that is already held go to the developer; a failure of the environment (no
    /// database, App Designer busy, the definition open or saved since the sync) goes nowhere and isn't counted.
    /// Reads and writes the tickets and the session ledger only; any thread.
    /// </summary>
    public static class FailureRouting
    {
        /// <summary>What the agent is told when the developer takes a file over.</summary>
        public const string DeveloperFixingNotice =
            "the developer is fixing this in App Designer after it failed to apply: don't edit it; you'll get their fix when they save";

        /// <summary>
        /// What caused a failed Apply. <paramref name="cycleChangedDatabase"/>: it was a member of a cycle that committed
        /// something. A compile error comes before <see cref="ManagedApplyResult.ChangedDatabase"/>: a new class that doesn't
        /// compile was created (empty), but what failed is the agent's code.
        /// </summary>
        public static ApplyFailureCause Classify(ManagedApplyResult result, bool cycleChangedDatabase)
        {
            if (result.SelfCommitted || cycleChangedDatabase) return ApplyFailureCause.Partial;
            // A stub's compile error isn't about the text the agent wrote, and other members may be stubs by now.
            if (result.Compile != null) return result.NoSelection ? ApplyFailureCause.Partial : ApplyFailureCause.Content;
            if (result.ChangedDatabase) return ApplyFailureCause.Partial;
            return result.Cause;
        }

        /// <summary>
        /// Where a failure goes. <paramref name="held"/>: the file has a hold (the developer's, or the agent's hand-off), which
        /// wins over everything. <paramref name="failuresSoFar"/>: failed Applies of the file counted before this one.
        /// </summary>
        public static FailureRoute Route(ApplyFailureCause cause, TicketOrigin origin, int failuresSoFar, bool held)
        {
            if (held) return FailureRoute.Developer;
            if (cause == ApplyFailureCause.Environment) return FailureRoute.None;
            if (cause == ApplyFailureCause.Partial) return FailureRoute.Developer;
            if (origin != TicketOrigin.Agent) return FailureRoute.Developer;
            return failuresSoFar == 0 ? FailureRoute.Agent : FailureRoute.Developer;
        }

        /// <summary>
        /// A compile error as the agent (and the hold) gets it: "line N: message", then the source line the compiler points
        /// at (<see cref="CompileError.Start"/> in <paramref name="submittedText"/>). Just the message when the offsets don't
        /// refer to the agent's text (<paramref name="noSelection"/>: a stub) or there is no text.
        /// </summary>
        public static string DescribeCompile(string? submittedText, CompileError compile, bool noSelection)
        {
            if (noSelection || string.IsNullOrEmpty(submittedText)) return compile.Message;
            string text = PeopleCodeSave.NormalisedText(submittedText);
            var (line, _) = EditorApplier.LineColumn(text, compile.Start);
            var lines = text.Split('\n');
            string source = line < lines.Length ? lines[line].TrimEnd() : string.Empty;
            return $"line {line + 1}: {compile.Message}\n{source}";
        }

        /// <summary>The error a failed Apply is routed with: a compile error's line and text (<see cref="DescribeCompile"/>), else its message.</summary>
        public static string ErrorOf(ManagedApplyResult result) =>
            result.Compile is { } compile ? DescribeCompile(result.SubmittedText, compile, result.NoSelection) : result.Message;

        /// <summary>Who submitted the file: its open ticket's origin, else its newest ticket's; none means the developer's own.</summary>
        public static TicketOrigin OriginOf(CodeAssistSession session, string path) =>
            session.Tickets.OpenFor(path)?.Origin ?? session.Tickets.LatestFor(path)?.Ticket.Origin ?? TicketOrigin.Developer;

        /// <summary>
        /// Routes one failed Apply of <paramref name="path"/> and does what the route says (<see cref="SendBack"/>,
        /// <see cref="HandToDeveloper"/>, or nothing). A failure of the environment changes nothing, held or not: it isn't
        /// counted, and a hand-off hold stays the agent's (Apply's own "not submitted any more" refusal is such a failure,
        /// and must not make an edited hand-off the developer's to apply).
        /// </summary>
        public static FailureDecision Handle(CodeAssistSession session, string path, ManagedApplyResult result, bool cycleChangedDatabase)
        {
            var cause = Classify(result, cycleChangedDatabase);
            string error = ErrorOf(result);
            if (cause == ApplyFailureCause.Environment) return new FailureDecision(cause, FailureRoute.None, error);
            var hold = session.Ledger.HoldFor(path);
            var route = Route(cause, OriginOf(session, path), session.Ledger.FailureCount(path), hold != null);
            Debug.Log($"CodeAssist: failed apply of {path}: {cause}, to {route}");
            if (route == FailureRoute.Agent) SendBack(session, path, error);
            else if (route == FailureRoute.Developer) HandToDeveloper(session, path, error, hold?.AgentText);
            return new FailureDecision(cause, route, error);
        }

        /// <summary>
        /// The members of a failed cycle Apply to route (<see cref="Handle"/>), each with its own result and whether it counts
        /// as part of a cycle that changed the database. A cycle that left nothing behind (<see cref="CycleOutcome.LeftPartlyChanged"/>
        /// false: nothing saved in full, every stub put back) is like a single file that failed: only the member whose step
        /// failed is routed, by its own cause (code that doesn't compile goes back to the agent once), and the others, which
        /// never really ran, aren't touched: no hold, no count, no notice. A cycle that left the database partly changed is the
        /// developer's: the failed member, and the members left saved or still a stub (not one that is applied: it's settled).
        /// None when the cycle was refused before it ran, except a member whose plan has problems (it alone, by that cause).
        /// </summary>
        public static IReadOnlyList<(string Path, ManagedApplyResult Result, bool CycleChangedDatabase)> CycleFailures(ManagedApplyResult cycleResult)
        {
            var routed = new List<(string, ManagedApplyResult, bool)>();
            if (cycleResult.Applied || cycleResult.Cycle is not { } cycle || cycleResult.Members is not { } members) return routed;
            ManagedApplyResult? ResultOf(string path) =>
                members.Where(m => TicketStore.SamePath(m.Path, path)).Select(m => m.Result).FirstOrDefault();
            if (!cycle.LeftPartlyChanged)
            {
                // The member's ChangedDatabase says the cycle committed something on the way; it was put back.
                if (ResultOf(cycle.FailedPath) is { Applied: false } failed)
                    routed.Add((cycle.FailedPath, failed with { ChangedDatabase = false }, false));
                return routed;
            }
            foreach (string path in new[] { cycle.FailedPath }.Concat(cycle.LeftStubbed).Concat(cycle.LeftSaved))
            {
                if (routed.Any(r => TicketStore.SamePath(r.Item1, path))) continue;
                if (ResultOf(path) is { Applied: false } result) routed.Add((path, result, true));
            }
            return routed;
        }

        /// <summary>
        /// Sends the file back to the agent: counts the failure and closes its ticket entry as Returned with the exact
        /// <paramref name="error"/>, which ends the agent's wait (it reads the error in the submit_changes result, or on its
        /// next call). Review shows it as sent back until the agent touches or resubmits it.
        /// </summary>
        public static void SendBack(CodeAssistSession session, string path, string error)
        {
            session.Ledger.RecordFailure(path);
            session.Tickets.Settle(path, TicketOutcome.Returned, error);
        }

        /// <summary>
        /// The developer takes the file over: counts the failure, holds the file for the developer ("You're fixing this";
        /// submit_changes refuses it) and tells the agent. A file the agent handed over (its own hold) becomes the
        /// developer's, keeping the agent's reason and text: from here on it is never sent back, and the agent can't submit it. A hold that is already the developer's keeps its agent text and isn't announced twice.
        /// With no agent text given or kept, the file's text on disk is kept as the agent's (it still is: nothing has gone
        /// into the editor or been read back yet), so the developer's saved fix can go back to the agent as a diff
        /// (<see cref="SessionHistory.Settled"/>).
        /// The hold vouches for the file's content as it is taken (<see cref="SessionLedger.Hold.Sha256"/>):
        /// <paramref name="sha256"/>, the content review showed, else the file as it is on disk now. A file written after
        /// that isn't the developer's to apply until they take it again (<see cref="TakeAsItIs"/>).
        /// </summary>
        public static void HandToDeveloper(CodeAssistSession session, string path, string reason, string? agentText, string? sha256 = null)
        {
            session.Ledger.RecordFailure(path);
            var existing = session.Ledger.HoldFor(path);
            // Sha256 null: SetHold takes the file's hash now.
            session.Ledger.SetHold(path, existing is { HandedOffByAgent: true }
                ? existing with { HandedOffByAgent = false, Sha256 = sha256 }
                : new SessionLedger.Hold(reason, agentText ?? existing?.AgentText ?? TextOnDisk(session, path), DateTime.UtcNow, HandedOffByAgent: false, sha256));
            if (existing is not { HandedOffByAgent: false })
                session.Notice(new[] { new FileNotice(path, DeveloperFixingNotice) });
        }

        /// <summary>
        /// The developer takes a file they already hold as it is now, after it changed under the hold
        /// (<see cref="ReviewItem.HoldChanged"/>): the hold vouches for this content from here on, and keeps the text as the
        /// agent's (what their saved fix is diffed against). Not a failed Apply: nothing is counted or announced.
        /// <paramref name="sha256"/>: the content review showed (<see cref="ReviewPin.Sha256"/>), so a file that moved on
        /// again before the click isn't vouched for; null takes the file as it is on disk. No-op without a developer's hold.
        /// </summary>
        public static void TakeAsItIs(CodeAssistSession session, string path, string? sha256)
        {
            if (session.Ledger.HoldFor(path) is not { HandedOffByAgent: false } existing) return;
            session.Ledger.SetHold(path, existing with { Sha256 = sha256, AgentText = TextOnDisk(session, path) ?? existing.AgentText });
            Debug.Log($"CodeAssist: the developer took {path} as it is now (it changed under their hold)");
        }

        /// <summary>The file's text as it is on disk; null when it isn't there (the agent deleted it) or can't be read now.</summary>
        private static string? TextOnDisk(CodeAssistSession session, string path)
        {
            try
            {
                return AgentFiles.ReadBytes(ProjectSync.SyncPaths.Absolute(session.Root, path)) is { } bytes ? ReviewPlanner.Decode(bytes) : null;
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: couldn't keep the agent's text of {path} for the hold: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Whether Fix It Myself applies: a file sent back to the agent (the developer takes it over instead of waiting), a
        /// held program that isn't in App Designer's editor yet (it's put there), or a file the developer holds that changed
        /// since they took it (<see cref="ReviewItem.HoldChanged"/>: they take it as it is now).
        /// </summary>
        public static bool CanFixMyself(ReviewItem item) =>
            item.Status != ReviewStatus.Done &&
            (item.Submission == Submission.Returned || item.HoldChanged ||
             (item.Submission == Submission.Held && item.Program != null && item.Status != ReviewStatus.Applied));
    }
}
