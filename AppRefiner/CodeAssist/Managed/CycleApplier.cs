using AppRefiner.Database;
using AppRefiner.Database.SqlProxy;
using AppRefiner.Metadata;
using System.Text;
using System.Text.RegularExpressions;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// Applies application classes that import each other, and programs that declare each other's functions (a cycle,
    /// <see cref="ApplyOrder.MarkCycles"/>), as one unit, the way a developer does it by hand: every new class is created
    /// empty first, every member but one is saved as a stub (<see cref="StubFor"/>: a class's declarations with empty bodies,
    /// a function program's function headers), the one with the fewest uses of the others is saved in full, then the rest in
    /// full. PeopleTools compiles each save and refuses a Declare Function whose program or function doesn't exist yet, so
    /// a function cycle can't be saved any other way (live on EP92U058: stub B, A in full, B in full). Each step is its own
    /// committed run. If a step fails, no class is left as a stub:
    /// a stubbed existing class gets its pre-Apply database text back (one whose text couldn't be read is left, and said so:
    /// never deleted), a stubbed new class loses its program (the empty class stays). Members saved in full before the
    /// failure stay saved and settle as usual. A run that throws (pipe or protocol error) is a failed step like any other.
    /// </summary>
    public static class CycleApplier
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

        /// <summary>
        /// One member: its file, its qualified class name (PKG:SUB:Class), the text to save (LF), whether Apply creates the
        /// class, and what the database had before the Apply (null for a new class, no program, or when it couldn't be read).
        /// <paramref name="NoProgramBefore"/>: an existing class known to have had no program (an added file whose class was
        /// created empty earlier), so restoring it deletes the stub's program.
        /// </summary>
        public sealed record Member(string Path, string QualifiedClass, string Text, bool IsNew, string? DatabaseText, bool NoProgramBefore = false)
        {
            /// <summary>
            /// The names the others use it by, for a program that isn't a class: the functions it defines. Null for a class
            /// (its qualified and bare class name; <see cref="QualifiedClass"/> is then PKG:SUB:Class).
            /// </summary>
            public IReadOnlyList<string>? Names { get; init; }
        }

        public enum StepKind
        {
            /// <summary>Create the new class empty (its packages and class).</summary>
            Create,
            /// <summary>Save the class's stub.</summary>
            Stub,
            /// <summary>Save the class in full.</summary>
            Full,
        }

        public sealed record Step(string Path, StepKind Kind);

        public enum RestoreKind
        {
            /// <summary>An existing class: save its pre-Apply database text again.</summary>
            SaveDatabaseText,
            /// <summary>A new class (or one known to have had no program): delete its program, leaving the empty class.</summary>
            DeleteProgram,
            /// <summary>An existing class whose earlier code couldn't be read: left as a stub (never deleted), and said so.</summary>
            CantRestore,
        }

        /// <summary>
        /// How often <paramref name="member"/>'s text uses the other members: a class's qualified name, or its bare class
        /// name, or a function program's function names (<see cref="Member.Names"/>), as a whole word (not part of a longer
        /// name, a variable or a qualified name). Case-insensitive.
        /// </summary>
        public static int Uses(Member member, IEnumerable<Member> others)
        {
            int uses = 0;
            foreach (var other in others)
            {
                if (Paths.Equals(other.Path, member.Path)) continue;
                var names = other.Names?.Where(n => n.Length > 0).ToList() ?? new List<string> { other.QualifiedClass, other.QualifiedClass.Split(':')[^1] };
                if (names.Count == 0) continue;
                var pattern = new Regex(@"(?<![\w:&%#])(?:" + string.Join("|", names.Select(Regex.Escape)) + @")(?![\w:])",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                uses += pattern.Matches(member.Text).Count;
            }
            return uses;
        }

        /// <summary>
        /// The stub a cycle member is saved as first: an application class's <see cref="ClassStub"/> without its Declare
        /// Function lines (its bodies are empty, so it needs no declared function, and a declared program may be a member not
        /// saved yet); any other program's <see cref="FunctionStub"/>. Null when it can't be made.
        /// </summary>
        public static string? StubFor(ProgramKeys program, string text)
        {
            if (program.Root != PSCLASSID.APPLICATION_PACKAGE) return FunctionStub.Build(text);
            return ClassStub.Build(text) is { } stub ? WithoutDeclares(stub) : null;
        }

        /// <summary>The text with each PeopleCode Declare Function statement cut out (and its semicolon), or null if it can't be parsed.</summary>
        private static string? WithoutDeclares(string text)
        {
            PeopleCodeParser.SelfHosted.PeopleCodeParser parser;
            PeopleCodeParser.SelfHosted.Nodes.ProgramNode program;
            try
            {
                parser = new PeopleCodeParser.SelfHosted.PeopleCodeParser(new PeopleCodeParser.SelfHosted.Lexing.PeopleCodeLexer(text).TokenizeAll());
                program = parser.ParseProgram();
            }
            catch (Exception ex)
            {
                Debug.Log($"CycleApplier: parsing a stub failed: {ex.Message}");
                return null;
            }
            if (parser.Errors.Count > 0) return null;
            var cuts = new List<(int Start, int End)>();
            foreach (var f in program.Functions.Where(f => f.FunctionType == PeopleCodeParser.SelfHosted.Nodes.FunctionType.PeopleCode))
            {
                if (f.FirstToken == null || f.LastToken == null) return null;
                int start = f.FirstToken.SourceSpan.Start.Index, end = f.LastToken.SourceSpan.End.Index;
                if (start < 0 || end > text.Length || end <= start) return null;
                int i = end;
                while (i < text.Length && (text[i] == ' ' || text[i] == '\t')) i++;
                if (i < text.Length && text[i] == ';') end = i + 1;
                // The line break after it too, so no blank line is left.
                if (end < text.Length && text[end] == '\r') end++;
                if (end < text.Length && text[end] == '\n') end++;
                cuts.Add((start, end));
            }
            if (cuts.Count == 0) return text;
            cuts.Sort((x, y) => x.Start.CompareTo(y.Start));
            var sb = new StringBuilder(text.Length);
            int at = 0;
            foreach (var (start, end) in cuts)
            {
                if (start < at) return null;
                sb.Append(text, at, start - at);
                at = end;
            }
            sb.Append(text, at, text.Length - at);
            return sb.ToString();
        }

        /// <summary>Why the members are a cycle, for messages: they import each other, declare each other's functions, or both.</summary>
        public static string Why(IEnumerable<ProgramKeys?> members)
        {
            var list = members.ToList();
            // Unknown (no program keys) counts as a class: cycles were classes only before declared functions.
            bool classes = list.All(m => m == null || m.Root == PSCLASSID.APPLICATION_PACKAGE);
            bool functions = list.All(m => m != null && m.Root != PSCLASSID.APPLICATION_PACKAGE);
            return classes ? "they import each other"
                : functions ? "they declare each other's functions"
                : "they depend on each other: imported classes and declared functions";
        }

        /// <summary>The member saved in full first (fewest uses of the others; ties in path order) and the stubbed rest, in path order.</summary>
        public static (string FullFirst, List<string> Stubs) Order(IReadOnlyList<Member> members)
        {
            var sorted = members.OrderBy(m => m.Path, Paths).ToList();
            var first = sorted.Select(m => (Member: m, Uses: Uses(m, sorted))).OrderBy(x => x.Uses).First().Member;
            return (first.Path, sorted.Where(m => m != first).Select(m => m.Path).ToList());
        }

        /// <summary>
        /// The runs, in order: create each new class, stub every member but the full-first one, save that one in full, then
        /// the rest in full (each group in path order).
        /// </summary>
        public static List<Step> Steps(IReadOnlyList<Member> members)
        {
            var sorted = members.OrderBy(m => m.Path, Paths).ToList();
            var (fullFirst, stubs) = Order(sorted);
            var steps = new List<Step>();
            steps.AddRange(sorted.Where(m => m.IsNew).Select(m => new Step(m.Path, StepKind.Create)));
            steps.AddRange(stubs.Select(p => new Step(p, StepKind.Stub)));
            steps.Add(new Step(fullFirst, StepKind.Full));
            steps.AddRange(stubs.Select(p => new Step(p, StepKind.Full)));
            return steps;
        }

        /// <summary>
        /// After a failure: every member that is still a stub (stubbed, not saved in full since), in path order, and how it's
        /// put back: an existing class's database text saved again, or the program of a new class (or one known to have had
        /// none) deleted. An existing class without its database text is never deleted: its code couldn't be read.
        /// </summary>
        public static List<(string Path, RestoreKind Kind)> RestorePlan(IReadOnlyList<Member> members, IEnumerable<string> stubbed, IEnumerable<string> fullSaved)
        {
            var stub = new HashSet<string>(stubbed, Paths);
            var full = new HashSet<string>(fullSaved, Paths);
            return members.Where(m => stub.Contains(m.Path) && !full.Contains(m.Path)).OrderBy(m => m.Path, Paths)
                .Select(m => (m.Path, m.IsNew ? RestoreKind.DeleteProgram
                    : m.DatabaseText != null ? RestoreKind.SaveDatabaseText
                    : m.NoProgramBefore ? RestoreKind.DeleteProgram
                    : RestoreKind.CantRestore))
                .ToList();
        }

        /// <summary>
        /// The %Metadata program that puts a stubbed class back: saves <paramref name="databaseText"/>, or with none deletes
        /// the program (already gone is OK). Generated code only SELECTs.
        /// </summary>
        public static string RestoreProgram(ProgramKeys program, string label, string? databaseText)
        {
            if (databaseText != null) return PeopleCodeSave.BuildSaveProgram(program, label, databaseText);
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step(label, "ArRestore1()");
            return MetadataTemplates.BuildProgram(new[] { "PeopleCodeProgram" }, Array.Empty<string>(),
                ProgramDeletion.DeleteFunction("ArRestore1", program, label, missingIsOk: true) + "\n" + script.Build());
        }

        private sealed record Prepared(ReviewItem Item, ManagedPlan Plan, Member Member, ProgramKeys Keys);

        /// <summary>
        /// Applies the cycle; runs off the UI thread. One result for the whole cycle (Applied only if every member was saved),
        /// with each member's own result in <see cref="ManagedApplyResult.Members"/>: a member that didn't compile carries
        /// <see cref="ManagedApplyResult.Compile"/> (with <see cref="ManagedApplyResult.NoSelection"/> when it was its stub).
        /// </summary>
        public static async Task<ManagedApplyResult> ApplyAsync(CodeAssistSession session, IReadOnlyList<ReviewItem> cycle)
        {
            var dataManager = session.AppDesigner.DataManager;
            if (dataManager?.IsConnected != true)
                return new ManagedApplyResult(false, "No database connection. Connect, then apply again.");
            var proxy = MetadataRunner.GetProxy(session.AppDesigner, out string failure);
            if (proxy == null) return new ManagedApplyResult(false, failure);

            var inCycle = new HashSet<string>(cycle.Select(i => i.Path), Paths);
            string names = string.Join(", ", cycle.OrderBy(i => i.Path, Paths).Select(i => i.Managed?.Name ?? i.Path));
            var prepared = new List<Prepared>();
            var results = new Dictionary<string, ManagedApplyResult>(Paths);
            var logs = new List<string>();
            var stubbed = new List<string>();
            var fullSaved = new List<string>();
            var restoreNotes = new List<string>();
            var restored = new List<string>();
            string? failedPath = null;
            ManagedApplyResult? failedResult = null;
            bool changed = false;

            await session.ResyncLock.WaitAsync().ConfigureAwait(false);
            try
            {
                // Plan every member again; the only Waiting allowed is on another member.
                foreach (var item in cycle.OrderBy(i => i.Path, Paths))
                {
                    var plan = ManagedDefinitions.Plan(session, item.File, dataManager);
                    if (plan == null) return new ManagedApplyResult(false, $"AppRefiner can't apply {item.Path}, so none of {names} was applied.");
                    var outside = plan.Waiting.Where(w => w.SatisfiedBy == null || !inCycle.Contains(w.SatisfiedBy)).ToList();
                    if (plan.Problems.Count > 0 || outside.Count > 0)
                        return new ManagedApplyResult(false, $"{plan.Display} can't be applied: " +
                            string.Join(" ", plan.Problems.Concat(outside.Select(w => w.Message))) + $" None of {names} was applied.");
                    if (plan.Program == null || plan.SavesProgram is not { } keys || plan.SubmittedText == null || !PeopleCodeChanges.Supports(keys))
                        return new ManagedApplyResult(false, $"{plan.Display} isn't a program AppRefiner can save, so none of {names} was applied.");
                    bool isClass = AppClassChanges.Supports(keys);

                    bool isNew = plan.SecondProgram != null;
                    byte[]? database = null;
                    if (!isNew)
                    {
                        if (plan.Action != ManagedAction.Create)
                        {
                            if (ManagedApplier.StaleMessage(session, item, dataManager, plan.Display, out database) is { } stale)
                                return new ManagedApplyResult(false, $"{stale} None of {names} was applied.");
                        }
                        else database = ReviewResolver.DatabaseFile(session, item, dataManager).Content;
                    }
                    string qualified = isClass ? string.Join(":", AppClassChanges.Packages(keys).Append(keys.Value(PSCLASSID.APPLICATION_CLASS)))
                        : CodeChecker.QualifiedName(keys);
                    // An added file of an existing class (or a new record program...): planning refused it if it had a program, so it has none.
                    var member = new Member(item.Path, qualified, plan.SubmittedText, isNew, database == null ? null : ReviewPlanner.Decode(database),
                        NoProgramBefore: !isNew && plan.Action == ManagedAction.Create)
                    { Names = isClass ? null : DeclaredFunctions.Defines(plan.SubmittedText).ToList() };
                    prepared.Add(new Prepared(item, plan, member, keys));
                }

                var open = OpenEditors.Read(session.AppDesigner);
                foreach (var p in prepared)
                    if (ManagedApplier.OpenEditorMessage(p.Plan, open) is { } openNow)
                        return new ManagedApplyResult(false, $"{openNow} None of {names} was applied.");

                var byPath = prepared.ToDictionary(p => p.Member.Path, Paths);
                var members = prepared.Select(p => p.Member).ToList();
                int n = 0;
                foreach (var step in Steps(members))
                {
                    var p = byPath[step.Path];
                    string display = p.Plan.Display;
                    n++;
                    try
                    {
                        if (step.Kind == StepKind.Create)
                        {
                            var created = ManagedApplier.RunProgram(proxy, p.Plan.Program!, p.Plan.PatchMode, step.Path, " (cycle: create)", $"Create {display}");
                            logs.Add($"Run {n} (create {p.Plan.Name}):\n{created.Log}");
                            if (!created.Ok)
                            {
                                (failedPath, failedResult) = (step.Path, new ManagedApplyResult(false, $"{display} not applied: creating the class failed ({created.Why}).", created.Log));
                                break;
                            }
                            changed = true;
                            continue;
                        }

                        string text = p.Member.Text;
                        if (step.Kind == StepKind.Stub)
                        {
                            string? stub = StubFor(p.Keys, text);
                            if (stub == null)
                            {
                                (failedPath, failedResult) = (step.Path, new ManagedApplyResult(false,
                                    $"{display} not applied: AppRefiner couldn't make its stub (its parser reports errors in it, or it defines no function)."));
                                break;
                            }
                            text = stub;
                        }
                        string what = step.Kind == StepKind.Stub ? "stub" : "full";
                        // An added file: its first save adds the program, so it refuses one that appeared since planning.
                        bool expectNew = p.Plan.Action == ManagedAction.Create && !stubbed.Contains(step.Path, Paths);
                        var saved = ManagedApplier.RunProgram(proxy, PeopleCodeSave.BuildSaveProgram(p.Keys, p.Plan.Name, text, expectNew), p.Plan.PatchMode,
                            step.Path, $" (cycle: {what})", $"Save {display} ({what})");
                        logs.Add($"Run {n} ({(step.Kind == StepKind.Stub ? "stub of" : "save")} {p.Plan.Name}):\n{saved.Log}");
                        if (saved.Ok)
                        {
                            changed = true;
                            (step.Kind == StepKind.Stub ? stubbed : fullSaved).Add(step.Path);
                            continue;
                        }

                        if (PeopleCodeSave.ParseCompileError(saved.Log) is { } compile)
                        {
                            failedResult = step.Kind == StepKind.Stub
                                ? new ManagedApplyResult(false, $"{display}'s stub (its declarations or function headers, with empty bodies) doesn't compile: {compile.Message}. " +
                                      "The program is in the editor to fix (the compiler's position refers to the stub, so nothing is selected).", saved.Log)
                                      { Compile = compile, NoSelection = true, SubmittedText = p.Plan.SubmittedText }
                                : new ManagedApplyResult(false, $"{display} doesn't compile: {compile.Message}. It's in the editor to fix.", saved.Log)
                                      { Compile = compile, SubmittedText = p.Plan.SubmittedText };
                        }
                        else if (PeopleCodeSave.IsAlreadyExists(saved.Log))
                            failedResult = new ManagedApplyResult(false, $"{display} not applied: it already exists in the database (created since review " +
                                "checked it). Get it (get_definition) and edit that instead.", saved.Log);
                        else failedResult = new ManagedApplyResult(false, $"{display} not applied: {saved.Why}.", saved.Log);
                        failedPath = step.Path;
                        break;
                    }
                    catch (Exception ex)
                    {
                        // A pipe or protocol error: this step failed (whatever ran before it stays committed); put the stubs back.
                        Debug.LogException(ex, $"CodeAssist: cycle step {step.Kind} of {step.Path} failed");
                        logs.Add($"Run {n} ({step.Kind} {p.Plan.Name}): failed: {ex.Message}");
                        // Whether this run committed is unknown: count it as a change (review plans again), and put a stub
                        // that may have been saved back too (saving the old text again, or deleting a missing program, is harmless).
                        changed = true;
                        if (step.Kind == StepKind.Stub) stubbed.Add(step.Path);
                        (failedPath, failedResult) = (step.Path, new ManagedApplyResult(false, $"{display} not applied: running it failed ({ex.Message})."));
                        break;
                    }
                }

                if (failedPath != null)
                {
                    try
                    {
                        Restore(proxy, members, byPath, stubbed, fullSaved, logs, restored, restoreNotes);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogException(ex, "CodeAssist: putting the cycle's stubs back failed");
                        var left = RestorePlan(members, stubbed, fullSaved).Where(r => !restored.Contains(r.Path, Paths)).Select(r => byPath[r.Path].Plan.Display).ToList();
                        restoreNotes.Add($"Putting the stubs back failed ({ex.Message})." +
                            (left.Count > 0 ? $" Still a stub in the database: {string.Join(", ", left)}. Fix {(left.Count == 1 ? "it" : "them")} in App Designer (the old version is the synced file)." : ""));
                    }
                }
            }
            finally
            {
                session.ResyncLock.Release();
            }

            // Settle what was saved in full, as a single Apply does: project insert for a new program, then read it back.
            foreach (string path in fullSaved)
            {
                var p = prepared.First(x => Paths.Equals(x.Member.Path, path));
                var notes = new List<string>();
                try
                {
                    if (p.Plan.Action == ManagedAction.Create)
                        notes.AddRange(await ManagedApplier.AddProgramToProjectAsync(session, path, p.Plan.Display, p.Keys).ConfigureAwait(false));
                    var settled = await ReviewResolver.MarkDoneAsync(session, p.Item).ConfigureAwait(false);
                    if (!settled.Resolved) notes.Add($"Reading it back didn't settle it: {settled.Message}");
                }
                catch (Exception ex)
                {
                    // Saved all the same: don't lose that with the exception.
                    Debug.LogException(ex, $"CodeAssist: settling {path} after the cycle failed");
                    notes.Add($"Settling it failed ({ex.Message}): Mark Done reads it back.");
                }
                results[path] = new ManagedApplyResult(true, $"Applied: {p.Plan.Display}. {string.Join(" ", notes)}".Trim());
            }
            if (failedPath != null && failedResult != null) results[failedPath] = failedResult with { ChangedDatabase = changed };
            foreach (var p in prepared.Where(p => !results.ContainsKey(p.Member.Path)))
                results[p.Member.Path] = new ManagedApplyResult(false, $"{p.Plan.Display} not applied: it can only be saved together with the others in its cycle.") { ChangedDatabase = changed };

            string log = string.Join("\n\n", logs);
            string why = Why(prepared.Count > 0 ? prepared.Select(p => (ProgramKeys?)p.Keys) : cycle.Select(i => i.Program));
            var plannedStubs = prepared.Count > 0 ? Order(prepared.Select(p => p.Member).ToList()).Stubs : new List<string>();
            string stubWho = string.Join(", ", prepared.Where(p => plannedStubs.Contains(p.Member.Path, Paths)).Select(p => p.Plan.Name));
            var ordered = prepared.Select(p => (p.Member.Path, results[p.Member.Path])).ToList();

            if (failedPath == null)
            {
                string memberNotes = string.Join(" ", ordered.Select(o => o.Item2.Message));
                return new ManagedApplyResult(true,
                    $"Applied {names} as a cycle ({why}): {stubWho} saved as a stub first, then each in full. {memberNotes}".Trim(), log)
                    { Members = ordered };
            }

            var message = new StringBuilder($"{names}: {why}, so they were applied as a cycle ({stubWho} to be saved as a stub first). ");
            // A compile failure's own message comes with the editor; anything else is said here.
            message.Append(failedResult!.Compile == null ? failedResult.Message : $"{Find(prepared, failedPath).Plan.Name} didn't compile.").Append(' ');
            if (restored.Count > 0) message.Append($"Put back as before (no stub left): {string.Join(", ", restored.Select(r => Find(prepared, r).Plan.Name))}. ");
            foreach (string note in restoreNotes) message.Append(note).Append(' ');
            if (fullSaved.Count > 0) message.Append($"Saved in full and kept: {string.Join(", ", fullSaved.Select(f => Find(prepared, f).Plan.Name))}. ");
            var notApplied = ordered.Where(o => !o.Item2.Applied && !Paths.Equals(o.Path, failedPath)).Select(o => Find(prepared, o.Path).Plan.Name).ToList();
            if (notApplied.Count > 0) message.Append($"Not applied: {string.Join(", ", notApplied)}.");
            return new ManagedApplyResult(false, message.ToString().Trim(), log) { ChangedDatabase = changed, Members = ordered };
        }

        private static Prepared Find(List<Prepared> prepared, string path) => prepared.First(p => Paths.Equals(p.Member.Path, path));

        /// <summary>
        /// Puts back every member still a stub (<see cref="RestorePlan"/>). A database text that doesn't compile yet (it uses
        /// another stubbed member's old members) is tried again once the others are back. Adds what was put back to
        /// <paramref name="restored"/>, and a note for each one that couldn't be.
        /// </summary>
        private static void Restore(SqlProxy proxy, IReadOnlyList<Member> members, Dictionary<string, Prepared> prepared,
            List<string> stubbed, List<string> fullSaved, List<string> logs, List<string> restored, List<string> notes)
        {
            var pending = RestorePlan(members, stubbed, fullSaved);
            for (int pass = 0; pass < 2 && pending.Count > 0; pass++)
            {
                var again = new List<(string Path, RestoreKind Kind)>();
                foreach (var (path, kind) in pending)
                {
                    var p = prepared[path];
                    if (kind == RestoreKind.CantRestore)
                    {
                        Debug.Log($"CodeAssist: couldn't put {path} back after the cycle failed: its earlier code couldn't be read; left as a stub");
                        notes.Add($"Couldn't restore {p.Plan.Display}: its earlier code couldn't be read, so it's left as a stub in the database. " +
                                  "Fix it in App Designer (its old version is the synced file).");
                        continue;
                    }
                    string program = RestoreProgram(p.Keys, p.Plan.Name, kind == RestoreKind.SaveDatabaseText ? p.Member.DatabaseText : null);
                    var run = ManagedApplier.RunProgram(proxy, program, p.Plan.PatchMode, path, " (cycle: restore)", $"Restore {p.Plan.Display}");
                    logs.Add($"Restore {p.Plan.Name} ({(kind == RestoreKind.SaveDatabaseText ? "database text" : "delete the stub's program")}):\n{run.Log}");
                    if (run.Ok) restored.Add(path);
                    else again.Add((path, kind));
                }
                pending = again;
            }
            foreach (var (path, _) in pending)
            {
                var p = prepared[path];
                Debug.Log($"CodeAssist: couldn't put {path} back after the cycle failed; it's left as a stub");
                notes.Add($"{p.Plan.Display} couldn't be put back and is left as a stub in the database: fix it in App Designer (its old version is the synced file).");
            }
        }
    }
}
