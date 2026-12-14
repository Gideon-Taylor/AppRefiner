namespace AppRefiner.CodeAssist
{
    /// <summary>What a headline's colour says (review's status colours).</summary>
    public enum HeadlineTone { Ready, Warning, Waiting, Working, Fixing, Applied, Neutral }

    /// <summary>
    /// Something the details pane offers under a headline. <paramref name="Action"/> is one of the constants on
    /// <see cref="ReviewHeadline"/> (<c>fullPlan</c>, <c>select</c>, <c>fixItMyself</c>, <c>treatAsSubmitted</c>,
    /// <c>checkAgain</c>, <c>openInAppDesigner</c>); <paramref name="Argument"/>: the path <c>select</c> selects.
    /// </summary>
    public sealed record HeadlineLink(string Text, string Action, string? Argument);

    /// <summary>
    /// What the details pane shows for the selected row: the type tag, name and badge ("new", "deleted"), one headline for
    /// its state, a few lines under it, the ticket in the footer, and the links.
    /// </summary>
    public sealed record Headline(string TypeTag, string Name, string? Badge, string Text, HeadlineTone Tone, IReadOnlyList<string> Lines, string? Footer,
        IReadOnlyList<HeadlineLink> Links);

    /// <summary>
    /// Picks the one headline review's details pane leads with for a change, by its state. Everything else about the
    /// change (<see cref="ReviewItem.Details"/>) stays a click away: every headline's links end with Full plan.
    /// No database, no App Designer, no files.
    /// </summary>
    public static class ReviewHeadline
    {
        public const string FullPlan = "fullPlan";
        public const string Select = "select";
        public const string FixItMyself = "fixItMyself";
        public const string TreatAsSubmitted = "treatAsSubmitted";
        public const string CheckAgain = "checkAgain";
        public const string OpenInAppDesigner = "openInAppDesigner";

        private const int MaxOperationLines = 3;

        private static readonly HeadlineLink FullPlanLink = new("Full plan", FullPlan, null);

        /// <summary>
        /// The headline for <paramref name="item"/>. <paramref name="typeTag"/> and <paramref name="name"/>: its group and
        /// readable name (<see cref="ReviewNaming"/>). <paramref name="ticket"/>: the open ticket that holds it, if any.
        /// <paramref name="displayOfPath"/>: the readable name of another change in the list by its path, null when it isn't
        /// listed (so there's nothing to select). <paramref name="nowUtc"/>: the time a progress note's age is counted from.
        /// </summary>
        public static Headline For(ReviewItem item, string typeTag, string name, Ticket? ticket, Func<string, string?> displayOfPath, DateTime? nowUtc = null)
        {
            var lines = new List<string>();
            var links = new List<HeadlineLink>();
            string text;
            HeadlineTone tone;
            bool waits = item.Readiness is not (Readiness.Review or Readiness.Manual);

            // To read (a note needs no submitting) and Done come before the submission states, as in the list's status.
            if (item.IsToRead)
            {
                (text, tone) = Reasoned(item.Reason, "Read it, then mark it done", lines, HeadlineTone.Neutral);
            }
            else if (item.Submission == Submission.Held && item.Status != ReviewStatus.Done)
            {
                // On Submission, not on Hold: a hold is stamped on a file that changed since it was submitted too.
                text = "You're fixing this";
                tone = HeadlineTone.Fixing;
                if (item.Hold?.Reason is { Length: > 0 } reason) lines.Add(reason);
                lines.Add("Save it in App Designer. The agent gets your fix as a diff.");
                if (FailureRouting.CanFixMyself(item)) links.Add(new HeadlineLink("Put it in the editor", FixItMyself, null));
                else if (item.Status == ReviewStatus.Applied && item.Target != null) links.Add(new HeadlineLink("Open in App Designer", OpenInAppDesigner, null));
            }
            else if (item.Submission == Submission.Returned && item.Status != ReviewStatus.Done)
            {
                text = "Sent back to the agent";
                tone = HeadlineTone.Working;
                if (item.ReturnedDetail is { Length: > 0 } detail) lines.Add(detail);
                lines.Add("The agent gets one try to fix it. If it fails again, it comes to you.");
                links.Add(new HeadlineLink("Fix It Myself", FixItMyself, null));
            }
            else if (item.HoldChanged && item.Status != ReviewStatus.Done)
            {
                // The developer's hold, but not the content they took: nothing vouches for it, and the agent can't submit it.
                text = "This changed since you took it over";
                tone = HeadlineTone.Working;
                if (item.Hold?.Reason is { Length: > 0 } reason) lines.Add(reason);
                lines.Add("It isn't applied as it is now: look at the diff. Fix It Myself takes it as it is now; the agent can't submit it while it's yours.");
                links.Add(new HeadlineLink("Fix It Myself", FixItMyself, null));
                if (!item.BeingWritten) links.Add(new HeadlineLink("Treat as Submitted", TreatAsSubmitted, null));
            }
            else if (item.Submission is Submission.NotSubmitted or Submission.ChangedSinceSubmit && item.Status != ReviewStatus.Done)
            {
                text = "The agent is still working on this";
                tone = HeadlineTone.Working;
                if (item.ProgressNote is { } progress && progress.Note.Trim() is { Length: > 0 } note)
                    lines.Add($"{note} (updated {Ago((nowUtc ?? DateTime.UtcNow) - progress.AtUtc)})");
                lines.Add(item.Submission == Submission.ChangedSinceSubmit
                    ? "The agent changed it after submitting it. It can be applied once the agent submits it again."
                    : "It can be applied once the agent submits it.");
                // The developer's override, for what no ticket holds (leftovers, say). Not while the agent is writing it.
                if (ticket == null && !item.BeingWritten) links.Add(new HeadlineLink("Treat as Submitted", TreatAsSubmitted, null));
            }
            else if (item.Status == ReviewStatus.Applied)
            {
                text = "In App Designer's editor, unsaved: save it there and AppRefiner reads it back";
                tone = HeadlineTone.Applied;
                if (item.Target != null) links.Add(new HeadlineLink("Open in App Designer", OpenInAppDesigner, null));
            }
            else if (item.Status == ReviewStatus.Done)
            {
                text = "Marked done by an earlier version of review";
                tone = HeadlineTone.Neutral;
                lines.Add("Mark Pending, then Mark Done to read it back, or Reject.");
            }
            else if (item.PlanStale)
            {
                // Submitted or held (the agent-working states come first): review plans it again by itself, so this shows
                // only until that's done, or when it failed.
                text = "This changed since it was checked";
                tone = HeadlineTone.Waiting;
                lines.Add("The agent changed the file and submitted it again. It can be applied once it's checked again.");
                links.Add(new HeadlineLink("Check again", CheckAgain, null));
            }
            else if (item.WaitingOnEditor && item.Readiness == Readiness.Waiting)
            {
                (text, tone) = Reasoned(item.Reason, "It's open in App Designer", lines, HeadlineTone.Waiting);
                links.Add(new HeadlineLink("Check again", CheckAgain, null));
            }
            else if (item.WaitsOnUnsubmitted is { } unsubmitted && waits)
            {
                // Ready itself, but a file it's applied with (or waits on) isn't submitted.
                string? display = displayOfPath(unsubmitted);
                text = $"Waiting on {display ?? unsubmitted} (the agent is still working on it)";
                tone = HeadlineTone.Waiting;
                lines.Add("It can be applied once the agent submits that.");
                if (display != null) links.Add(new HeadlineLink($"Select {display}", Select, unsubmitted));
            }
            else if (item.Readiness == Readiness.Waiting)
            {
                tone = HeadlineTone.Waiting;
                if (item.Managed?.Waiting is { Count: > 0 } waiting)
                {
                    var first = waiting[0];
                    text = $"Waiting on {first.Name}";
                    if (first.Message.Length > 0) lines.Add(first.Message);
                    if (waiting.Count > 1) lines.Add($"+{waiting.Count - 1} more");
                    if (first.SatisfiedBy is { } by && displayOfPath(by) is { } display) links.Add(new HeadlineLink($"Select {display}", Select, by));
                }
                // Nothing named to wait on (a program whose record doesn't exist, no database connection): the reason says it.
                else (text, tone) = Reasoned(item.Reason, "Waiting", lines, HeadlineTone.Waiting);
            }
            else if (item.Readiness == Readiness.ReadyWithWarnings && item.Warnings.Count > 0)
            {
                text = item.Warnings[0];
                tone = HeadlineTone.Warning;
                if (item.Warnings.Count > 1) lines.Add($"+{item.Warnings.Count - 1} more");
            }
            else if (item.Readiness is Readiness.Ready or Readiness.ReadyWithWarnings)
            {
                tone = item.Readiness == Readiness.Ready ? HeadlineTone.Ready : HeadlineTone.Warning;
                if (item.Managed is not { } plan) text = "Apply puts it into App Designer's editor, unsaved";
                else if (plan.Operations.Count == 0) text = "Apply makes this change in the database";
                else
                {
                    text = "Apply will " + LowerFirst(plan.Operations[0]);
                    // The headline has the first: the lines carry on from it.
                    lines.AddRange(plan.Operations.Skip(1).Take(MaxOperationLines).Select(o => "• " + o));
                }
            }
            else
            {
                // By hand, Review, a change that couldn't be planned.
                (text, tone) = Reasoned(item.Reason, "Read it, then mark it done", lines, HeadlineTone.Neutral);
            }

            links.Add(FullPlanLink);
            return new Headline(typeTag, name, BadgeOf(item.File.Change), text, tone, lines, FooterOf(ticket), links);
        }

        /// <summary>
        /// The headline for a change review settled this session (a history row). <paramref name="ticket"/>: the entry's
        /// ticket (<see cref="SessionLedger.SettledEntry.TicketId"/>), for the footer. <paramref name="badge"/>: "new" or
        /// "deleted" (<see cref="BadgeOf"/>), else null.
        /// </summary>
        public static Headline ForHistory(SessionLedger.SettledEntry entry, string typeTag, string name, Ticket? ticket, string? badge = null)
        {
            var lines = new List<string> { entry.Outcome == TicketOutcome.Accepted ? "as the agent wrote it" : "saved with changes" };
            if (entry.Earlier is { Count: > 0 } earlier) lines.Add($"applied {earlier.Count + 1} times this session");
            return new Headline(typeTag, name, badge, $"Applied {entry.AtUtc.ToLocalTime():HH:mm}", HeadlineTone.Applied, lines, FooterOf(ticket), new[] { FullPlanLink });
        }

        /// <summary>A neutral headline that is only text (several rows selected): its first sentence, the rest under it. No links.</summary>
        public static Headline Plain(string text)
        {
            var lines = new List<string>();
            var (headline, tone) = Reasoned(text, "", lines, HeadlineTone.Neutral);
            return new Headline("", "", null, headline, tone, lines, null, Array.Empty<HeadlineLink>());
        }

        /// <summary>"new" for an added file, "deleted" for a deleted one, else null.</summary>
        public static string? BadgeOf(FileChange change) => change switch { FileChange.Added => "new", FileChange.Deleted => "deleted", _ => null };

        private static string? FooterOf(Ticket? ticket) => ticket == null ? null : $"#{ticket.Id} “{ticket.Summary}”";

        /// <summary>The first sentence of <paramref name="reason"/> as the headline (else <paramref name="fallback"/>), what follows it as a line.</summary>
        private static (string Text, HeadlineTone Tone) Reasoned(string? reason, string fallback, List<string> lines, HeadlineTone tone)
        {
            if (string.IsNullOrWhiteSpace(reason)) return (fallback, tone);
            var (first, rest) = FirstSentence(reason);
            if (rest.Length > 0) lines.Add(rest);
            return (first, tone);
        }

        /// <summary>
        /// Splits at the first full stop that ends a sentence (followed by a space and a capital or bracket, so "REC.FIELD"
        /// and "record.yaml is" stay whole). The headline loses its full stop; a text of one sentence keeps its own ending.
        /// </summary>
        internal static (string Lead, string Remainder) FirstSentence(string text)
        {
            text = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            for (int i = 0; i + 2 < text.Length; i++)
            {
                if (text[i] == '.' && text[i + 1] == ' ' && (char.IsUpper(text[i + 2]) || text[i + 2] is '(' or '"' or '+'))
                    return (text[..i], text[(i + 2)..]);
            }
            return (text, "");
        }

        /// <summary>"Create record X" → "create record X"; a first word in capitals (SQL, a definition's name) is left alone.</summary>
        private static string LowerFirst(string operation)
        {
            if (operation.Length == 0 || !char.IsUpper(operation[0])) return operation;
            if (operation.Length > 1 && !char.IsLower(operation[1])) return operation;
            return char.ToLowerInvariant(operation[0]) + operation[1..];
        }

        private static string Ago(TimeSpan age)
        {
            if (age.TotalMinutes < 1) return "just now";
            if (age.TotalMinutes < 60) return $"{(int)age.TotalMinutes} min ago";
            if (age.TotalHours < 24) return $"{(int)age.TotalHours} h ago";
            return $"{(int)age.TotalDays} d ago";
        }
    }
}
