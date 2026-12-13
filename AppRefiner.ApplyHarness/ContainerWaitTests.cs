using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;

/// <summary>
/// Task 10 fix: PeopleCode whose container (record / field, page, component, menu) the agent's own pending file creates gets a
/// Waiting dependency on that file (SatisfiedBy), so Apply All Ready / WillFollow / NextRound carry it and it applies after its
/// container in the same Apply.
/// </summary>
static class ContainerWaitTests
{
    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }

    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSRECDEFN"] = new() { R("RECNAME", "ZZ_OLD") },
            ["PSRECFIELD"] = new() { R("RECNAME", "ZZ_OLD", "FIELDNAME", "ZZ_A") },
            ["PSPNLDEFN"] = new(), ["PSPNLGRPDEFN"] = new(), ["PSMENUDEFN"] = new(), ["PSPCMPROG"] = new(),
        };
        var db = FakeDb.Create(tables);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool IsChanged(string p) => files.ContainsKey(p);
        string? ReadFile(string p) => files.TryGetValue(p, out var t) ? t : null;
        ProgramKeys Rf(string rec, string fld, string ev) => new(new[] { (PSCLASSID.RECORD, rec), (PSCLASSID.FIELD, fld), (PSCLASSID.METHOD, ev) });

        const string RecPath = "records/ZZ_WRK/record.yaml";
        const string PcPath = "records/ZZ_WRK/ZZ_BTN.FieldChange.pcode";
        var btn = Rf("ZZ_WRK", "ZZ_BTN", "FieldChange");

        // ---- Nothing of the agent's supplies it: today's message, no dependency.
        var none = ReviewPlanner.Containers(db, btn, IsChanged, ReadFile);
        Check(none.Supplied.Count == 0 && none.Missing != null && none.Missing.Contains("Create it in App Designer"),
            $"no record file: missing as today ({none.Missing})");

        // ---- A pending record.yaml that creates the record with the field.
        files[RecPath] = "record: ZZ_WRK\ntype: derived\ndescription: Work\nfields:\n  - name: ZZ_TEXT\n  - name: ZZ_BTN\n";
        var sup = ReviewPlanner.Containers(db, btn, IsChanged, ReadFile);
        Check(sup.Missing == null && sup.Supplied.Count == 1 && sup.Supplied[0].SatisfiedBy == RecPath && sup.Supplied[0].Kind == "record"
              && sup.Supplied[0].Message.Contains("apply " + RecPath + " first"),
            $"pending record.yaml with the field: waits on it ({string.Join("; ", sup.Supplied.Select(s => s.Message))})");

        // The record file without the field: still missing (it wouldn't make the container).
        files[RecPath] = "record: ZZ_WRK\ntype: derived\nfields:\n  - name: ZZ_TEXT\n";
        var noField = ReviewPlanner.Containers(db, btn, IsChanged, ReadFile);
        Check(noField.Supplied.Count == 0 && noField.Missing != null, "pending record.yaml without the field: missing");

        // Existing record, field added by the agent's record.yaml.
        files["records/ZZ_OLD/record.yaml"] = "record: ZZ_OLD\ntype: table\nfields:\n  - name: ZZ_A\n  - name: ZZ_B\n";
        var addField = ReviewPlanner.Containers(db, Rf("ZZ_OLD", "ZZ_B", "FieldChange"), IsChanged, ReadFile);
        Check(addField.Missing == null && addField.Supplied.Count == 1 && addField.Supplied[0].SatisfiedBy == "records/ZZ_OLD/record.yaml"
              && addField.Supplied[0].Message.Contains("isn't on record ZZ_OLD yet"),
            "existing record, field added by the pending record.yaml: waits on it");
        var exists = ReviewPlanner.Containers(db, Rf("ZZ_OLD", "ZZ_A", "FieldChange"), IsChanged, ReadFile);
        Check(exists.Missing == null && exists.Supplied.Count == 0, "existing record and field: nothing to wait on");

        // ---- Page PeopleCode on a pending page.
        var pagePc = new ProgramKeys(new[] { (PSCLASSID.PAGE, "ZZ_PG"), (PSCLASSID.METHOD, "Activate") });
        Check(ReviewPlanner.Containers(db, pagePc, IsChanged, ReadFile) is { Supplied.Count: 0, Missing: not null }, "page PeopleCode, no page file: missing");
        files["pages/ZZ_PG/page.yaml"] = "page: ZZ_PG\ncontrols:\n  - push_button: ZZ_WRK.ZZ_BTN\n";
        var pg = ReviewPlanner.Containers(db, pagePc, IsChanged, ReadFile);
        Check(pg.Missing == null && pg.Supplied.Count == 1 && pg.Supplied[0].SatisfiedBy == "pages/ZZ_PG/page.yaml", "page PeopleCode on a pending page: waits on page.yaml");

        // ---- Component record PeopleCode: component and record both pending.
        var compPc = new ProgramKeys(new[] { (PSCLASSID.COMPONENT, "ZZ_CMP"), (PSCLASSID.MARKET, "GBL"), (PSCLASSID.RECORD, "ZZ_WRK"), (PSCLASSID.METHOD, "RowInit") });
        files[RecPath] = "record: ZZ_WRK\ntype: derived\nfields:\n  - name: ZZ_BTN\n";
        files["components/ZZ_CMP.GBL/component.yaml"] = "component: ZZ_CMP\nmarket: GBL\n";
        var cp = ReviewPlanner.Containers(db, compPc, IsChanged, ReadFile);
        Check(cp.Missing == null && cp.Supplied.Select(s => s.SatisfiedBy).OrderBy(s => s).SequenceEqual(new[] { "components/ZZ_CMP.GBL/component.yaml", RecPath }),
            "component record PeopleCode: waits on component.yaml and record.yaml");

        // ---- Menu PeopleCode on a pending menu.
        var menuPc = new ProgramKeys(new[] { (PSCLASSID.MENU, "ZZ_MNU"), (PSCLASSID.MENUBAR, "USE"), (PSCLASSID.MENUITEM, "ZZ_CMP"), (PSCLASSID.METHOD, "ItemSelected") });
        files["menus/ZZ_MNU/menu.yaml"] = "menu: ZZ_MNU\nlabel: M\n";
        var mn = ReviewPlanner.Containers(db, menuPc, IsChanged, ReadFile);
        Check(mn.Missing == null && mn.Supplied.Count == 1 && mn.Supplied[0].SatisfiedBy == "menus/ZZ_MNU/menu.yaml", "menu PeopleCode on a pending menu: waits on menu.yaml");

        // ---- The review item: a real PeopleCodeChanges plan with the container wait, carried by WillFollow and NextRound.
        files[RecPath] = "record: ZZ_WRK\ntype: derived\nfields:\n  - name: ZZ_BTN\n";
        string code = "WinMessage(\"Hi\");\n";
        files[PcPath] = code;
        var pcPlan = new PeopleCodeChanges(btn).Plan(new ManagedContext(PcPath, null, code, db, ReadFile, IsChanged));
        var pcItem = new ReviewItem(new ChangedFile(PcPath, FileChange.Added), ReviewCategory.Code) { Program = btn, Status = ReviewStatus.Pending, Submission = Submission.Submitted };
        ReviewPlanner.WaitOnContainers(pcItem, pcPlan, ReviewPlanner.Containers(db, btn, IsChanged, ReadFile).Supplied);
        Check(pcItem.Managed == pcPlan && pcItem.Readiness == Readiness.Waiting && !pcItem.CanApply && pcPlan.Program != null && pcPlan.SavesProgram != null
              && pcPlan.Waiting.Count == 1 && pcPlan.Waiting[0].SatisfiedBy == RecPath,
            $"pcode item: Managed PeopleCode save plan, Waiting on {RecPath} ({pcItem.Reason})");
        Check(pcItem.Reason != null && pcItem.Reason.Contains("apply " + RecPath + " first") && !pcItem.Reason.Contains("App Designer"),
            "pcode item reason names the agent's record file, not App Designer");

        var recPlan = new ManagedPlan(new RecordDefinitionChanges(), "ZZ_WRK", ManagedAction.Create) { Program = "x" };
        var recItem = new ReviewItem(new ChangedFile(RecPath, FileChange.Added), ReviewCategory.Definition)
            { Managed = recPlan, Readiness = Readiness.Ready, Status = ReviewStatus.Pending, Submission = Submission.Submitted };
        var items = new List<ReviewItem> { pcItem, recItem };
        // Apply All Ready: the scope is every pending managed item; the confirmation's follow list.
        var scope = ApplyOrder.WithCycles(items, items.Where(i => i.Managed != null && i.Status == ReviewStatus.Pending).Select(i => i.Path));
        var follow = ApplyOrder.WillFollow(items, scope);
        Check(follow.Count == 1 && follow[0] == pcItem, "Apply All Ready: the FieldChange code will follow the record");
        // Apply All Ready selects CanApply items: only the record; the code joins through WillFollow.
        var selected = items.Where(i => i.CanApply && i.Status == ReviewStatus.Pending).ToList();
        Check(selected.Count == 1 && selected[0] == recItem, "Apply All Ready selects the record (the code isn't Ready yet)");
        var confirmed = new HashSet<string>(ApplyOrder.NextRound(items, scope, new HashSet<string>()).Concat(follow).Select(i => i.Path), StringComparer.OrdinalIgnoreCase);
        Check(confirmed.Contains(PcPath) && confirmed.Contains(RecPath), "confirmed set holds the record and its code");
        var round1 = ApplyOrder.NextRound(items, confirmed, new HashSet<string>());
        Check(round1.Count == 1 && round1[0] == recItem, "round 1: the record only");
        // Selecting only the record (multi-select Apply takes pending managed items too): the code still follows.
        Check(ApplyOrder.WillFollow(items, new HashSet<string>(new[] { RecPath, PcPath }, StringComparer.OrdinalIgnoreCase)).Contains(pcItem),
            "multi-select Apply of both: the code follows");
        // Record failed: the code isn't attempted.
        Check(ApplyOrder.NextRound(items, confirmed, new HashSet<string>(new[] { RecPath }, StringComparer.OrdinalIgnoreCase)).Count == 0,
            "record failed: the code isn't attempted");

        // After the record is applied (it and the field exist), the re-plan has nothing to wait on: the normal save plan, Ready.
        tables["PSRECDEFN"].Add(R("RECNAME", "ZZ_WRK"));
        tables["PSRECFIELD"].Add(R("RECNAME", "ZZ_WRK", "FIELDNAME", "ZZ_BTN"));
        var after = ReviewPlanner.Containers(db, btn, IsChanged, ReadFile);
        Check(after.Missing == null && after.Supplied.Count == 0, "after the record applies: the container exists");
        recItem.Status = ReviewStatus.Done;
        var replanned = new PeopleCodeChanges(btn).Plan(new ManagedContext(PcPath, null, code, db, ReadFile, IsChanged));
        var pc2 = new ReviewItem(new ChangedFile(PcPath, FileChange.Added), ReviewCategory.Code) { Program = btn, Status = ReviewStatus.Pending, Submission = Submission.Submitted };
        ReviewPlanner.WaitOnContainers(pc2, replanned, after.Supplied);
        Check(pc2.Readiness == Readiness.Ready && pc2.CanApply && replanned.SavesProgram != null, "re-planned code: Ready, saves the program (compile error falls back to the editor)");
        var items2 = new List<ReviewItem> { pc2, recItem };
        Check(ApplyOrder.NextRound(items2, confirmed, new HashSet<string>()) is { Count: 1 } r2 && r2[0] == pc2, "round 2: the code, in the confirmed set");
        return fails;
    }
}
