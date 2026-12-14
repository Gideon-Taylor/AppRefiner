namespace AppRefiner.CodeAssist
{
    /// <summary>
    /// The order managed changes are applied in when several are applied at once: what's Ready goes first, review plans
    /// again, and whatever that made Ready goes next (definitions before the code that uses them, a class before the classes
    /// that import it, a program before the programs that declare its functions). Classes that import each other, or programs
    /// that declare each other's functions (a cycle of <see cref="AppRefiner.CodeAssist.Managed.ManagedPlan.Waiting"/>
    /// edges), never wait on each other: once nothing outside the cycle stops them they're Ready together and applied as one unit.
    /// </summary>
    public static class ApplyOrder
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

        /// <summary>
        /// Strongly connected groups (two or more) of managed items not done (pending, or applied into the editor after a
        /// member didn't compile) whose Waiting edges (<c>SatisfiedBy</c>) point at each other, each sorted by path; the groups
        /// in order of their first path.
        /// </summary>
        public static List<List<string>> Cycles(IReadOnlyList<ReviewItem> items)
        {
            var nodes = items.Where(i => i.Managed != null && i.Status != ReviewStatus.Done)
                .GroupBy(i => i.Path, Paths).ToDictionary(g => g.Key, g => g.First(), Paths);
            List<string> Edges(string path) => nodes[path].Managed!.Waiting
                .Select(w => w.SatisfiedBy).Where(s => s != null && nodes.ContainsKey(s)).Select(s => nodes[s!].Path)
                .Distinct(Paths).ToList();

            // Tarjan's algorithm, iterative (no recursion depth limit on long chains).
            int next = 0;
            var index = new Dictionary<string, int>(Paths);
            var low = new Dictionary<string, int>(Paths);
            var stack = new Stack<string>();
            var onStack = new HashSet<string>(Paths);
            var groups = new List<List<string>>();
            foreach (string start in nodes.Keys.OrderBy(p => p, Paths))
            {
                if (index.ContainsKey(start)) continue;
                var work = new Stack<(string Node, List<string> Edges, int At)>();
                void Visit(string n)
                {
                    index[n] = low[n] = next++;
                    stack.Push(n);
                    onStack.Add(n);
                    work.Push((n, Edges(n), 0));
                }
                Visit(start);
                while (work.Count > 0)
                {
                    var (node, edges, at) = work.Pop();
                    if (at < edges.Count)
                    {
                        work.Push((node, edges, at + 1));
                        string to = edges[at];
                        if (!index.ContainsKey(to)) Visit(to);
                        else if (onStack.Contains(to)) low[node] = Math.Min(low[node], index[to]);
                        continue;
                    }
                    if (work.Count > 0)
                    {
                        string parent = work.Peek().Node;
                        low[parent] = Math.Min(low[parent], low[node]);
                    }
                    if (low[node] != index[node]) continue;
                    var group = new List<string>();
                    string member;
                    do
                    {
                        member = stack.Pop();
                        onStack.Remove(member);
                        group.Add(member);
                    } while (!Paths.Equals(member, node));
                    if (group.Count >= 2) groups.Add(group.OrderBy(p => p, Paths).ToList());
                }
            }
            return groups.OrderBy(g => g[0], Paths).ToList();
        }

        /// <summary>
        /// For each cycle whose members wait on nothing outside it, and that nothing else stops (no problems, not open in an
        /// editor, not done, something to apply): drops the in-cycle Waiting, fills <c>CycleWith</c> with the other members and
        /// makes each member Ready (with warnings, if it has any). A cycle where any member also waits on something outside it
        /// stays Waiting until that's applied. A cycle with a member open in an editor stays Waiting, and the open members
        /// wait on the editor (<see cref="ReviewItem.WaitingOnEditor"/>: close it, check again).
        /// </summary>
        public static void MarkCycles(IReadOnlyList<ReviewItem> items)
        {
            var byPath = items.Where(i => i.Managed != null).GroupBy(i => i.Path, Paths).ToDictionary(g => g.Key, g => g.First(), Paths);
            foreach (var group in Cycles(items))
            {
                var inGroup = new HashSet<string>(group, Paths);
                var members = group.Select(p => byPath[p]).ToList();
                var open = members.Where(m => m.OpenInEditor).ToList();
                if (open.Count > 0)
                {
                    // Saving under an open editor would be overwritten or refused: wait for it to be closed (review only, not the plan).
                    foreach (var m in open.Where(m => m.Readiness == Readiness.Waiting && m.Managed!.Problems.Count == 0))
                    {
                        m.WaitingOnEditor = true;
                        // Keep what else it waits on (outside the cycle); its partners don't need saying.
                        bool outside = m.Managed!.Waiting.Any(w => w.SatisfiedBy == null || !inGroup.Contains(w.SatisfiedBy));
                        m.Reason = ReviewItem.OpenEditorReason(m.Program?.Display ?? m.Managed.Name) + (outside && m.Reason != null ? " " + m.Reason : "");
                    }
                    continue;
                }
                bool unblocked = members.All(m =>
                    m.Managed!.Problems.Count == 0 && m.Managed.Program != null && !m.WaitingOnEditor && m.Status != ReviewStatus.Done &&
                    m.Managed.Waiting.All(w => w.SatisfiedBy != null && inGroup.Contains(w.SatisfiedBy)));
                if (!unblocked) continue;
                foreach (var m in members)
                {
                    var plan = m.Managed!;
                    plan.Waiting.RemoveAll(w => w.SatisfiedBy != null && inGroup.Contains(w.SatisfiedBy));
                    var others = members.Where(o => o != m).ToList();
                    plan.CycleWith.Clear();
                    plan.CycleWith.AddRange(others.Select(o => o.Path));
                    m.Readiness = m.Warnings.Count > 0 ? Readiness.ReadyWithWarnings : Readiness.Ready;
                    m.Reason = null;
                    m.Notes.Add($"Applied together with {string.Join(", ", others.Select(o => o.Managed!.Name))} ({AppRefiner.CodeAssist.Managed.CycleApplier.Why(members.Select(x => x.Program))}): one is saved as a stub first.");
                }
            }
        }

        /// <summary>
        /// What to apply next: managed items in <paramref name="scope"/> that can be applied now (not done), skipping any in
        /// <paramref name="failed"/> or waiting on one. A cycle's members come together, one after another: all of them, or
        /// none if any member can't go or isn't in the scope (the scope is what the developer confirmed; nothing outside it
        /// is applied).
        /// </summary>
        public static IReadOnlyList<ReviewItem> NextRound(IReadOnlyList<ReviewItem> items, ISet<string> scope, ISet<string> failed)
        {
            var byPath = items.Where(i => i.Managed != null).GroupBy(i => i.Path, Paths).ToDictionary(g => g.Key, g => g.First(), Paths);
            bool Eligible(ReviewItem i) => i.Managed != null && i.CanApply && !Contains(failed, i.Path) &&
                                           !i.Managed.Waiting.Any(w => w.SatisfiedBy != null && Contains(failed, w.SatisfiedBy));
            var round = new List<ReviewItem>();
            var taken = new HashSet<string>(Paths);
            foreach (var item in items.Where(i => Contains(scope, i.Path)).OrderBy(i => i.Path, Paths))
            {
                if (taken.Contains(item.Path) || !Eligible(item)) continue;
                var cycle = item.Managed!.CycleWith;
                if (cycle.Count == 0)
                {
                    taken.Add(item.Path);
                    round.Add(item);
                    continue;
                }
                // The whole cycle or none of it: a member can't be saved without the others, and none is pulled in from outside the scope.
                var members = new[] { item.Path }.Concat(cycle).Distinct(Paths).OrderBy(p => p, Paths).ToList();
                if (!members.All(p => Contains(scope, p) && byPath.TryGetValue(p, out var m) && Eligible(m))) continue;
                foreach (string p in members)
                {
                    taken.Add(p);
                    round.Add(byPath[p]);
                }
            }
            return round;
        }

        /// <summary>
        /// Waiting managed items in <paramref name="scope"/> that applying the scope's Ready items would make Ready: every
        /// change they wait on is in the scope and is Ready or itself will follow (members of the same cycle don't count
        /// against each other; a cycle is listed only when all its members are in the scope). Only changes the agent submitted
        /// follow: one it is still working on stays behind, with whatever waits on it, and so does one the developer is fixing
        /// (<see cref="Submission.Held"/>: it is applied on its own, when it's Ready and they select it). For the
        /// confirmation's "will follow" list.
        /// </summary>
        public static IReadOnlyList<ReviewItem> WillFollow(IReadOnlyList<ReviewItem> items, ISet<string> scope)
        {
            var inScope = items.Where(i => i.Managed != null && Contains(scope, i.Path)).GroupBy(i => i.Path, Paths)
                .ToDictionary(g => g.Key, g => g.First(), Paths);
            var going = new HashSet<string>(inScope.Values.Where(i => i.CanApply).Select(i => i.Path), Paths);
            var cycleOf = new Dictionary<string, List<string>>(Paths);
            foreach (var group in Cycles(items))
                foreach (string p in group) cycleOf[p] = group;
            var candidates = inScope.Values.Where(i => i.Status != ReviewStatus.Done && i.Readiness == Readiness.Waiting && i.Submission == Submission.Submitted && i.WaitsOnUnsubmitted == null &&
                                                       !i.WaitingOnEditor && i.Managed!.Problems.Count == 0 && i.Managed.Waiting.Count > 0).ToList();
            var candidatePaths = new HashSet<string>(candidates.Select(c => c.Path), Paths);
            var follow = new List<ReviewItem>();
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (var item in candidates)
                {
                    if (going.Contains(item.Path)) continue;
                    var unit = cycleOf.TryGetValue(item.Path, out var g) ? g : new List<string> { item.Path };
                    var inUnit = new HashSet<string>(unit, Paths);
                    if (!unit.All(candidatePaths.Contains)) continue;
                    bool ok = unit.All(p => inScope[p].Managed!.Waiting.All(w =>
                        w.SatisfiedBy != null && (inUnit.Contains(w.SatisfiedBy) || going.Contains(w.SatisfiedBy))));
                    if (!ok) continue;
                    foreach (string p in unit)
                    {
                        going.Add(p);
                        follow.Add(inScope[p]);
                    }
                    changed = true;
                }
            }
            return follow.OrderBy(i => i.Path, Paths).ToList();
        }

        /// <summary>
        /// <paramref name="scope"/> plus every member of a cycle (<see cref="Cycles"/>, Ready or not) that has a member in it:
        /// a member can't be saved without the others, so applying one offers the whole cycle (an applied member included, say
        /// one that went into the editor after it didn't compile).
        /// </summary>
        public static HashSet<string> WithCycles(IReadOnlyList<ReviewItem> items, IEnumerable<string> scope)
        {
            var result = new HashSet<string>(scope, Paths);
            foreach (var item in items.Where(i => i.Managed is { CycleWith.Count: > 0 } && result.Contains(i.Path)).ToList())
                result.UnionWith(item.Managed!.CycleWith);
            foreach (var group in Cycles(items))
                if (group.Any(result.Contains)) result.UnionWith(group);
            return result;
        }

        /// <summary>
        /// What Apply All Ready leaves alone: a change the developer is fixing (<see cref="Submission.Held"/>: applied on its
        /// own, when they say so), and every member of a cycle that has one (a cycle goes whole or not at all).
        /// </summary>
        public static HashSet<string> HeldOut(IReadOnlyList<ReviewItem> items)
        {
            var held = new HashSet<string>(items.Where(i => i.Submission == Submission.Held).Select(i => i.Path), Paths);
            foreach (var item in items.Where(i => i.Managed is { CycleWith.Count: > 0 }).ToList())
                if (held.Contains(item.Path) || item.Managed!.CycleWith.Any(held.Contains))
                {
                    held.Add(item.Path);
                    held.UnionWith(item.Managed!.CycleWith);
                }
            foreach (var group in Cycles(items))
                if (group.Any(held.Contains)) held.UnionWith(group);
            return held;
        }

        /// <summary>
        /// The scope Apply All Ready's "will follow" list is worked out in: every pending managed change, with its cycles,
        /// except what <see cref="HeldOut"/> leaves alone. A change that waits on a held one doesn't follow: the held one
        /// isn't going.
        /// </summary>
        public static HashSet<string> ApplyAllScope(IReadOnlyList<ReviewItem> items)
        {
            var heldOut = HeldOut(items);
            return WithCycles(items, items.Where(i => i.Managed != null && i.Status == ReviewStatus.Pending && !heldOut.Contains(i.Path)).Select(i => i.Path));
        }

        private static bool Contains(ISet<string> set, string path) => set.Contains(path) || set.Any(s => Paths.Equals(s, path));
    }
}
