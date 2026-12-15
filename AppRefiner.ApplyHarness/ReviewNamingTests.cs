using AppRefiner.CodeAssist;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using RN = AppRefiner.CodeAssist.ReviewNaming;

/// <summary>Review's list: which group a changed file goes in, its readable name, the group headers, the summary and Copy list.</summary>
static class ReviewNamingTests
{
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    public static int Run()
    {
        fails = 0;
        Console.WriteLine("==== ReviewNamingTests");
        string root = Path.Combine(Path.GetTempPath(), "ar-naming-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Titles();
            GroupsAndNames(root);
            NamesFromItems(root);
            FoldersMatchSync(root);
            StatusKinds();
            Headers();
            Summaries();
            CopyLists();
            CappedLists();
            WindowSmoke();
        }
        catch (Exception ex) { Check(false, $"ReviewNamingTests threw {ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
        return fails;
    }

    static void Titles()
    {
        var expected = new[]
        {
            "App Classes", "Record PeopleCode", "Component PeopleCode", "Page PeopleCode", "Other PeopleCode", "Records", "Fields", "SQL Objects", "App Engines",
            "HTML", "Pages", "Components", "Menus", "Portal", "Permission Lists", "Roles", "Integration Broker", "Other Definitions", "Notes",
        };
        var groups = Enum.GetValues<ReviewGroup>();
        Check(groups.Length == expected.Length && groups.Select(RN.GroupTitle).SequenceEqual(expected),
            $"group titles, in display order ({string.Join(", ", groups.Select(RN.GroupTitle))})");
    }

    static void Is(string root, string path, ReviewGroup group, string name)
    {
        var d = RN.Describe(root, path, null);
        Check(d.Group == group && d.Name == name, $"{path} -> {group} \"{name}\" (got {d.Group} \"{d.Name}\")");
    }

    static void GroupsAndNames(string root)
    {
        Is(root, "app_packages/PKG/SUB/Class.pcode", ReviewGroup.AppClasses, "PKG:SUB:Class");
        Is(root, "records/REC/FIELD.FieldChange.pcode", ReviewGroup.RecordPeopleCode, "REC.FIELD  FieldChange");
        Is(root, "components/COMP.GBL/PreBuild.pcode", ReviewGroup.ComponentPeopleCode, "COMP.GBL  PreBuild");
        Is(root, "components/COMP.GBL/REC/FIELD.RowInit.pcode", ReviewGroup.ComponentPeopleCode, "COMP.GBL.REC.FIELD  RowInit");
        Is(root, "pages/MY_PAGE/Activate.pcode", ReviewGroup.PagePeopleCode, "MY_PAGE  Activate");
        Is(root, "component_interfaces/MY_CI/OnExecute.pcode", ReviewGroup.OtherPeopleCode, "MY_CI  OnExecute");
        Is(root, "menus/MY_MENU/BAR.ITEM.ItemSelected.pcode", ReviewGroup.OtherPeopleCode, "MY_MENU.BAR.ITEM  ItemSelected");
        // App Engine PeopleCode is in App Engines, PROGRAM.SECTION.STEP (PeopleCode) from the path (a section's market and platform left out).
        Is(root, "app_engines/MY_AE/MAIN.Step01.pcode", ReviewGroup.AppEngines, "MY_AE.MAIN.Step01 (PeopleCode)");
        Is(root, "app_engines/MY_AE/LOOP.USA.Oracle.Step03.pcode", ReviewGroup.AppEngines, "MY_AE.LOOP.Step03 (PeopleCode)");
        Is(root, "records/FOO/record.yaml", ReviewGroup.Records, "FOO");
        Is(root, "records/FOO/view.sql", ReviewGroup.Records, "FOO  view SQL");
        Is(root, "fields/MY_FIELD.yaml", ReviewGroup.Fields, "MY_FIELD");
        Is(root, "sql/MY_SQL.sql", ReviewGroup.SqlObjects, "MY_SQL");
        Is(root, "html/MY_HTML.html", ReviewGroup.Html, "MY_HTML");
        Is(root, "pages/MY_PAGE/page.yaml", ReviewGroup.Pages, "MY_PAGE");
        Is(root, "components/COMP.GBL/component.yaml", ReviewGroup.Components, "COMP.GBL");
        Is(root, "menus/MY_MENU/menu.yaml", ReviewGroup.Menus, "MY_MENU");
        Is(root, "portal_registry/EMPLOYEE/FOLDER_A/MY_CREF.yaml", ReviewGroup.Portal, "EMPLOYEE/MY_CREF");
        Is(root, "portal_registry/EMPLOYEE/FOLDER_A/_folder.yaml", ReviewGroup.Portal, "EMPLOYEE/FOLDER_A");
        Is(root, "permission_lists/MY_PL.yaml", ReviewGroup.PermissionLists, "MY_PL");
        Is(root, "roles/My Role.yaml", ReviewGroup.Roles, "My Role");
        // A role and a permission list often share a name: separate groups tell them apart.
        Is(root, "roles/MY_PL.yaml", ReviewGroup.Roles, "MY_PL");
        Is(root, "integration_broker/service_operations/MY_OP.yaml", ReviewGroup.IntegrationBroker, "MY_OP");
        Is(root, "integration_broker/documents/PKG/DOC.v1.yaml", ReviewGroup.IntegrationBroker, "PKG/DOC.v1");
        Is(root, "style_sheets/MY_CSS.css", ReviewGroup.OtherDefinitions, "style sheet MY_CSS");
        // App Engines: the program, each action's SQL as PROGRAM.SECTION.STEP (ACTION), anything else by its path below app_engines/.
        Is(root, "app_engines/MY_AE/program.yaml", ReviewGroup.AppEngines, "MY_AE");
        Is(root, "app_engines/MY_AE/MAIN.Step01.SQL.sql", ReviewGroup.AppEngines, "MY_AE.MAIN.Step01 (SQL)");
        Is(root, "app_engines/MY_AE/MAIN.Step02.DoSelect.sql", ReviewGroup.AppEngines, "MY_AE.MAIN.Step02 (DoSelect)");
        Is(root, "app_engines/MY_AE/LOOP.USA.Oracle.Step03.DoWhile.USA.Oracle.sql", ReviewGroup.AppEngines, "MY_AE.LOOP.Step03 (DoWhile)");
        Is(root, "app_engines/MY_AE/MAIN.section.yaml", ReviewGroup.AppEngines, "MY_AE/MAIN.section.yaml");
        Is(root, ".docs/plan.md", ReviewGroup.Notes, "plan.md");
        Is(root, ".docs/design/notes.md", ReviewGroup.Notes, "design/notes.md");
        Is(root, "README.txt", ReviewGroup.Notes, "README.txt");
        Is(root, "records\\FOO\\record.yaml", ReviewGroup.Records, "FOO");
        Is(root, ".refs/records/FOO/record.yaml", ReviewGroup.Records, "FOO  (.refs)");
        // A .pcode where sync puts none: no program, so the path says what it is.
        Is(root, "records/FOO/stray.pcode", ReviewGroup.RecordPeopleCode, "FOO/stray");
        Is(root, "scratch/thing.pcode", ReviewGroup.OtherPeopleCode, "scratch/thing");
    }

    static void NamesFromItems(string root)
    {
        ReviewItem Item(string path, ReviewCategory category = ReviewCategory.Code) => new(new ChangedFile(path, FileChange.Modified), category);
        var paths = new ProgramPaths(root);

        const string recPath = "records/REC/FIELD.SaveEdit.pcode";
        var rec = new ReviewItem(new ChangedFile(recPath, FileChange.Modified), ReviewCategory.Code) { Program = paths.Find(recPath, out _) };
        var d = RN.Describe(root, recPath, rec);
        Check(rec.Program != null && d.Group == ReviewGroup.RecordPeopleCode && d.Name == "REC.FIELD  SaveEdit", $"an item's record program: RECORD.FIELD  Event ({d.Name})");

        const string clsPath = "app_packages/PKG/Class.pcode";
        var cls = new ReviewItem(new ChangedFile(clsPath, FileChange.Added), ReviewCategory.Code) { Program = paths.Find(clsPath, out _) };
        d = RN.Describe(root, clsPath, cls);
        Check(d.Group == ReviewGroup.AppClasses && d.Name == "PKG:Class", $"an item's app class: its Display ({d.Name})");

        const string viewPath = "records/FOO/view.sql";
        var view = new ReviewItem(new ChangedFile(viewPath, FileChange.Modified), ReviewCategory.Code) { TextDefinition = TextDefinition.FromPath(viewPath, out _) };
        d = RN.Describe(root, viewPath, view);
        Check(view.TextDefinition != null && d.Group == ReviewGroup.Records && d.Name == "FOO  view SQL", $"a view's SQL reads the same with and without its item ({d.Name})");

        const string cssPath = "style_sheets/MY_CSS.css";
        var css = new ReviewItem(new ChangedFile(cssPath, FileChange.Modified), ReviewCategory.Code) { TextDefinition = TextDefinition.FromPath(cssPath, out _) };
        d = RN.Describe(root, cssPath, css);
        Check(d.Group == ReviewGroup.OtherDefinitions && d.Name == css.TextDefinition!.Display && d == RN.Describe(root, cssPath, null),
            $"a style sheet: its Display, the same with and without its item ({d.Name})");
        const string aePath = "app_engines/MY_AE/MAIN.Step01.SQL.sql";
        d = RN.Describe(root, aePath, new ReviewItem(new ChangedFile(aePath, FileChange.Modified), ReviewCategory.Code));
        Check(d == RN.Describe(root, aePath, null) && d.Group == ReviewGroup.AppEngines && d.Name == "MY_AE.MAIN.Step01 (SQL)",
            $"App Engine SQL: PROGRAM.SECTION.STEP (ACTION) from its path, the same with and without its item ({d.Group} {d.Name})");
        // App Engine PeopleCode: the same name pending (with the program's keys, as the manifest gives them) and as a history row.
        const string aePcode = "app_engines/MY_AE/MAIN.USA.Step01.pcode";
        var aeItem = new ReviewItem(new ChangedFile(aePcode, FileChange.Modified), ReviewCategory.Code)
        {
            Program = new ProgramKeys(new[] { (AppRefiner.Database.PSCLASSID.AEAPPLICATIONID, "MY_AE"), (AppRefiner.Database.PSCLASSID.AESECTION, "MAIN"),
                (AppRefiner.Database.PSCLASSID.MARKET, "USA"), (AppRefiner.Database.PSCLASSID.EFFDT, "1900-01-01"), (AppRefiner.Database.PSCLASSID.AESTEP, "Step01"),
                (AppRefiner.Database.PSCLASSID.METHOD, "OnExecute") }),
        };
        d = RN.Describe(root, aePcode, aeItem);
        var aeHistory = RN.Describe(root, aePcode, null);
        Check(d == aeHistory && d.Group == ReviewGroup.AppEngines && d.Name == "MY_AE.MAIN.Step01 (PeopleCode)",
            $"App Engine PeopleCode: PROGRAM.SECTION.STEP (PeopleCode), pending ({d.Group} {d.Name}) and in history ({aeHistory.Group} {aeHistory.Name})");
        const string aeProgram = "app_engines/MY_AE/program.yaml";
        d = RN.Describe(root, aeProgram, new ReviewItem(new ChangedFile(aeProgram, FileChange.Modified), ReviewCategory.Definition));
        Check(d == RN.Describe(root, aeProgram, null) && d.Group == ReviewGroup.AppEngines && d.Name == "MY_AE",
            $"App Engine program: its name, the same with and without its item ({d.Group} {d.Name})");

        const string fieldPath = "fields/MY_FIELD.yaml";
        var field = Item(fieldPath, ReviewCategory.Definition);
        field.Managed = new AppRefiner.CodeAssist.Managed.ManagedPlan(new AppRefiner.CodeAssist.Managed.FieldDefinitionChanges(), "MY_FIELD_NAME", AppRefiner.CodeAssist.Managed.ManagedAction.Create);
        d = RN.Describe(root, fieldPath, field);
        Check(d.Group == ReviewGroup.Fields && d.Name == "MY_FIELD_NAME", $"a managed definition: the plan's Name ({d.Name})");

        d = RN.Describe(root, ".docs/changes.md", Item(".docs/changes.md", ReviewCategory.Other));
        Check(d.Group == ReviewGroup.Notes && d.Name == "changes.md", $"a note item: relative to .docs/ ({d.Name})");
    }

    /// <summary>The folders the grouping reads are the ones sync and the managed types write.</summary>
    static void FoldersMatchSync(string root)
    {
        ReviewGroup G(string path) => RN.Describe(root, path, null).Group;
        Check(G(RecordSyncHandler.PathFor("R")) == ReviewGroup.Records, "RecordSyncHandler.PathFor -> Records");
        Check(G(FieldSyncHandler.PathFor("F")) == ReviewGroup.Fields, "FieldSyncHandler.PathFor -> Fields");
        Check(G(PageSyncHandler.PathFor("P")) == ReviewGroup.Pages, "PageSyncHandler.PathFor -> Pages");
        Check(G(ComponentSyncHandler.PathFor("C", "GBL")) == ReviewGroup.Components, "ComponentSyncHandler.PathFor -> Components");
        Check(G(AppRefiner.CodeAssist.Managed.MenuChanges.PathFor("M")) == ReviewGroup.Menus, "MenuChanges.PathFor -> Menus");
        Check(G(AppRefiner.CodeAssist.Managed.SqlObjectChanges.PathFor("S")) == ReviewGroup.SqlObjects, "SqlObjectChanges.PathFor -> SQL Objects");
        Check(G(AppRefiner.CodeAssist.Managed.HtmlObjectChanges.PathFor("H")) == ReviewGroup.Html, "HtmlObjectChanges.PathFor -> HTML");
        Check(G(RoleSyncHandler.PathFor("Role")) == ReviewGroup.Roles, "RoleSyncHandler.PathFor -> Roles");
        Check(G(PermissionListSyncHandler.PathFor("PL")) == ReviewGroup.PermissionLists, "PermissionListSyncHandler.PathFor -> Permission Lists");
        Check(G(AppRefiner.CodeAssist.Managed.ContentReferenceChanges.PathFor("EMPLOYEE", new[] { "A" }, "CREF")) == ReviewGroup.Portal &&
              G(AppRefiner.CodeAssist.Managed.PortalFolderChanges.PathFor("EMPLOYEE", new[] { "A" }, "FOLDER")) == ReviewGroup.Portal, "content reference and portal folder paths -> Portal");
        var folder = RN.Describe(root, AppRefiner.CodeAssist.Managed.PortalFolderChanges.PathFor("EMPLOYEE", new[] { "A" }, "FOLDER"), null);
        Check(folder.Name == "EMPLOYEE/FOLDER", $"a portal folder's file names the folder ({folder.Name})");
        Check(G(AppRefiner.CodeAssist.Managed.ServiceOperationChanges.PathFor("OP")) == ReviewGroup.IntegrationBroker, "ServiceOperationChanges.PathFor -> Integration Broker");
        Check(G(AppEngineLayout.ProgramPath("AE")) == ReviewGroup.AppEngines && RN.Describe(root, AppEngineLayout.ProgramPath("AE"), null).Name == "AE",
            "AppEngineLayout.ProgramPath -> App Engines, named for the program");
        string aeSql = AppEngineLayout.SqlPath("AE", AppEngineLayout.SectionStem("MAIN", "GBL", ""), "Step01", AppEngineLayout.SqlActionName("S")!,
            new AppRefiner.Database.Models.SqlDefinitionVariant("GBL", "", "1900-01-01", "select 1"));
        var aeSqlName = RN.Describe(root, aeSql, null);
        Check(aeSqlName.Group == ReviewGroup.AppEngines && aeSqlName.Name == "AE.MAIN.Step01 (SQL)", $"AppEngineLayout.SqlPath -> App Engines, AE.MAIN.Step01 (SQL) ({aeSql}: {aeSqlName.Name})");
        string aePc = AppEngineLayout.PeopleCodePath("AE", "MAIN", "GBL", "", "Step01");
        Check(G(aePc) == ReviewGroup.AppEngines && RN.Describe(root, aePc, null).Name == "AE.MAIN.Step01 (PeopleCode)",
            $"AppEngineLayout.PeopleCodePath -> App Engines, AE.MAIN.Step01 (PeopleCode) ({aePc})");
        string aePcSuffixed = AppEngineLayout.PeopleCodePath("AE", "MAIN", "USA", "2", "Step01");
        Check(G(aePcSuffixed) == ReviewGroup.AppEngines && RN.Describe(root, aePcSuffixed, null).Name == "AE.MAIN.Step01 (PeopleCode)",
            $"AppEngineLayout.PeopleCodePath with a market and platform -> AE.MAIN.Step01 (PeopleCode) ({aePcSuffixed}: {RN.Describe(root, aePcSuffixed, null).Name})");
        Check(G(SyncPaths.NotesDir + "/x.md") == ReviewGroup.Notes, "SyncPaths.NotesDir -> Notes");
        Check(G(AppRefiner.CodeAssist.Managed.DeclaredFunctions.PathFor("R", "F", "FieldFormula")) == ReviewGroup.RecordPeopleCode, "a record program's path -> Record PeopleCode");
    }

    static void StatusKinds()
    {
        ReviewItem Make(Submission s, Readiness r = Readiness.Ready, ReviewStatus status = ReviewStatus.Pending, ReviewCategory c = ReviewCategory.Code, string path = "records/R/F.FieldChange.pcode") =>
            new(new ChangedFile(path, FileChange.Modified), c) { Readiness = r, Status = status, Submission = s };
        Check(RN.StatusKind(Make(Submission.Submitted)) == RN.Ready && RN.StatusKind(Make(Submission.Submitted, Readiness.ReadyWithWarnings)) == RN.Warning &&
              RN.StatusKind(Make(Submission.Submitted, Readiness.Waiting)) == RN.Waiting, "kind: ready, warning and waiting when submitted");
        Check(RN.StatusKind(Make(Submission.NotSubmitted)) == RN.Working && RN.StatusKind(Make(Submission.ChangedSinceSubmit)) == RN.Working &&
              RN.StatusKind(Make(Submission.Returned)) == RN.Returned, "kind: working for unsubmitted, returned for sent back");
        var held = Make(Submission.Held);
        Check(RN.StatusKind(held) == RN.Fixing, "kind: fixing for Held");
        var stamped = Make(Submission.ChangedSinceSubmit);
        stamped.Hold = new SessionLedger.Hold("x", null, DateTime.UtcNow, false);
        Check(RN.StatusKind(stamped) == RN.Working, "kind: a hold stamped on a file that changed since submit is still working (keyed on Submission)");
        var inEditor = Make(Submission.Submitted, status: ReviewStatus.Applied);
        Check(RN.StatusKind(inEditor) == RN.InEditor && inEditor.StatusText == "In editor, unsaved", $"kind: in editor, and the status reads \"In editor, unsaved\" ({inEditor.StatusText})");
        var waits = Make(Submission.Submitted);
        waits.WaitsOnUnsubmitted = "records/R/view.sql";
        Check(RN.StatusKind(waits) == RN.Waiting && waits.StatusText == "Waiting", "kind: waiting on an unsubmitted file is Waiting");
        Check(RN.StatusKind(Make(Submission.Submitted, Readiness.Manual)) == RN.Other, "kind: By hand is none of the counted kinds");

        var note = Make(Submission.NotSubmitted, Readiness.Review, c: ReviewCategory.Other, path: ".docs/plan.md");
        Check(note.StatusText == "To read" && RN.StatusKind(note) == RN.ToRead, $"a .docs/ note is To read whatever its submission state ({note.StatusText})");
        var other = Make(Submission.NotSubmitted, Readiness.Review, c: ReviewCategory.Other, path: "notes.txt");
        Check(other.StatusText == "Agent working…" && RN.StatusKind(other) == RN.Working, $"another file the agent hasn't submitted is still its work ({other.StatusText})");
        other.Submission = Submission.Submitted;
        Check(other.StatusText == "To read" && RN.StatusKind(other) == RN.ToRead, $"submitted, it's To read ({other.StatusText})");
        var definition = Make(Submission.Submitted, Readiness.Review, c: ReviewCategory.Definition, path: "queries/Q.yaml");
        Check(definition.StatusText == "Review" && RN.StatusKind(definition) == RN.Other, $"a definition to review keeps Review ({definition.StatusText})");

        var code = Make(Submission.NotSubmitted);
        Check(code.ReadyToApply && !code.CanApply, "ReadyToApply: ready code the agent hasn't submitted (Mark Done still asks)");
        Check(!Make(Submission.Submitted, Readiness.Waiting).ReadyToApply && !Make(Submission.Submitted, c: ReviewCategory.Other).ReadyToApply, "ReadyToApply: not when waiting, not for notes");
    }

    static void Headers()
    {
        var kinds = Enumerable.Repeat(RN.Ready, 5).Append(RN.Warning).Concat(Enumerable.Repeat(RN.Waiting, 3)).Concat(Enumerable.Repeat(RN.Working, 13))
            .Append(RN.Returned).Append(RN.Applied);
        string header = RN.GroupHeader(ReviewGroup.AppClasses, kinds);
        Check(header == "App Classes · 24 · 6 ready · 3 waiting · 14 working · 1 applied", $"header: warnings count with ready, sent back with working, zeros left out ({header})");
        header = RN.GroupHeader(ReviewGroup.Notes, new[] { RN.ToRead, RN.ToRead });
        Check(header == "Notes · 2 · 2 to read", $"header: to read ({header})");
        header = RN.GroupHeader(ReviewGroup.Records, new[] { RN.ToRead, RN.Applied, RN.InEditor, RN.Fixing, RN.Working, RN.Waiting, RN.Ready, RN.Other });
        Check(header == "Records · 8 · 1 ready · 1 waiting · 1 working · 1 fixing · 1 in editor · 1 applied · 1 to read",
            $"header: the order, in editor apart from applied, other kinds only in the total ({header})");
        Check(RN.GroupHeader(ReviewGroup.Fields, new[] { RN.Other }) == "Fields · 1", "header: nothing but the total when no kind is counted");
        header = RN.GroupHeader(ReviewGroup.AppEngines, new[] { RN.Ready, RN.Applied });
        Check(header == "App Engines · 2 · 1 ready · 1 applied", $"header: App Engines ({header})");
    }

    static void Summaries()
    {
        var kinds = Enumerable.Repeat(RN.Ready, 13).Append(RN.Warning).Concat(Enumerable.Repeat(RN.Waiting, 5)).Concat(Enumerable.Repeat(RN.Working, 29))
            .Concat(Enumerable.Repeat(RN.Applied, 2));
        string summary = RN.Summary(kinds);
        Check(summary == "50 changes · 14 ready to apply · 5 waiting · 29 the agent is still working on · 2 applied", $"summary ({summary})");
        Check(RN.Summary(new[] { RN.Ready }) == "1 change · 1 ready to apply", $"summary: one change ({RN.Summary(new[] { RN.Ready })})");
        summary = RN.Summary(new[] { RN.Fixing, RN.InEditor, RN.ToRead, RN.Returned, RN.Other });
        Check(summary == "5 changes · 1 the agent is still working on · 1 yours to fix · 1 in the editor, unsaved · 1 to read", $"summary: the other parts ({summary})");
        Check(RN.Summary(Array.Empty<string>()) == "No changes to review. The agent's changes show up here as it makes them.", "summary: nothing to review");
    }

    static void CopyLists()
    {
        string text = RN.CopyList(new[]
        {
            (ReviewGroup.Records, "FOO", FileChange.Added),
            (ReviewGroup.AppClasses, "PKG:B", FileChange.Modified),
            (ReviewGroup.AppClasses, "PKG:A", FileChange.Added),
            (ReviewGroup.Records, "BAR", FileChange.Deleted),
            (ReviewGroup.Html, "MY_HTML", FileChange.Modified),
            (ReviewGroup.AppEngines, "MY_AE", FileChange.Modified),
            (ReviewGroup.SqlObjects, "MY_SQL", FileChange.Added),
            (ReviewGroup.Roles, "SAME", FileChange.Modified),
            (ReviewGroup.PermissionLists, "SAME", FileChange.Added),
        });
        string expected = "App Classes\r\n  changed  PKG:B\r\n  new  PKG:A\r\n\r\nRecords\r\n  new  FOO\r\n  deleted  BAR\r\n" +
            "\r\nSQL Objects\r\n  new  MY_SQL\r\n\r\nApp Engines\r\n  changed  MY_AE\r\n\r\nHTML\r\n  changed  MY_HTML\r\n" +
            "\r\nPermission Lists\r\n  new  SAME\r\n\r\nRoles\r\n  changed  SAME\r\n";
        Check(text == expected, $"copy list: a block per group in display order, rows in the order given ({text.Replace("\r\n", "|")})");
        Check(RN.CopyList(Array.Empty<(ReviewGroup, string, FileChange)>()) == "", "copy list: nothing gives an empty text");
    }

    /// <summary>The lists in review's confirmations: at most 12 entries, then "…and N more".</summary>
    static void CappedLists()
    {
        var names = Enumerable.Range(1, 30).Select(i => $"ZZ_{i}").ToList();
        string text = RN.Bullets(names);
        var lines = text.Split('\n').Skip(1).ToList();
        Check(text.StartsWith("\n  - ZZ_1\n") && lines.Count == 13 && lines[11] == "  - ZZ_12" && lines[12] == "  …and 18 more",
            $"capped list: 12 entries, then \"…and 18 more\" ({text.Replace("\n", "|")})");
        Check(RN.Bullets(names.Take(12).ToList()) == string.Concat(names.Take(12).Select(n => "\n  - " + n)), "capped list: 12 entries, all listed, no \"more\" line");
        Check(RN.Bullets(names.Take(13).ToList()).EndsWith("\n  - ZZ_12\n  …and 1 more"), "capped list: 13 entries, the 13th counted");
        Check(RN.Bullets(names, 3) == "\n  - ZZ_1\n  - ZZ_2\n  - ZZ_3\n  …and 27 more", "capped list: another limit");
        Check(RN.Bullets(Array.Empty<string>()) == "", "capped list: nothing, no text");
    }

    // ---- The review window itself, built and filled without being shown (no database, no App Designer).

    const string OldClass = "app_packages/PKG/Old.pcode", NewClass = "app_packages/PKG/New.pcode", RecordProgram = "records/REC/FIELD.FieldChange.pcode",
        FieldFile = "fields/ZZ_F.yaml", Note = ".docs/plan.md";

    static void WindowSmoke()
    {
        string root = Path.Combine(Path.GetTempPath(), "ar-review-window-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Exception? failure = null;
        // Controls want a single-threaded apartment with its own message pump.
        var thread = new Thread(() =>
        {
            try { WindowSmokeCore(root); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) Check(false, $"review window smoke threw {failure.GetType().Name}: {failure.Message}\n{failure.StackTrace}");
        try
        {
            foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(root, true);
        }
        catch { }
    }

    static void Write(CodeAssistSession session, string path, string text)
    {
        string full = SyncPaths.Absolute(session.Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    static T Field<T>(object owner, string name) where T : class =>
        (T)owner.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(owner)!;

    static void Pump(Func<bool> until, int milliseconds = 15000)
    {
        var limit = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (!until() && DateTime.UtcNow < limit)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
    }

    static void WindowSmokeCore(string root)
    {
        var session = new CodeAssistSession(root, "ZZ_W", null!);
        session.Repository.Ensure();
        Write(session, OldClass, "class Old\nend-class;\n");
        Write(session, RecordProgram, "/* one */\n");
        session.Repository.CommitBaseline("baseline");
        session.Ledger.Begin(session.Repository.BaselineId!);
        // Settled this session: the agent's change to Old, saved and read back.
        Write(session, OldClass, "class Old\n   method Added();\nend-class;\n");
        SessionHistory.CommitSettled(session, new[] { OldClass }, _ => TicketOutcome.Accepted, "settled");
        // Still in review: a class the agent is working on, a submitted record program and field, and a note.
        Write(session, NewClass, "class New\nend-class;\n");
        Write(session, RecordProgram, "/* two */\n");
        Write(session, FieldFile, "field: ZZ_F\n");
        Write(session, Note, "the plan\n");
        SubmissionGate.TreatAsSubmitted(session.Tickets, root, new[] { RecordProgram, FieldFile }, TicketOrigin.Agent, "record and field");

        using var window = new AppRefiner.Dialogs.CodeAssistReviewWindow(session, IntPtr.Zero);
        // The setting is the harness's own (user settings are per executable); it's put back all the same.
        var tabs = Field<TabControl>(window, "listTabs");
        var reviewTab = Field<TabPage>(window, "reviewTab");
        var appliedTab = Field<TabPage>(window, "appliedTab");
        var reviewList = Field<ListView>(window, "reviewList");
        var appliedList = Field<ListView>(window, "appliedList");
        try
        {
            // The tab that's showing decides which list the window acts on.
            ListView list = reviewList;
            void ShowTab(TabPage page) { tabs.SelectedTab = page; list = page == appliedTab ? appliedList : reviewList; Application.DoEvents(); }
            var summary = Field<Label>(window, "summaryLabel");
            var diff = Field<RichTextBox>(window, "diffBox");
            var details = Field<AppRefiner.Dialogs.ReviewDetailsPanel>(window, "detailsPanel");
            string Headline() => details.Current is { } h ? $"[{h.TypeTag}] {h.Name} ({h.Badge}): \"{h.Text}\" {h.Tone} [{string.Join(" | ", h.Lines)}] {h.Footer} links {string.Join(",", h.Links.Select(l => l.Action))}" : "(nothing)";
            string FullPlan(object row) => (string)window.GetType().GetMethod("FullPlanText", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, new[] { row.GetType() })!
                .Invoke(window, new[] { row })!;
            // The pane is laid out to its width: every visible part inside it, none over another, and its row as tall as it asks.
            // The window isn't shown, so Visible is false for everything in it: whether a control itself is set visible.
            var getState = typeof(Control).GetMethod("GetState", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            object visibleState = Enum.ToObject(getState.GetParameters()[0].ParameterType, 2);
            bool Shown(Control c) => (bool)getState.Invoke(c, new[] { visibleState })!;
            string? PaneFault()
            {
                var parts = details.Controls.Cast<Control>().Where(Shown).ToList();
                if (parts.FirstOrDefault(c => c.Left < 0 || c.Right > details.ClientSize.Width || c.Top < 0) is { } outside) return $"\"{outside.Text}\" at {outside.Bounds} runs outside {details.ClientSize}";
                var over = (from a in parts from b in parts where a != b && a.Bounds.IntersectsWith(b.Bounds) select $"\"{a.Text}\" {a.Bounds} over \"{b.Text}\" {b.Bounds}").FirstOrDefault();
                if (over != null) return over;
                if (details.Height != details.PaneHeightFor(details.Width)) return $"height {details.Height}, wants {details.PaneHeightFor(details.Width)} at width {details.Width}";
                if (parts.Count == 0) return "nothing is shown";
                if (details.Height < 84 || details.Height > details.HeightLimit) return $"height {details.Height} outside 84-{details.HeightLimit}";
                return diff.Top >= details.Bottom && diff.Height > 100 ? null : $"diff {diff.Bounds} under pane {details.Bounds}";
            }
            var apply = Field<Button>(window, "applyButton");
            var reject = Field<Button>(window, "rejectButton");
            var done = Field<Button>(window, "doneButton");
            var applyAll = Field<Button>(window, "applyAllButton");
            var applyReady = Field<Button>(window, "applyReadyButton");
            var copy = Field<Button>(window, "copyListButton");
            Check(list.Columns.Count == 2 && list.Columns[0].Text == "Name" && list.Columns[1].Text == "Status" && list.Columns[1].Width == 150,
                $"window: the list has Name and Status columns ({string.Join(", ", list.Columns.Cast<ColumnHeader>().Select(c => $"{c.Text} {c.Width}"))})");
            Check(tabs.TabPages.Count == 2 && reviewList.Parent == reviewTab && appliedList.Parent == appliedTab && copy.Parent == applyAll.Parent,
                "window: the lists are on In Review and Applied tabs; Copy List with the other buttons");

            // Not shown (it would take the focus on every run): its handles are made all the same, so the list selects.
            typeof(Control).GetMethod("CreateControl", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, new[] { typeof(bool) })!
                .Invoke(window, new object[] { true });
            Check(list.IsHandleCreated && !window.Visible, "window: built with its handles, not shown");
            // What Copy List would copy (the clipboard itself is the developer's: the harness leaves it alone).
            string CopyListText() => RN.CopyList((List<(ReviewGroup Group, string Name, FileChange Change)>)window.GetType()
                .GetMethod("CopyListRows", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(window, null)!);

            var load = window.LoadAsync();
            Pump(() => load.IsCompleted);
            Check(load.IsCompletedSuccessfully, $"window: the changes load ({load.Exception?.GetBaseException().Message})");

            string Rows() => string.Join(" | ", reviewList.Items.Cast<ListViewItem>().Concat(appliedList.Items.Cast<ListViewItem>()).Select(r => $"{r.Group?.Header} / {r.Text} / {r.SubItems[1].Text}"));
            var headers = reviewList.Groups.Cast<ListViewGroup>().Select(g => g.Header).ToList();
            Check(headers.SequenceEqual(new[] { "App Classes · 1 · 1 working", "Record PeopleCode · 1 · 1 waiting", "Fields · 1 · 1 waiting", "Notes · 1 · 1 to read" }),
                $"window: In Review has a group per type that has rows, in order, with its counts ({string.Join(" | ", headers)})");
            var appliedHeaders = appliedList.Groups.Cast<ListViewGroup>().Select(g => g.Header).ToList();
            Check(appliedHeaders.SequenceEqual(new[] { "App Classes · 1 · 1 applied" }), $"window: Applied has the same grouping ({string.Join(" | ", appliedHeaders)})");
            Check(reviewList.Groups.Cast<ListViewGroup>().Concat(appliedList.Groups.Cast<ListViewGroup>()).All(g => g.CollapsedState == ListViewGroupCollapsedState.Expanded),
                "window: the groups can be collapsed, and start expanded");
            Check(reviewTab.Text == "In Review (4)" && appliedTab.Text == "Applied (1)" && tabs.SelectedTab == reviewTab, $"window: the tabs count their rows, In Review first ({reviewTab.Text}, {appliedTab.Text})");
            ListViewItem Row(string name) => reviewList.Items.Cast<ListViewItem>().Concat(appliedList.Items.Cast<ListViewItem>()).First(r => r.Text == name);
            var names = reviewList.Items.Cast<ListViewItem>().Select(r => r.Text).ToList();
            Check(names.SequenceEqual(new[] { "PKG:New", "REC.FIELD  FieldChange", "ZZ_F", "plan.md" }) && appliedList.Items.Count == 1,
                $"window: readable names; the applied row is on its own tab ({Rows()})");
            var working = Row("PKG:New");
            Check(working.SubItems[1].Text == "Agent working…" && working.ForeColor == Color.FromArgb(95, 99, 104) && working.Font.Italic && working.SubItems[1].Font.Italic &&
                  working.ToolTipText == NewClass + " (new)", $"window: a file the agent is working on is grey and italic, its tooltip the path ({working.SubItems[1].Text}, {working.ToolTipText})");
            var waiting = Row("REC.FIELD  FieldChange");
            Check(waiting.SubItems[1].Text == "Waiting" && waiting.SubItems[1].ForeColor == Color.FromArgb(179, 38, 30) && !waiting.Font.Italic && waiting.ToolTipText == RecordProgram,
                $"window: a waiting change is red ({waiting.SubItems[1].Text})");
            Check(Row("plan.md").SubItems[1].Text == "To read" && Row("plan.md").SubItems[1].ForeColor == SystemColors.WindowText, "window: a note reads To read, in the default colour");
            var applied = Row("PKG:Old");
            Check(applied.Tag is SessionLedger.SettledEntry && applied.SubItems[1].Text == "Applied" && applied.SubItems[1].ForeColor == Color.FromArgb(0, 90, 200) &&
                  applied.Group?.Header.StartsWith("App Classes") == true && applied.ToolTipText == OldClass, "window: a settled change is an Applied row (blue) in its group, tagged with its history entry");
            Check(summary.Text == "5 changes · 2 waiting · 1 the agent is still working on · 1 applied · 1 to read", $"window: the summary ({summary.Text})");
            Check(applyAll.Text == "Apply All" && !applyAll.Enabled && applyReady.Text == "Apply Ready" && !applyReady.Enabled,
                $"window: nothing ready, so Apply Ready and Apply All have no count ({applyReady.Text}, {applyAll.Text})");

            // The applied row: its diff, and nothing to apply, reject or mark done.
            ShowTab(appliedTab);
            list.SelectedItems.Clear();
            applied.Selected = true;
            Pump(() => diff.Text.Contains("method Added"), 5000);
            Check(diff.Text.Contains("+    method Added();") && !diff.Text.Contains("New file"), $"window: an applied row shows its diff, before the agent's change to what was read back ({diff.Text.Replace("\n", "|")})");
            var shown = details.Current;
            Check(shown is { TypeTag: "App Classes", Name: "PKG:Old", Badge: null, Tone: HeadlineTone.Applied } && shown.Text.StartsWith("Applied ") && shown.Text.Length == "Applied 00:00".Length &&
                  shown.Lines.SequenceEqual(new[] { "as the agent wrote it" }) && shown.Links.Select(l => l.Action).SequenceEqual(new[] { "fullPlan" }),
                $"window: an applied row's headline ({Headline()})");
            string plan = FullPlan(applied.Tag!);
            Check(plan.Contains("App Classes: PKG:Old") && plan.Contains("Applied ") && plan.Contains(OldClass), $"window: an applied row's full plan keeps the old details ({plan.Replace("\r\n", "|")})");
            Check(PaneFault() == null, $"window: the details pane fits an applied row's headline ({PaneFault()})");

            Check(!apply.Enabled && !reject.Enabled && !done.Enabled, "window: Apply, Reject and Mark Done are off for an applied row");

            // The list's menu: Open in App Designer and Open Containing Folder first, for one row, when there's something to open.
            var menu = list.ContextMenuStrip!;
            var menuTexts = menu.Items.Cast<ToolStripItem>().Select(i => i is ToolStripSeparator ? "-" : i.Text).ToList();
            Check(menuTexts.Take(4).SequenceEqual(new[] { "Open in App Designer", "Open Containing Folder", "-", "Treat as Submitted" }),
                $"window: the menu starts with Open in App Designer and Open Containing Folder, then a separator ({string.Join(", ", menuTexts)})");
            string MenuFor(params string[] rows)
            {
                ShowTab(rows.All(r => r == "PKG:Old") ? appliedTab : reviewTab);
                list.SelectedItems.Clear();
                foreach (string r in rows) Row(r).Selected = true;
                Application.DoEvents();
                typeof(ToolStripDropDown).GetMethod("OnOpening", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(menu, new object[] { new System.ComponentModel.CancelEventArgs() });
                return $"{(menu.Items[0].Enabled ? "open" : "-")} {(menu.Items[1].Enabled ? "folder" : "-")}";
            }
            Check(MenuFor("PKG:Old") == "open folder", $"window menu: an applied (history) class opens, from its path ({MenuFor("PKG:Old")})");
            Check(MenuFor("PKG:New") == "- folder", $"window menu: a new class not applied yet: only its folder ({MenuFor("PKG:New")})");
            Check(MenuFor("REC.FIELD  FieldChange") == "open folder", $"window menu: a changed program that's in the database opens ({MenuFor("REC.FIELD  FieldChange")})");
            Check(MenuFor("plan.md") == "- folder", $"window menu: a note: only its folder ({MenuFor("plan.md")})");
            Check(MenuFor("plan.md", "REC.FIELD  FieldChange") == "- -", $"window menu: two rows: neither ({MenuFor("plan.md", "REC.FIELD  FieldChange")})");

            // One headline per state, the old details behind Full plan.
            list.SelectedItems.Clear();
            working.Selected = true;
            Application.DoEvents();
            shown = details.Current;
            Check(shown is { TypeTag: "App Classes", Name: "PKG:New", Badge: "new", Text: "The agent is still working on this", Tone: HeadlineTone.Working, Footer: null } &&
                  shown.Links.Select(l => l.Action).SequenceEqual(new[] { "treatAsSubmitted", "fullPlan" }), $"window: a file the agent is working on ({Headline()})");
            plan = FullPlan(working.Tag!);
            Check(plan.StartsWith(NewClass + " (new file)"), $"window: its full plan starts with the file ({plan.Replace("\r\n", "|")})");
            var links = details.Controls.OfType<LinkLabel>().ToList();
            Check(links.Select(l => l.Text).SequenceEqual(new[] { "Treat as Submitted", "Full plan" }) && links.All(l => Shown(l) && l.Width > 20) && links[0].Right < links[1].Left,
                $"window: the links are in the footer row, in order ({string.Join(", ", links.Select(l => $"{l.Text} {l.Bounds}"))})");
            var headline = details.Controls.OfType<Label>().First(l => l.Text == "The agent is still working on this");
            Check(headline.Font.Bold && Math.Abs(headline.Font.SizeInPoints - 11F) < 0.01 && headline.ForeColor == Color.FromArgb(85, 90, 96) && !headline.UseMnemonic,
                $"window: the headline is bold 11pt in its tone's colour ({headline.Font.SizeInPoints}, {headline.ForeColor})");
            var tag = details.Controls.OfType<Label>().First(l => l.Text == "App Classes");
            var paneName = details.Controls.OfType<Label>().First(l => l.Text == "PKG:New");
            var badge = details.Controls.OfType<Label>().First(l => l.Text == "new");
            Check(tag.BackColor == Color.FromArgb(232, 234, 237) && paneName.Font.Bold && tag.Right <= paneName.Left && paneName.Right <= badge.Left && tag.Top == paneName.Top && headline.Top >= paneName.Bottom,
                $"window: the type tag (grey fill), the name (bold), the badge, then the headline ({tag.Bounds} {paneName.Bounds} {badge.Bounds} {headline.Bounds})");
            Check(PaneFault() == null && details.Height < 110, $"window: a short headline and one line keep the pane short ({PaneFault()}, {details.Height})");

            list.SelectedItems.Clear();
            waiting.Selected = true;
            Application.DoEvents();
            shown = details.Current;
            Check(shown is { TypeTag: "Record PeopleCode", Name: "REC.FIELD  FieldChange", Badge: null, Tone: HeadlineTone.Waiting, Footer: not null } && shown.Footer.Contains("“record and field”") &&
                  shown.Links[^1].Action == "fullPlan", $"window: a submitted change that waits, its ticket in the footer ({Headline()})");
            Check(FullPlan(waiting.Tag!).Contains("Submitted by the agent (ticket "), "window: its full plan has the ticket too");
            Check(PaneFault() == null, $"window: the details pane fits a waiting change's headline ({PaneFault()})");

            // Everything on In Review selected: every row is a change.
            foreach (ListViewItem r in list.Items) r.Selected = true;
            Application.DoEvents();
            Check(apply.Text == "Apply (0)" && done.Text == "Mark Done (4)" && !reject.Enabled, $"window: a selection's counts ({apply.Text}, {done.Text})");
            Check(reviewList.Items.Cast<ListViewItem>().All(r => r.Tag is ReviewItem) && summary.Text.Contains("1 applied"),
                $"window: In Review has no applied rows; the summary still counts them ({Rows()})");

            // Layout, at the default size and at the smallest: nothing overlaps, nothing is cut off, no horizontal scroll bar.
            foreach (var size in new[] { window.ClientSize, window.MinimumSize })
            {
                window.Size = size == window.MinimumSize ? size : window.Size;
                window.PerformLayout();
                Application.DoEvents();
                var buttons = applyAll.Parent!.Controls.OfType<Button>().ToList();
                var overlap = (from a in buttons from b in buttons where a != b && a.Bounds.IntersectsWith(b.Bounds) select $"{a.Text}/{b.Text}").FirstOrDefault();
                bool inside = buttons.All(b => b.Left >= 0 && b.Right <= applyAll.Parent.ClientSize.Width);
                Check(buttons.Count == 10 && overlap == null && inside, $"window {window.Width}x{window.Height}: the bottom buttons don't overlap or run off ({overlap}, {string.Join(" ", buttons.Select(b => $"{b.Left}-{b.Right}"))})");
                Check(summary.Width > 200, $"window {window.Width}x{window.Height}: the summary has the top row ({summary.Width})");
                Check(list.Columns[0].Width + list.Columns[1].Width <= list.ClientSize.Width && list.Columns[0].Width >= 120,
                    $"window {window.Width}x{window.Height}: the columns fit the list ({list.Columns[0].Width}+{list.Columns[1].Width} in {list.ClientSize.Width})");
                // The details pane: as tall as its headline needs, from 84 to 200; the diff keeps the rest.
                details.Show(ReviewHeadline.Plain("Short"));
                Application.DoEvents();
                Check(PaneFault() == null && details.Height == 84, $"window {window.Width}x{window.Height}: a short headline, the least height ({PaneFault()}, {details.Height})");
                var tall = new Headline("Records", "ZZ_A_RECORD_WITH_A_LONG_NAME  " + new string('N', 200), "new",
                    "A headline long enough that it has to wrap onto a second line of the details pane, whatever the width of the window is at the time, and then some more of it",
                    HeadlineTone.Warning, Enumerable.Range(1, 4).Select(i => $"• line {i} with &amp and enough text to say something about what Apply will do to the definition").ToList(),
                    "#12 “a ticket with a summary long enough to take the footer row to itself, so the links go under it, and longer still than that to be sure of it”",
                    new[] { new HeadlineLink("Select ZZ_OTHER", "select", "x"), new HeadlineLink("Fix It Myself", "fixItMyself", null), new HeadlineLink("Full plan", "fullPlan", null) });
                details.Show(tall);
                Application.DoEvents();
                bool shortWindow = size == window.MinimumSize;
                Check(shortWindow ? details.HeightLimit is > 100 and < 200 : details.HeightLimit == 200,
                    $"window {window.Width}x{window.Height}: the pane takes up to 200, less in a short window so the diff keeps its room ({details.HeightLimit})");
                Check(PaneFault() == null && details.Height > 100, $"window {window.Width}x{window.Height}: a long headline wraps and the pane grows ({PaneFault()}, {details.Height})");
                details.Show(tall with { Lines = Enumerable.Range(1, 30).Select(i => $"line {i}").ToList() });
                Application.DoEvents();
                Check(PaneFault() == null && details.Height == details.HeightLimit && details.VerticalScroll.Visible, $"window {window.Width}x{window.Height}: more than fits stops at the most height and scrolls ({PaneFault()}, {details.Height})");
                details.Show(null);
                Application.DoEvents();
                Check(details.Height == 84 && !details.Controls.Cast<Control>().Any(Shown) && !details.VerticalScroll.Visible, $"window {window.Width}x{window.Height}: nothing selected, an empty pane ({details.Height})");
            }

            // Copy List: from the Applied tab the applied changes; from In Review, the ones in review too.
            ShowTab(appliedTab);
            string copied = CopyListText();
            Check(copied == "App Classes\r\n  changed  PKG:Old\r\n", $"window: Copy List copies the applied changes ({copied.Replace("\r\n", "|")})");
            ShowTab(reviewTab);
            copied = CopyListText();
            Check(copied == "App Classes\r\n  changed  PKG:Old\r\n  new  PKG:New\r\n\r\nRecord PeopleCode\r\n  changed  REC.FIELD  FieldChange\r\n\r\nFields\r\n  new  ZZ_F\r\n\r\nNotes\r\n  new  plan.md\r\n",
                $"window: from In Review, Copy List takes the changes in review too ({copied.Replace("\r\n", "|")})");

            // Two changes selected: the headline counts them.
            list.SelectedItems.Clear();
            foreach (ListViewItem r in list.Items) r.Selected = r.Text is "plan.md" or "ZZ_F";
            Application.DoEvents();
            Check(details.Current is { Text: "2 changes selected", Tone: HeadlineTone.Neutral, Links.Count: 0, TypeTag: "" } && details.Current.Lines.Count == 1,
                $"window: a selection's headline counts the changes ({Headline()})");
            HeadlineLink? clicked = null;
            details.LinkClicked += l => clicked = l;
            details.Show(new Headline("", "", null, "x", HeadlineTone.Neutral, Array.Empty<string>(), null, new[] { new HeadlineLink("Nothing", "noSuchAction", null) }));
            typeof(LinkLabel).GetMethod("OnLinkClicked", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(details.Controls.OfType<LinkLabel>().Single(), new object[] { new LinkLabelLinkClickedEventArgs(null) });
            Check(clicked is { Action: "noSuchAction" }, "window: clicking a link raises LinkClicked with it (an action the window doesn't know is only logged)");

            // The agent changes the settled class again: the list shows it once, as the change it is now; Copy List still
            // has it (it was changed in the database this session), once.
            Write(session, OldClass, "class Old\n   method Added();\n   method More();\nend-class;\n");
            load = window.LoadAsync();
            Pump(() => load.IsCompleted);
            var old = reviewList.Items.Cast<ListViewItem>().Concat(appliedList.Items.Cast<ListViewItem>()).Where(r => r.Text == "PKG:Old").ToList();
            Check(old.Count == 1 && old[0].Tag is ReviewItem && appliedList.Items.Count == 0 && appliedTab.Text == "Applied",
                $"window: a settled file the agent changed again shows once, as the change ({Rows()})");
            ShowTab(appliedTab);
            copied = CopyListText();
            Check(copied == "App Classes\r\n  changed  PKG:Old\r\n", $"window: Copy List keeps a settled object the agent has changed again ({copied.Replace("\r\n", "|")})");
            ShowTab(reviewTab);
            copied = CopyListText();
            Check(copied.Split("PKG:Old").Length == 2 && copied.StartsWith("App Classes\r\n  changed  PKG:Old\r\n  new  PKG:New\r\n"),
                $"window: with the changes in review too, it's listed once ({copied.Replace("\r\n", "|")})");
        }
        finally
        {
            window.CloseForSessionEnd();
        }
    }
}
