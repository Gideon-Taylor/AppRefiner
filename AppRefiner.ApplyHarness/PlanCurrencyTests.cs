using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;
using AppRefiner.ProjectSync;

// The Apply confirmation describes what will be saved: an item whose file moved on since it was planned (the agent
// edited it and submitted it again while review was open) is planned again before anything of it is shown or applied,
// and Apply refuses a plan that isn't the one the confirmation listed.
static class PlanCurrencyTests
{
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    public static int Run()
    {
        fails = 0;
        Console.WriteLine("==== PlanCurrencyTests");
        WithRoot(ResubmittedDefinitionIsPlannedAgain);
        WithRoot(MovedContentFileMakesThePlanStale);
        WithRoot(StalePlanIsNotApplied);
        WithRoot(CycleMemberAndEditorItemGoStaleToo);
        WithRoot(FileWrittenWhilePlannedIsStale);
        BuiltPlanMustBeTheConfirmedOne();
        WithRoot(OnlyASubmittedStaleChangeIsPlannedAgain);
        PreflightTwoCreatesInANewPackage();
        PreflightPackageEmptiedByItsLastDelete();
        PreflightRefusesWhatChanged();
        return fails;
    }

    static void WithRoot(Action<string> test)
    {
        string root = Path.Combine(Path.GetTempPath(), "ar-plan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { test(root); }
        catch (Exception ex) { Check(false, $"{test.Method.Name} threw {ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            try
            {
                foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(root, true);
            }
            catch { }
        }
    }

    static void Write(string root, string path, string text)
    {
        string full = SyncPaths.Absolute(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    static Ticket Submit(CodeAssistSession session, params string[] paths) =>
        session.Tickets.Create("s", paths.Select(p => (p, ReviewState.HashOf(session.Root, p))).ToList());

    /// <summary>A session folder with a baseline commit, as Start Session leaves it.</summary>
    static CodeAssistSession Synced(string root)
    {
        var session = new CodeAssistSession(root, "ZZ_PC", null!);
        session.Repository.Ensure();
        Directory.CreateDirectory(Path.Combine(root, SyncPaths.MetaDir));
        File.WriteAllText(SyncPaths.Absolute(root, SyncPaths.ManifestFile), new SyncManifest().Serialize());
        Write(root, ".docs/readme.md", "synced\n");
        session.Repository.CommitBaseline("baseline");
        return session;
    }

    static IDataManager Db() => FakeDb.Create(new() { ["PSDBFIELD"] = new(), ["PSRECFIELD"] = new() });

    const string Field = "fields/ZZ_PC_FLD.yaml";

    static string FieldYaml(int length, string longName) =>
        $"field: ZZ_PC_FLD\ntype: char\nlength: {length}\ndescription: A field\nlabels:\n- id: ZZ_PC_FLD\n  long: {longName}\n  short: Fld\n  default: true\n";

    static ReviewItem Only(List<ReviewItem> items, string path) => items.Single(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));

    // The gap: the agent edits a submitted definition and submits it again while review is open. The restamp moves the
    // pin to the new content, so Apply's pin check passes, but the plan on screen is the old file's.
    static void ResubmittedDefinitionIsPlannedAgain(string root)
    {
        var session = Synced(root);
        var db = Db();
        Write(root, Field, FieldYaml(12, "First Label"));
        Submit(session, Field);
        var items = ReviewPlanner.Plan(session, session.Repository.Changes(), db);
        var item = Only(items, Field);
        var shown = item.Managed!.Operations.ToList();
        Console.WriteLine("  planned: " + string.Join(" | ", shown));
        Check(item.Managed.CanApply && item.CanApply && !item.PlanStale && !ReviewPlanner.HasStalePlan(items),
            "a submitted definition, just planned: its plan is current and it can be applied");
        Check(shown.Any(o => o.Contains("12")) && item.Reviewed.Sha256 == ReviewState.HashOf(root, Field), "its operations are the file's (length 12), pinned to the file's hash");

        // Nothing moved: a restamp leaves the plan current.
        ReviewPlanner.Restamp(session, items);
        Check(!item.PlanStale && item.CanApply, "a restamp with nothing changed leaves the plan current");

        // The agent edits it and submits it again (review open: only the restamp runs).
        Write(root, Field, FieldYaml(20, "Second Label"));
        Submit(session, Field);
        bool changed = ReviewPlanner.Restamp(session, items);
        Check(item.Submission == Submission.Submitted && item.Reviewed.Sha256 == ReviewState.HashOf(root, Field), "resubmitted: submitted again, and the pin is the new content");
        Check(item.Managed.Operations.SequenceEqual(shown), "resubmitted: the item still carries the old file's plan (what the confirmation would list)");
        Check(item.PlanStale && ReviewPlanner.HasStalePlan(items), "resubmitted: the restamp says its plan is stale (review plans again)");
        Check(changed, "resubmitted: the restamp counts as a change (what can be applied changed)");
        Check(!item.CanApply, "resubmitted: not appliable until it's planned again, so no confirmation can be shown for it");
        Check(item.Details().Contains("changed since it was checked"), $"resubmitted: its details say so ({item.Details().Split('\n').Last()})");
        var headline = ReviewHeadline.For(item, "Field", "ZZ_PC_FLD", null, _ => null);
        Check(headline.Text == "This changed since it was checked" && headline.Links.Any(l => l.Text == "Check again") && item.StatusText == "Changed: checking" &&
              ReviewNaming.StatusKind(item) == ReviewNaming.Waiting,
            $"resubmitted: the row and the headline say it changed, not Ready (\"{headline.Text}\", {item.StatusText})");

        // What review does on seeing that: plan again.
        items = ReviewPlanner.Plan(session, session.Repository.Changes(), db);
        item = Only(items, Field);
        Console.WriteLine("  planned again: " + string.Join(" | ", item.Managed!.Operations));
        Check(!item.PlanStale && !ReviewPlanner.HasStalePlan(items) && item.CanApply, "planned again: current, and appliable");
        Check(!item.Managed.Operations.SequenceEqual(shown) && item.Managed.Operations.Any(o => o.Contains("20")) && !item.Managed.Operations.Any(o => o.Contains("12")),
            "planned again: the operations reflect the new file (length 20, not 12)");
        var atApply = ManagedDefinitions.Plan(session, item.File, db)!;
        Check(ManagedApplier.RefuseUnlessConfirmed(atApply, item.Managed.Fingerprint) == null, "planned again: the plan Apply builds is the one review shows");
    }

    static ReviewItem Managed(string path, IManagedDefinition type, string name, params string[] contentFiles)
    {
        var plan = new ManagedPlan(type, name, ManagedAction.Create) { Program = "x" };
        plan.Operations.Add("create " + name);
        plan.ContentFiles.AddRange(contentFiles);
        return new ReviewItem(new ChangedFile(path, FileChange.Added), ReviewCategory.Definition) { Managed = plan, Readiness = Readiness.Ready, Status = ReviewStatus.Pending };
    }

    // A view's record.yaml saves its view.sql: view.sql resubmitted moves the record's pin too, and its plan is stale.
    static void MovedContentFileMakesThePlanStale(string root)
    {
        const string Rec = "records/ZZ_VW/record.yaml", Sql = "records/ZZ_VW/view.sql";
        var session = new CodeAssistSession(root, "ZZ_PC", null!);
        Write(root, Rec, "record: ZZ_VW\ntype: view\n");
        Write(root, Sql, "SELECT OPRID FROM PSOPRDEFN");
        var rec = Managed(Rec, new RecordDefinitionChanges(), "ZZ_VW", Sql);
        var items = new List<ReviewItem> { rec };
        Submit(session, Rec, Sql);
        ReviewPlanner.Restamp(session, items);
        Check(!rec.PlanStale && rec.CanApply, "first stamp of a planned item: its plan is current");
        Write(root, Sql, "SELECT OPRID FROM PSOPRDEFN WHERE 1 = 0");
        Submit(session, Sql);
        bool changed = ReviewPlanner.Restamp(session, items);
        Check(rec.Reviewed.ContentHash(Sql) == ReviewState.HashOf(root, Sql) && rec.Reviewed.Sha256 == ReviewState.HashOf(root, Rec),
            "view.sql resubmitted: record.yaml's own hash is the same, its pinned view.sql moved");
        Check(rec.PlanStale && changed && !rec.CanApply, "view.sql resubmitted: the record's plan is stale, and it isn't appliable until planned again");
    }

    // A stale plan is out of every Apply's scope: the rounds take only what can be applied.
    static void StalePlanIsNotApplied(string root)
    {
        const string A = "fields/ZZ_A.yaml", B = "fields/ZZ_B.yaml";
        var session = new CodeAssistSession(root, "ZZ_PC", null!);
        Write(root, A, "field: ZZ_A\n");
        Write(root, B, "field: ZZ_B\n");
        var a = Managed(A, new FieldDefinitionChanges(), "ZZ_A");
        var b = Managed(B, new FieldDefinitionChanges(), "ZZ_B");
        var items = new List<ReviewItem> { a, b };
        Submit(session, A, B);
        ReviewPlanner.Restamp(session, items);
        var scope = new HashSet<string>(new[] { A, B }, StringComparer.OrdinalIgnoreCase);
        var none = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Check(ApplyOrder.NextRound(items, scope, none).Count == 2 && ReviewNaming.ApplyAllReady(items).Count == 2, "both current: both in the round, both counted by Apply All Ready");
        Write(root, A, "field: ZZ_A\nlength: 4\n");
        Submit(session, A);
        ReviewPlanner.Restamp(session, items);
        var round = ApplyOrder.NextRound(items, scope, none);
        Check(round.Count == 1 && round[0] == b && ReviewNaming.ApplyAllReady(items).Single() == b,
            "one resubmitted: only the other is in the round (and in Apply All Ready) until review plans again");
    }

    // Programs: a cycle member saved by AppRefiner, and one that goes into App Designer's editor. Their readiness and
    // warnings come from the content too, so a moved pin makes them stale the same way.
    static void CycleMemberAndEditorItemGoStaleToo(string root)
    {
        const string A = "app_packages/ZZ_P/A.pcode", B = "app_packages/ZZ_P/B.pcode", E = "records/ZZ_R/ZZ_F/FieldChange.pcode";
        var session = new CodeAssistSession(root, "ZZ_PC", null!);
        foreach (string p in new[] { A, B, E }) Write(root, p, "one");
        ReviewItem Class(string name, string path, string other)
        {
            var keys = new ProgramKeys(new[] { (PSCLASSID.APPLICATION_PACKAGE, "ZZ_P"), (PSCLASSID.APPLICATION_CLASS, name), (PSCLASSID.METHOD, "OnExecute") });
            var plan = new ManagedPlan(new PeopleCodeChanges(keys), "ZZ_P:" + name, ManagedAction.Update) { Program = "x" };
            plan.Operations.Add("save ZZ_P:" + name);
            plan.CycleWith.Add(other);
            return new ReviewItem(new ChangedFile(path, FileChange.Modified), ReviewCategory.Code) { Managed = plan, Readiness = Readiness.Ready, Status = ReviewStatus.Pending };
        }
        var a = Class("A", A, B);
        var b = Class("B", B, A);
        var editorKeys = new ProgramKeys(new[] { (PSCLASSID.RECORD, "ZZ_R"), (PSCLASSID.FIELD, "ZZ_F"), (PSCLASSID.METHOD, "FieldChange") });
        var editor = new ReviewItem(new ChangedFile(E, FileChange.Modified), ReviewCategory.Code) { Program = editorKeys, Readiness = Readiness.Ready, Status = ReviewStatus.Pending };
        var items = new List<ReviewItem> { a, b, editor };
        Submit(session, A, B, E);
        ReviewPlanner.Restamp(session, items);
        Check(a.CanApply && b.CanApply && editor.CanApply && !ReviewPlanner.HasStalePlan(items), "a cycle and an editor change, stamped: all appliable");

        Write(root, B, "two");
        Submit(session, B);
        ReviewPlanner.Restamp(session, items);
        Check(b.PlanStale && !b.CanApply && !a.PlanStale, "cycle member resubmitted: its plan is stale (the other member's own file didn't move)");
        var scope = new HashSet<string>(new[] { A, B }, StringComparer.OrdinalIgnoreCase);
        Check(ApplyOrder.NextRound(items, scope, new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Count == 0,
            "cycle member resubmitted: the cycle isn't in any round until review plans again (it goes whole or not at all)");

        Write(root, E, "two");
        Submit(session, E);
        ReviewPlanner.Restamp(session, items);
        Check(editor.PlanStale && !editor.CanApply && ReviewPlanner.HasStalePlan(items), "editor change resubmitted: stale too (its warnings were the old content's)");
    }

    // The file is written between the planner reading it and the stamp: the stamp is the new content's, the plan the
    // old one's, and no later restamp would see a move. Plan compares with the hashes it took before planning.
    static void FileWrittenWhilePlannedIsStale(string root)
    {
        var session = Synced(root);
        Write(root, Field, FieldYaml(12, "First Label"));
        Submit(session, Field);
        var changes = session.Repository.Changes();
        var before = ReviewPlanner.HashesBeforePlanning(session, changes);
        var items = new List<ReviewItem> { Managed(Field, new FieldDefinitionChanges(), "ZZ_PC_FLD") }; // planned from the first content
        Write(root, Field, FieldYaml(20, "Second Label"));                                           // ...then written
        Submit(session, Field);
        ReviewPlanner.Restamp(session, items);
        Check(!items[0].PlanStale, "the first stamp alone can't tell the plan is older than the file");
        ReviewPlanner.MarkPlansOlderThan(items, before);
        Check(items[0].PlanStale && !items[0].CanApply, "compared with the hash from before planning: stale");

        var current = new List<ReviewItem> { Managed(Field, new FieldDefinitionChanges(), "ZZ_PC_FLD") };
        ReviewPlanner.Restamp(session, current);
        ReviewPlanner.MarkPlansOlderThan(current, ReviewPlanner.HashesBeforePlanning(session, changes));
        Check(!current[0].PlanStale && current[0].CanApply, "a file that didn't move while it was planned: current");
    }

    // Fix round 1, Important 2: every save of a file the agent is still working on must not re-plan the whole list.
    static void OnlyASubmittedStaleChangeIsPlannedAgain(string root)
    {
        const string A = "fields/ZZ_A.yaml";
        var session = new CodeAssistSession(root, "ZZ_PC", null!);
        Write(root, A, "field: ZZ_A\n");
        var a = Managed(A, new FieldDefinitionChanges(), "ZZ_A");
        var items = new List<ReviewItem> { a };
        Submit(session, A);
        ReviewPlanner.Restamp(session, items);
        Check(!ReviewPlanner.NeedsReplan(items), "current: nothing to plan again");
        Write(root, A, "field: ZZ_A\nlength: 4\n"); // the agent saves, and hasn't submitted
        ReviewPlanner.Restamp(session, items);
        Check(a.PlanStale && a.Submission == Submission.ChangedSinceSubmit && !a.CanApply, "saved, not submitted: stale all the same, and not appliable");
        Check(!ReviewPlanner.NeedsReplan(items), "saved, not submitted: review doesn't plan again for it (it can't be applied anyway)");
        Write(root, A, "field: ZZ_A\nlength: 5\n"); // and saves again
        ReviewPlanner.Restamp(session, items);
        Check(a.PlanStale && !ReviewPlanner.NeedsReplan(items), "saved again: still nothing planned");
        Submit(session, A);
        bool changed = ReviewPlanner.Restamp(session, items);
        Check(changed && a.PlanStale && a.IsSubmitted && !a.CanApply && ReviewPlanner.NeedsReplan(items), "submitted: now review plans again, before it can be applied");

        var held = Managed(A, new FieldDefinitionChanges(), "ZZ_A");
        held.PlanStale = true;
        held.Submission = Submission.Held;
        Check(ReviewPlanner.NeedsReplan(new[] { held }), "a stale change the developer holds is planned again too (it could be applied)");
    }

    // ---- The pre-flight: confirmed plans are compared once, before the Apply changes anything.

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }

    static string ClassPath(string package, string cls) => $"app_packages/{package}/{cls}.pcode";

    /// <summary>The plan of a class file against <paramref name="db"/>, as ManagedDefinitions.Plan builds it (<paramref name="disk"/>: the .pcode files in the folder).</summary>
    static ManagedPlan ClassPlan(IDataManager db, ISet<string> disk, string package, string cls, bool delete)
    {
        var keys = new ProgramKeys(new[] { (PSCLASSID.APPLICATION_PACKAGE, package), (PSCLASSID.APPLICATION_CLASS, cls), (PSCLASSID.METHOD, "OnExecute") });
        return new AppClassChanges(keys).Plan(new ManagedContext(ClassPath(package, cls), delete ? "class X\nend-class;\n" : null, delete ? null : "class X\nend-class;\n",
            db, _ => null, _ => false, folder => disk.Where(f => f.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList()));
    }

    static ReviewItem ClassItem(ManagedPlan plan, string package, string cls, bool delete) =>
        new(new ChangedFile(ClassPath(package, cls), delete ? FileChange.Deleted : FileChange.Added), ReviewCategory.Code)
        { Managed = plan, Readiness = Readiness.Ready, Status = ReviewStatus.Pending, Submission = Submission.Submitted };

    // The review's Critical: two new classes in one new package. Both plans list "Create application package"; once the
    // first is applied the second's plan, built again by its own Apply, doesn't. Compared there, it was refused.
    static void PreflightTwoCreatesInANewPackage()
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>> { ["PSPACKAGEDEFN"] = new(), ["PSAPPCLASSDEFN"] = new(), ["PSPCMPROG"] = new() };
        var db = FakeDb.Create(tables);
        var disk = new HashSet<string>(new[] { ClassPath("ZZ_NP", "A"), ClassPath("ZZ_NP", "B") }, StringComparer.OrdinalIgnoreCase);
        ManagedPlan Build(ReviewItem i) => ClassPlan(db, disk, "ZZ_NP", Path.GetFileNameWithoutExtension(i.Path), delete: false);
        var a = ClassItem(ClassPlan(db, disk, "ZZ_NP", "A", false), "ZZ_NP", "A", false);
        var b = ClassItem(ClassPlan(db, disk, "ZZ_NP", "B", false), "ZZ_NP", "B", false);
        Console.WriteLine("  confirmed B: " + string.Join(" | ", b.Managed!.Operations));
        Check(a.Managed!.Operations.Contains("Create application package ZZ_NP") && b.Managed.Operations.Contains("Create application package ZZ_NP"),
            "two new classes in a new package: the confirmation lists the package under both");
        var confirmed = new[] { a, b }.ToDictionary(i => i.Path, i => i.Managed!.Fingerprint, StringComparer.OrdinalIgnoreCase);
        string? Confirmed(ReviewItem i) => confirmed.TryGetValue(i.Path, out string? f) ? f : null;

        var refused = ManagedApplier.Preflight(new[] { a, b }, Confirmed, _ => null, Build);
        Check(refused.Count == 0, $"pre-flight, before anything ran: both plans are the confirmed ones ({string.Join("; ", refused.Values)})");

        // Round 1 applies A: the package and the class exist now.
        tables["PSPACKAGEDEFN"].Add(R("PACKAGEROOT", "ZZ_NP", "PACKAGEID", "ZZ_NP", "QUALIFYPATH", ".", "PACKAGELEVEL", "0"));
        tables["PSAPPCLASSDEFN"].Add(R("PACKAGEROOT", "ZZ_NP", "QUALIFYPATH", ":", "APPCLASSID", "A"));
        var rebuilt = Build(b);
        Console.WriteLine("  B after A:   " + string.Join(" | ", rebuilt.Operations));
        Check(rebuilt.CanApply && rebuilt.Operations.SequenceEqual(new[] { "Create class ZZ_NP:B" }), "after the first class: the second's plan no longer creates the package");
        Check(ManagedApplier.RefuseUnlessConfirmed(rebuilt, confirmed[b.Path]) != null, "…so comparing it now would refuse a change nobody touched (why the comparison isn't made here)");
        Check(!AppliersTakeAConfirmedPlan(), "the appliers take no confirmed plan: nothing is compared once the Apply has begun");
    }

    /// <summary>Whether ManagedApplier.ApplyAsync or CycleApplier.ApplyAsync still has a parameter for a confirmed plan.</summary>
    static bool AppliersTakeAConfirmedPlan() =>
        new[] { typeof(ManagedApplier), typeof(CycleApplier) }
            .SelectMany(t => t.GetMethods().Where(m => m.Name == "ApplyAsync"))
            .SelectMany(m => m.GetParameters())
            .Any(p => p.Name!.Contains("confirmed", StringComparison.OrdinalIgnoreCase));

    // The other half: every class of a package deleted. Only the last one's plan, built once the others are gone, deletes the package.
    static void PreflightPackageEmptiedByItsLastDelete()
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPACKAGEDEFN"] = new() { R("PACKAGEROOT", "ZZ_OLD", "PACKAGEID", "ZZ_OLD", "QUALIFYPATH", ".", "PACKAGELEVEL", "0") },
            ["PSAPPCLASSDEFN"] = new()
            {
                R("PACKAGEROOT", "ZZ_OLD", "QUALIFYPATH", ":", "APPCLASSID", "X"),
                R("PACKAGEROOT", "ZZ_OLD", "QUALIFYPATH", ":", "APPCLASSID", "Y"),
            },
            ["PSPCMPROG"] = new(),
        };
        var db = FakeDb.Create(tables);
        var disk = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // the agent deleted both files
        ManagedPlan Build(ReviewItem i) => ClassPlan(db, disk, "ZZ_OLD", Path.GetFileNameWithoutExtension(i.Path), delete: true);
        var x = ClassItem(ClassPlan(db, disk, "ZZ_OLD", "X", true), "ZZ_OLD", "X", true);
        var y = ClassItem(ClassPlan(db, disk, "ZZ_OLD", "Y", true), "ZZ_OLD", "Y", true);
        Console.WriteLine("  confirmed Y: " + string.Join(" | ", y.Managed!.Operations));
        Check(x.Managed!.CanApply && y.Managed.CanApply && !x.Managed.Operations.Concat(y.Managed.Operations).Any(o => o.Contains("left empty")),
            "both classes of a package deleted: neither confirmed plan deletes the package (the other class is still there)");
        var confirmed = new[] { x, y }.ToDictionary(i => i.Path, i => i.Managed!.Fingerprint, StringComparer.OrdinalIgnoreCase);

        var refused = ManagedApplier.Preflight(new[] { x, y }, i => confirmed[i.Path], _ => null, Build);
        Check(refused.Count == 0, $"pre-flight, before anything ran: both plans are the confirmed ones ({string.Join("; ", refused.Values)})");

        tables["PSAPPCLASSDEFN"].RemoveAll(r => r["APPCLASSID"] == "X"); // round 1 deletes X
        var rebuilt = Build(y);
        Console.WriteLine("  Y after X:   " + string.Join(" | ", rebuilt.Operations));
        Check(rebuilt.CanApply && rebuilt.Operations.Contains("Delete application package ZZ_OLD (left empty)"), "after the first delete: the last class's plan also deletes the package");
        Check(ManagedApplier.RefuseUnlessConfirmed(rebuilt, confirmed[y.Path]) != null, "…so comparing it now would refuse it");
    }

    // What the pre-flight is for: a plan that isn't the confirmed one before anything ran.
    static void PreflightRefusesWhatChanged()
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>> { ["PSPACKAGEDEFN"] = new(), ["PSAPPCLASSDEFN"] = new(), ["PSPCMPROG"] = new() };
        var db = FakeDb.Create(tables);
        var disk = new HashSet<string>(new[] { ClassPath("ZZ_NP", "A"), ClassPath("ZZ_NP", "B") }, StringComparer.OrdinalIgnoreCase);
        ManagedPlan Build(ReviewItem i) => ClassPlan(db, disk, "ZZ_NP", Path.GetFileNameWithoutExtension(i.Path), delete: false);
        var a = ClassItem(ClassPlan(db, disk, "ZZ_NP", "A", false), "ZZ_NP", "A", false);
        var b = ClassItem(ClassPlan(db, disk, "ZZ_NP", "B", false), "ZZ_NP", "B", false);
        var follows = ClassItem(ClassPlan(db, disk, "ZZ_NP", "C", false), "ZZ_NP", "C", false); // named in the confirmation, not listed with operations
        var confirmed = new[] { a, b }.ToDictionary(i => i.Path, i => i.Managed!.Fingerprint, StringComparer.OrdinalIgnoreCase);
        string? Confirmed(ReviewItem i) => confirmed.TryGetValue(i.Path, out string? f) ? f : null;

        // While the confirmation was up, someone created the package in App Designer: the files didn't move.
        tables["PSPACKAGEDEFN"].Add(R("PACKAGEROOT", "ZZ_NP", "PACKAGEID", "ZZ_NP", "QUALIFYPATH", ".", "PACKAGELEVEL", "0"));
        var refused = ManagedApplier.Preflight(new[] { a, b, follows }, Confirmed, _ => null, Build);
        Check(refused.Count == 2 && refused[a.Path] == "What applying Application class ZZ_NP:A would do has changed since you confirmed it: check it again before applying.",
            $"the database moved under the confirmation: each listed change is refused, saying what it would do changed ({string.Join("; ", refused.Select(r => r.Key + " = " + r.Value))})");
        Check(!refused.ContainsKey(follows.Path), "a change the confirmation only named has no confirmed plan: not compared");

        // The file moved (the agent resubmitted it): that is what is said, and the plan isn't built at all.
        int built = 0;
        refused = ManagedApplier.Preflight(new[] { a }, Confirmed, i => SubmissionGate.ChangedSinceReview(i.Managed!.Display), i => { built++; return Build(i); });
        Check(refused[a.Path] == "Application class ZZ_NP:A changed since you reviewed it: check it again before applying." && built == 0,
            $"the file moved: refused as changed since it was reviewed ({refused[a.Path]})");

        // A plan that can't be built is its own Apply's to report, and stops nothing else.
        tables["PSPACKAGEDEFN"].Clear();
        refused = ManagedApplier.Preflight(new[] { a, b }, Confirmed, _ => null, i => i == a ? throw new IOException("busy") : Build(i));
        Check(refused.Count == 0, "a plan that can't be built before applying is left to its own Apply");
    }

    // The comparison itself: the plan built from the files and the database as they are must be the confirmed one.
    static void BuiltPlanMustBeTheConfirmedOne()
    {
        ManagedPlan Plan(params string[] operations)
        {
            var plan = new ManagedPlan(new FieldDefinitionChanges(), "ZZ_PC_FLD", ManagedAction.Update) { Program = "x" };
            plan.Operations.AddRange(operations);
            return plan;
        }
        var confirmed = Plan("set length to 12", "set the long label of ZZ_PC_FLD to First Label");
        Check(confirmed.Fingerprint == Plan("set length to 12", "set the long label of ZZ_PC_FLD to First Label").Fingerprint && confirmed.Fingerprint.Length > 0,
            "two plans that do the same have the same fingerprint");
        Check(ManagedApplier.RefuseUnlessConfirmed(Plan("set length to 12", "set the long label of ZZ_PC_FLD to First Label"), confirmed.Fingerprint) == null,
            "the plan Apply builds does what was confirmed: applies");
        string? refusal = ManagedApplier.RefuseUnlessConfirmed(Plan("set length to 20", "set the long label of ZZ_PC_FLD to Second Label"), confirmed.Fingerprint);
        // The file is the reviewed one when plans are compared (its hash is checked first): the database moved, and the wording says so.
        Check(refusal == "What applying Field ZZ_PC_FLD would do has changed since you confirmed it: check it again before applying.", $"the plan Apply builds does something else: refused ({refusal})");
        Check(ManagedApplier.RefuseUnlessConfirmed(Plan("set length to 12"), confirmed.Fingerprint) != null, "one operation fewer: refused");
        Check(ManagedApplier.RefuseUnlessConfirmed(Plan("set the long label of ZZ_PC_FLD to First Label", "set length to 12"), confirmed.Fingerprint) != null,
            "the same operations in another order: refused (they run in order)");
        var delete = new ManagedPlan(new FieldDefinitionChanges(), "ZZ_PC_FLD", ManagedAction.Delete) { Program = "x" };
        delete.Operations.AddRange(confirmed.Operations);
        Check(ManagedApplier.RefuseUnlessConfirmed(delete, confirmed.Fingerprint) != null, "another action with the same lines: refused");
        Check(ManagedApplier.RefuseUnlessConfirmed(Plan("anything"), null) == null, "nothing confirmed for it (a change that follows in a later round): not compared");
        // An operation's text can hold a line break: two operations aren't one with a break in it.
        Check(Plan("a", "b").Fingerprint != Plan("a\nb").Fingerprint, "the fingerprint keeps operations apart");
    }
}
