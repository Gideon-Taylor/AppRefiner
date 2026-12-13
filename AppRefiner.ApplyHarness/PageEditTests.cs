using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync.Handlers;
using System.Text.RegularExpressions;

// Task 8: editing an existing page from page.yaml, plus the button actions / related display on create and the Task 7 review fixes.
static class PageEditTests
{
    const string Page = "ZZ_ED_PG";

    static Dictionary<string, string> Row(int num, int type, int level, int l, int t, int r, int b, string rec, string fld, string label,
        int use = 0, int assoc = 0, string pf = "", string sub = "", int scrollAction = 0, int toolAction = 0) =>
        R("PNLNAME", Page, "FIELDNUM", num.ToString(), "PNLFLDID", (num + 100).ToString(), "FIELDTYPE", type.ToString(), "OCCURSLEVEL", level.ToString(),
          "FIELDLEFT", l.ToString(), "FIELDTOP", t.ToString(), "FIELDRIGHT", r.ToString(), "FIELDBOTTOM", b.ToString(),
          "RECNAME", rec, "FIELDNAME", fld, "LBLTEXT", label, "FIELDUSE", use.ToString(), "ASSOCFIELDNUM", assoc.ToString(),
          "PNLFIELDNAME", pf, "SUBPNLNAME", sub, "SCROLLACTION", scrollAction.ToString(), "TOOLACTION", toolAction.ToString(),
          "GRDLBLMSGSET", "0", "GRDLBLMSGNUM", "0", "ONVALUE", "", "OFFVALUE", "", "CONTNAME", "");

    /// <summary>The stored page: a group box with an edit box and a button, static text, the same field twice, a grid with a related
    /// display, a scroll-action button (level 1, outside the grid), a spacer and a footer.</summary>
    static List<Dictionary<string, string>> StoredRows() => new()
    {
        Row(1, 2, 0, 8, 8, 588, 128, "", "", "Details"),
        Row(2, 4, 0, 20, 36, 420, 56, "ZZ_DEMO_WRK", "DESCR100", "Message"),
        Row(3, 12, 0, 20, 72, 140, 96, "ZZ_DEMO_WRK", "SAVE_PB", "Click me"),
        Row(4, 0, 0, 8, 140, 0, 0, "", "", "Press the button"),
        Row(5, 4, 0, 8, 160, 60, 178, "ZZ_DEMO_WRK", "STATUS", "First"),
        Row(6, 4, 0, 8, 190, 60, 208, "ZZ_DEMO_WRK", "STATUS", "Second"),
        Row(7, 19, 1, 8, 220, 408, 328, "PSLANGUAGES", "", "Languages", use: 4096, pf: "ZZ_ED_GRID"),
        Row(8, 4, 1, 0, 0, 60, 15, "PSLANGUAGES", "LANGUAGE_CD", "Code", use: 8),
        Row(9, 4, 1, 0, 0, 80, 15, "PSLANGUAGES", "ISO_LOCALE", "Locale", use: 17, assoc: 7),
        Row(10, 13, 1, 8, 336, 101, 358, "ZZ_DEMO_WRK", "SAVE_PB", "Add", assoc: 6, scrollAction: 2),
        Row(11, 0, 0, 500, 500, 0, 0, "", "", ""),
        Row(12, 0, 0, 8, 380, 0, 0, "", "", "Footer"),
    };

    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    public static int Run()
    {
        fails = 0;
        Console.WriteLine("==== PageEditTests");
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPNLDEFN"] = new()
            {
                R("PNLNAME", Page, "PNLTYPE", "0", "PANELRIGHT", "600", "PANELBOTTOM", "420", "DESCR", "Edit page"),
                R("PNLNAME", "ZZ_SUB_PG", "PNLTYPE", "1", "PANELRIGHT", "300", "PANELBOTTOM", "40"),
                R("PNLNAME", "ZZ_SEC_PG", "PNLTYPE", "2"),
            },
            ["PSPNLFIELD"] = StoredRows(),
            ["PSRECDEFN"] = new() { R("RECNAME", "ZZ_DEMO_WRK", "RECTYPE", "2"), R("RECNAME", "PSLANGUAGES", "RECTYPE", "0"), R("RECNAME", "ZZ_SBR", "RECTYPE", "3") },
            ["PSRECFIELD"] = new()
            {
                R("RECNAME", "ZZ_DEMO_WRK", "FIELDNAME", "DESCR100", "USEEDIT", "0"), R("RECNAME", "ZZ_DEMO_WRK", "FIELDNAME", "SAVE_PB", "USEEDIT", "0"),
                R("RECNAME", "ZZ_DEMO_WRK", "FIELDNAME", "STATUS", "USEEDIT", "0"), R("RECNAME", "PSLANGUAGES", "FIELDNAME", "LANGUAGE_CD", "USEEDIT", "1"),
                R("RECNAME", "PSLANGUAGES", "FIELDNAME", "ISO_LOCALE", "USEEDIT", "0"), R("RECNAME", "PSLANGUAGES", "FIELDNAME", "LANGUAGE_DESCR", "USEEDIT", "0"),
                R("RECNAME", "ZZ_SBR", "FIELDNAME", "ZZ_SUBFLD", "USEEDIT", "0"),
            },
            ["PSRECFIELDDB"] = new(),
            ["PSDBFIELD"] = new()
            {
                R("FIELDNAME", "DESCR100", "LENGTH", "100"), R("FIELDNAME", "SAVE_PB", "LENGTH", "1"), R("FIELDNAME", "STATUS", "LENGTH", "1"),
                R("FIELDNAME", "LANGUAGE_CD", "LENGTH", "3"), R("FIELDNAME", "ISO_LOCALE", "LENGTH", "10"), R("FIELDNAME", "LANGUAGE_DESCR", "LENGTH", "30"),
            },
            ["PSSTYLSHEETDEFN"] = new() { R("STYLESHEETNAME", "PSSTYLEDEF_SWAN", "STYLESHEETTYPE", "0"), R("STYLESHEETNAME", "ZZ_SUBSS", "STYLESHEETTYPE", "1") },
            ["PSCONTDEFN"] = new() { R("CONTNAME", "ZZ_IMAGE", "CONTTYPE", "1") },
            ["PSPNLGROUP"] = new(), ["PSPNLGRPDEFN"] = new(),
            ["PSPCMPROG"] = new() { R("OBJECTID1", "9", "OBJECTVALUE1", "ZZ_FREE_PG", "OBJECTID2", "12", "OBJECTVALUE2", "Activate", "OBJECTID3", "0") },
        };
        var db = FakeDb.Create(tables);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var type = new PageChanges();
        string path = PageSyncHandler.PathFor(Page);
        ManagedPlan Plan(string p, string? before, string? after) =>
            type.Plan(new ManagedContext(p, before, after, db, x => files.TryGetValue(x, out var t) ? t : null, x => changed.Contains(x),
                folder => files.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList()));
        void Show(ManagedPlan p, string title)
        {
            Console.WriteLine($"---- {title}: {p.Action} canApply={p.CanApply} nothing={p.NothingToDo}");
            foreach (var x in p.Problems) Console.WriteLine("  problem: " + x);
            foreach (var x in p.Waiting) Console.WriteLine($"  waiting: {x.Message} [{x.SatisfiedBy}]");
            foreach (var x in p.Warnings) Console.WriteLine("  warning: " + x);
            foreach (var x in p.Operations) Console.WriteLine("  op: " + x);
        }
        void Dump(string file, string? program) => File.WriteAllText(Path.Combine(AppContext.BaseDirectory, file), program ?? "");
        bool NoWrites(string p) => !p.Contains("INSERT") && !p.Contains("UPDATE PS") && !p.Contains("DELETE FROM") && !p.Contains("GetDefn(");
        int Count(string text, string what) => Regex.Matches(text, Regex.Escape(what)).Count;

        // The baseline is what sync writes for the stored page.
        string baseline = new PageSyncHandler().Export(Page, db).First(f => f.RelativePath.EndsWith("page.yaml")).Content;
        Console.WriteLine("CR in baseline: " + baseline.Contains("\r"));
        baseline = baseline.Replace("\r\n", "\n");
        Console.WriteLine(baseline);
        Check(baseline.Contains("related_to: PSLANGUAGES.LANGUAGE_CD") && baseline.Contains("scroll: ZZ_ED_GRID"),
            "sync: ASSOCFIELDNUM is 0-based (related_to / scroll name the right control)");

        // ---- relabel one button: one Get_Pft edit, label only
        var relabel = Plan(path, baseline, baseline.Replace("label: Click me", "label: Press me"));
        Show(relabel, "relabel");
        string rp = relabel.Program ?? "";
        Dump("page-edit-relabel.pcode", rp);
        Check(relabel.CanApply && relabel.Operations.Count == 1 && relabel.Operations[0].Contains("Press me"), "relabel: applyable, one operation");
        Check(Count(rp, "&row = &d.Get_Pft(") == 1 && rp.Contains("&row = &d.Get_Pft(3);"), "relabel: exactly one Get_Pft edit, of stored row 3");
        Check(rp.Contains("SecSet(&row, \"LblType\", 1);") && rp.Contains("SecSet(&row, \"UseDefaultLabel\", False);") && rp.Contains("SecSet(&row, \"LblText\", \"Press me\");"),
            "relabel: LblType 1, UseDefaultLabel False, LblText");
        Check(!rp.Contains("Field.left") && !rp.Contains("Delete_Pft") && !rp.Contains("Append_Pft") && !rp.Contains("\"Use\"") && !rp.Contains("AssocFieldNum"),
            "relabel: sets nothing but the label (no position, flags, deletes, inserts)");
        Check(rp.Contains("GetDefnToUpdate(create %metadata:Key(9, \"ZZ_ED_PG\"))") && rp.Contains("&d.UpdateDefn()") && NoWrites(rp), "relabel: GetDefnToUpdate + UpdateDefn, no GetDefn(, no SQL writes");
        Check(rp.IndexOf("(nothing was saved; re-sync it)") > 0 && rp.IndexOf("(nothing was saved; re-sync it)") < rp.IndexOf("UpdateDefn"), "relabel: the page is checked against the plan before the save");
        Check(Count(rp, "ArRowIs(&q, ") == 24 && rp.Contains("ArRowIs(&q, 11, 0, \"\", \"\", 500, 500, 0, 0, 0, 0)") && rp.Contains("ArRowIs(&q, 9, 4, \"PSLANGUAGES\", \"ISO_LOCALE\", 0, 0, 80, 15, 7, 1)"),
            "relabel: read-back compares every row (spacer and unchanged rows included) before and after");
        Check(rp.Contains("SELECT LBLTEXT FROM PSPNLFIELD") && rp.Contains("&saved = True;") && rp.Contains("saved (the save commits), but"), "relabel: label read back; saved pattern");
        Check(!rp.Contains("FIELDUSE"), "relabel: FIELDUSE isn't compared");
        // Final IMPORTANT-1: the used_by components' structure and the embedded_in parents derive from this page: re-read after.
        string used = baseline.Replace("\ncontrols:\n", "\nused_by:\n- component: ZZ_ED_COMP\n  market: GBL\n  file: components/ZZ_ED_COMP.GBL/component.yaml\n" +
            "embedded_in:\n- page: ZZ_ED_PARENT\n  as: subpage\n  level: 0\ncontrols:\n");
        Check(used != baseline, "baseline takes used_by / embedded_in before controls");
        var usedEdit = Plan(path, used, used.Replace("label: Click me", "label: Press me"));
        Check(usedEdit.CanApply && usedEdit.Related.Contains(ComponentSyncHandler.PathFor("ZZ_ED_COMP", "GBL")) && usedEdit.Related.Contains(PageSyncHandler.PathFor("ZZ_ED_PARENT")),
            "final IMPORTANT-1: a page edit lists its used_by components' component.yaml and embedded_in parents' page.yaml in Related");

        // ---- same field twice: delete the first
        string firstStatus = "- edit_box: ZZ_DEMO_WRK.STATUS\n  at: [8, 160]\n  size: [52, 18]\n  label: First\n";
        Check(baseline.Contains(firstStatus), "baseline has the first STATUS edit box as expected");
        var delFirst = Plan(path, baseline, baseline.Replace(firstStatus, ""));
        Show(delFirst, "delete the first of two");
        string dp = delFirst.Program ?? "";
        Dump("page-edit-delfirst.pcode", dp);
        Check(delFirst.CanApply && dp.Contains("&d.Delete_Pft(5);") && !dp.Contains("&d.Delete_Pft(6);"), "same binding twice, delete the first: Delete_Pft of the first stored index (5)");
        Check(dp.Contains("&row = &d.Get_Pft(9);") && dp.Contains("SecSet(&row, \"AssocFieldNum\", 6);") && dp.Contains("&row = &d.Get_Pft(10);") && dp.Contains("SecSet(&row, \"AssocFieldNum\", 5);"),
            "delete: rows whose association shifts are re-pointed (the manager doesn't renumber ASSOCFIELDNUM)");
        Check(dp.Contains("ArRowIs(&q, 5, 4, \"ZZ_DEMO_WRK\", \"STATUS\", 8, 190, 60, 208, 0, 0)") && dp.Contains("ArRowIs(&q, 8, 4, \"PSLANGUAGES\", \"ISO_LOCALE\", 0, 0, 80, 15, 6, 1)"),
            "delete: read-back expects the shifted list and re-pointed associations");

        // ---- add after a control
        string footer = "- static_text: Footer\n  at: [8, 380]\n";
        string press = "- static_text: Press the button\n  at: [8, 140]\n";
        Check(baseline.Contains(press) && baseline.Contains(footer), "baseline has the static texts as expected");
        var add = Plan(path, baseline, baseline.Replace(press, press + "- edit_box: ZZ_DEMO_WRK.DESCR100\n  label: New one\n"));
        Show(add, "add after a control");
        string ap = add.Program ?? "";
        Dump("page-edit-add.pcode", ap);
        Check(add.CanApply && ap.Contains("&row = &d.Append_Pft(4);") && Count(ap, "Append_Pft(") == 1, "add after a control: inserted at predecessor index + 1 (Append_Pft(4))");
        int addX = PageLayoutHelper.LeftForLabel(0, PageLayoutHelper.MeasureText("New one", null)); // Task 10b: room for the label left of at
        Check(add.Operations.Any(o => o.Contains("edit_box ZZ_DEMO_WRK.DESCR100") && o.Contains($"at [{addX}, 160]")), "add: placed below the existing control before it (seeded from stored rectangles), not 8,8; moved right of its label");
        Check(ap.Contains("&max = Value(SecGet(&d, \"MaxPnlFldID\"));") && ap.Contains("SecSet(&row, \"PnlFldID\", &max + 1);") && ap.Contains("SecSet(&d, \"MaxPnlFldID\", &max + 1);"),
            "add: PnlFldID from MaxPnlFldID + n, and MaxPnlFldID updated");
        Check(ap.Contains("SecSet(&row, \"AssocFieldNum\", 8);") && ap.Contains("SecSet(&row, \"AssocFieldNum\", 7);"), "add: later associations re-pointed one down");
        Check(ap.Contains($"ArRowIs(&q, 5, 4, \"ZZ_DEMO_WRK\", \"DESCR100\", {addX}, 160, {addX + 300}, 178, 0, 0)") && Count(ap, "ArRowIs(&q, ") == 25, "add: read-back expects the new row in place, 13 rows");

        // ---- swap two existing controls
        string inBox = "  - edit_box: ZZ_DEMO_WRK.DESCR100\n    at: [20, 36]\n    size: [400, 20]\n    label: Message\n";
        string btn = "  - push_button: ZZ_DEMO_WRK.SAVE_PB\n    at: [20, 72]\n    size: [120, 24]\n    label: Click me\n    action: peoplecode\n";
        Check(baseline.Contains(inBox + btn), "baseline has the group box children as expected");
        var swap = Plan(path, baseline, baseline.Replace(inBox + btn, btn + inBox));
        Show(swap, "swap");
        Check(!swap.CanApply && swap.Problems.Any(p => p.Contains("delete the control and add it where it should go")), "swap two existing controls: problem");

        // ---- old baseline without at / size, agent changes nothing (or gives the stored position)
        string old = Regex.Replace(baseline, @"^\s*(at|size): \[[^\]]*\]\n", "", RegexOptions.Multiline).Replace("# at: [left, top] and size: [width, height] are App Designer pixels, absolute on the page.\n", "");
        Check(!old.Contains("at: [") && !old.Contains("size: ["), "old-style baseline has no at / size");
        var oldSame = Plan(path, old, old);
        Show(oldSame, "old baseline, nothing changed");
        Check(oldSame.NothingToDo, "old baseline without at + agent adds nothing: NothingToDo");
        var oldStored = Plan(path, old, old.Replace("- static_text: Footer\n", "- static_text: Footer\n  at: [8, 380]\n"));
        Check(oldStored.NothingToDo, "old baseline: an at equal to the stored position isn't a move");
        var oldMoved = Plan(path, old, old.Replace("- static_text: Footer\n", "- static_text: Footer\n  at: [8, 400]\n"));
        Show(oldMoved, "old baseline, one at given");
        Check(oldMoved.CanApply && oldMoved.Program!.Contains("&row = &d.Get_Pft(12);") && Count(oldMoved.Program, "&row = &d.Get_Pft(") == 1
              && oldMoved.Program.Contains("SecSet(&row, \"Field.top\", 400);"), "old baseline: only the control the agent placed moves");

        // ---- static text change: an in-place label edit
        var text = Plan(path, baseline, baseline.Replace("- static_text: Press the button", "- static_text: Push the button"));
        Show(text, "static text change");
        string tp = text.Program ?? "";
        Check(text.CanApply && tp.Contains("&row = &d.Get_Pft(4);") && tp.Contains("SecSet(&row, \"LblText\", \"Push the button\");") && !tp.Contains("Delete_Pft") && !tp.Contains("Append_Pft"),
            "static text text change: in-place label edit, not delete + add");

        // ---- move / resize: positions only
        var move = Plan(path, baseline, baseline.Replace(inBox, inBox.Replace("at: [20, 36]", "at: [24, 40]")));
        Show(move, "move");
        string mp = move.Program ?? "";
        Check(move.CanApply && mp.Contains("&row = &d.Get_Pft(2);") && mp.Contains("SecSet(&row, \"Field.left\", 24);") && mp.Contains("SecSet(&row, \"Field.right\", 424);")
              && mp.Contains("SecSet(&row, \"Field.bottom\", 60);") && !mp.Contains("LblText"), "move: rectangle shifts (width kept), nothing else set");
        var resize = Plan(path, baseline, baseline.Replace(inBox, inBox.Replace("size: [400, 20]", "size: [300, 20]")));
        Check(resize.CanApply && resize.Program!.Contains("SecSet(&row, \"Field.right\", 320);") && !resize.Program.Contains("Field.left"), "resize: right / bottom only");
        var outside = Plan(path, baseline, baseline.Replace(inBox, inBox.Replace("at: [20, 36]", "at: [20, 236]")));
        Show(outside, "moved out of its group box");
        Check(outside.CanApply && outside.Warnings.Any(w => w.Contains("Details") && w.Contains("outside")), "control listed in a group box but outside it: warning");
        var zero = Plan(path, baseline, baseline.Replace(inBox, inBox.Replace("size: [400, 20]", "size: [0, 20]")));
        Check(zero.Problems.Any(p => p.Contains("size")), "size 0 on a type that stores size: problem");

        // ---- binding change: delete + add
        var rebind = Plan(path, baseline, baseline.Replace("  - edit_box: ZZ_DEMO_WRK.DESCR100\n", "  - edit_box: ZZ_DEMO_WRK.STATUS\n"));
        Show(rebind, "binding change");
        string bp = rebind.Program ?? "";
        Dump("page-edit-rebind.pcode", bp);
        Check(rebind.CanApply && bp.Contains("&d.Delete_Pft(2);") && bp.Contains("&row = &d.Append_Pft(1);") && bp.Contains("SecSet(&row, \"FieldName\", \"STATUS\");"),
            "binding change: delete the row and add the new one in its place");
        Check(bp.IndexOf("Delete_Pft(2)") > bp.IndexOf("&row = &d.Get_Pft(9)") && bp.IndexOf("Append_Pft(1)") > bp.IndexOf("Delete_Pft(2)"), "edits, then deletes, then inserts");

        // ---- deletes highest first
        string second = "- edit_box: ZZ_DEMO_WRK.STATUS\n  at: [8, 190]\n  size: [52, 18]\n  label: Second\n";
        var two = Plan(path, baseline, baseline.Replace(firstStatus, "").Replace(second, "").Replace(press, ""));
        string tw = two.Program ?? "";
        Check(two.CanApply && tw.IndexOf("Delete_Pft(6)") < tw.IndexOf("Delete_Pft(5)") && tw.IndexOf("Delete_Pft(5)") < tw.IndexOf("Delete_Pft(4)"), "deletes run highest index first");

        // ---- refusals around the grid
        string cols = "  columns:\n  - edit_box: PSLANGUAGES.LANGUAGE_CD\n";
        int gi = baseline.IndexOf("- grid: ZZ_ED_GRID");
        Check(gi > 0, "baseline has the grid");
        var noGrid = Plan(path, baseline, baseline.Replace("- grid: ZZ_ED_GRID", "- scroll_area: ZZ_ED_GRID"));
        Show(noGrid, "grid replaced");
        Check(!noGrid.CanApply && noGrid.Problems.Any(p => p.Contains("ZZ_ED_GRID")), "deleting a grid whose columns stay: problem");
        string langCol = Regex.Match(baseline, @"  - edit_box: PSLANGUAGES\.LANGUAGE_CD\n(    .*\n)*").Value;
        Check(langCol.Length > 0, "baseline has the LANGUAGE_CD column");
        var noTarget = Plan(path, baseline, baseline.Replace(langCol, ""));
        Show(noTarget, "display control deleted");
        Check(!noTarget.CanApply && noTarget.Problems.Any(p => p.Contains("related_to") && p.Contains("LANGUAGE_CD")), "deleting the related display's control field while related_to names it: problem");
        var addCol = Plan(path, baseline, baseline.Replace(langCol, langCol + "  - edit_box: PSLANGUAGES.LANGUAGE_DESCR\n    size: [120, 15]\n"));
        Show(addCol, "add a column");
        string acp = addCol.Program ?? "";
        Check(addCol.CanApply && acp.Contains("&row = &d.Append_Pft(8);") && acp.Contains("SecSet(&row, \"OccursLevel\", 1);") && acp.Contains("ArRowIs(&q, 9, 4, \"PSLANGUAGES\", \"LANGUAGE_DESCR\", 0, 0, 120, 15, 0, 1)"),
            "new column after an existing one: after it, at the grid's level, 0,0,w,15");
        Check(acp.Contains("&row = &d.Get_Pft(7);") && acp.Contains("SecSet(&row, \"GrdColumnCount\", 3);"), "new column: the grid's column count follows");
        var level = Plan(path, baseline, baseline.Replace("  level: 1\n", "  level: 2\n"));
        Check(level.Problems.Any(p => p.Contains("level")), "changing an existing control's level: problem");

        // ---- related_to and the button actions on an edit
        var unrelate = Plan(path, baseline, baseline.Replace("    related_to: PSLANGUAGES.LANGUAGE_CD\n", ""));
        Show(unrelate, "related_to removed");
        string up = unrelate.Program ?? "";
        Check(unrelate.CanApply && up.Contains("&row = &d.Get_Pft(9);") && up.Contains("ArBit(Value(SecGet(&row, \"Use\")), 16, False)") && up.Contains("SecSet(&row, \"AssocFieldNum\", 0);"),
            "related_to removed: Use bit 16 cleared, AssocFieldNum 0");
        var toInsert = Plan(path, baseline, baseline.Replace("scroll_action: insert_row", "scroll_action: delete_row"));
        Check(toInsert.CanApply && toInsert.Program!.Contains("&row = &d.Get_Pft(10);") && toInsert.Program.Contains("SecSet(&row, \"ScrollAction\", 1);"), "scroll_action change: ScrollAction set in place");
        var actionChange = Plan(path, baseline, baseline.Replace("    action: peoplecode\n", "    action: toolbar_action\n    toolbar_action: save\n"));
        Show(actionChange, "action change");
        string acx = actionChange.Program ?? "";
        Check(actionChange.CanApply && acx.Contains("&d.Delete_Pft(3);") && acx.Contains("&row = &d.Append_Pft(2);") && acx.Contains("SecSet(&row, \"FieldType\", 14);") && acx.Contains("SecSet(&row, \"ToolAction\", 1);"),
            "push button action change: delete + add with the new action");
        var flag = Plan(path, baseline, baseline.Replace(inBox, inBox + "    display_only: true\n"));
        Check(flag.CanApply && flag.Program!.Contains("SecSet(&row, \"Use\", ArBit(Value(SecGet(&row, \"Use\")), 1, True));"), "display_only on: Use bit 1 set from the stored value");
        var image = Plan(path, baseline, baseline.Replace(btn, btn + "    button_image: ZZ_IMAGE\n"));
        Check(image.Problems.Any(p => p.Contains("button_image")), "button_image change: problem");

        // ---- header
        var header = Plan(path, baseline, baseline.Replace("description: Edit page", "description: Edited page").Replace("width: 600", "width: 640"));
        Show(header, "header");
        string hp = header.Program ?? "";
        Check(header.CanApply && hp.Contains("SecSet(&d, \"Descr\", \"Edited page\");") && hp.Contains("SecSet(&d, \"Rect.right\", 640);") && !hp.Contains("Get_Pft(") && hp.Contains("SELECT DESCR"),
            "header: description and size set; no control touched; read back");
        var ss = Plan(path, baseline, baseline.Replace("description: Edit page", "description: Edit page\nstyle_sheet: PSSTYLEDEF_SWAN"));
        Check(ss.CanApply && ss.Program!.Contains("SecSet(&d, \"StyleSheetName\", \"PSSTYLEDEF_SWAN\");"), "style sheet in PSSTYLSHEETDEFN: accepted");
        var ssBad = Plan(path, baseline, baseline.Replace("description: Edit page", "description: Edit page\nstyle_sheet: ZZ_IMAGE"));
        Check(ssBad.Problems.Any(p => p.Contains("ZZ_IMAGE")), "style sheet that's only an image (PSCONTDEFN) or missing: problem");
        var ssSub = Plan(path, baseline, baseline.Replace("description: Edit page", "description: Edit page\nstyle_sheet: ZZ_SUBSS"));
        Check(ssSub.Problems.Any(p => p.Contains("ZZ_SUBSS")), "sub style sheet: problem");
        var retype = Plan(path, baseline, baseline.Replace("type: standard", "type: subpage"));
        Check(retype.Problems.Any(p => p.Contains("type")), "page type change: problem");

        // ---- stale baseline
        var stale = Plan(path, baseline.Replace(footer, footer + "- static_text: Not stored\n  at: [8, 400]\n"), baseline.Replace(footer, footer + "- static_text: Not stored\n  at: [8, 400]\n"));
        Check(stale.Problems.Any(p => p.Contains("re-sync", StringComparison.OrdinalIgnoreCase) || p.Contains("Re-sync")), "baseline that doesn't match the stored page: problem (re-sync)");
        var newFoot = Plan(path, baseline, baseline.Replace(footer, footer + "- static_text: Last\n"));
        Check(newFoot.CanApply && newFoot.Program!.Contains("&row = &d.Append_Pft(12);") && newFoot.Operations.Any(o => o.Contains("at [8, 400]")), "add at the end: after the last row, below the footer");

        // ---- create: button actions and related display
        string create = """
            page: ZZ_C8_NEW
            controls:
            - grid: ZZ_C8_GRID
              record: PSLANGUAGES
              size: [400, 108]
              columns:
              - edit_box: PSLANGUAGES.LANGUAGE_CD
                display_control: true
              - edit_box: PSLANGUAGES.ISO_LOCALE
                display_only: true
                related_to: PSLANGUAGES.LANGUAGE_CD
            - push_button: ZZ_DEMO_WRK.SAVE_PB
              label: Add a row
              action: scroll_action
              scroll_action: insert_row
              scroll: ZZ_C8_GRID
            - push_button: ZZ_DEMO_WRK.SAVE_PB
              label: Save
              action: toolbar_action
              toolbar_action: save
            - push_button: ZZ_DEMO_WRK.SAVE_PB
              label: More
              action: secondary_page
              opens: ZZ_SEC_PG
            """;
        var cp = Plan(PageSyncHandler.PathFor("ZZ_C8_NEW"), null, create);
        Show(cp, "create with actions");
        string cpp = cp.Program ?? "";
        Dump("page-create-actions.pcode", cpp);
        Check(cp.CanApply, "create with scroll / toolbar / secondary page buttons and related display: applyable");
        string Block(string prog, int k) { int a = prog.IndexOf($"&row = &d.Append_Pft({k});"); int b = prog.IndexOf("&row = &d.Append_Pft(", a + 5); return a < 0 ? "" : prog[a..(b < 0 ? prog.Length : b)]; }
        Check(Block(cpp, 2).Contains("SecSet(&row, \"Use\", 16401);") && Block(cpp, 2).Contains("SecSet(&row, \"AssocFieldNum\", 1);"), "related display: Use bit 16 (+ display only), AssocFieldNum = the control field's index (0-based)");
        Check(Block(cpp, 3).Contains("SecSet(&row, \"FieldType\", 13);") && Block(cpp, 3).Contains("SecSet(&row, \"ScrollAction\", 2);") && Block(cpp, 3).Contains("SecSet(&row, \"AssocFieldNum\", 0);")
              && Block(cpp, 3).Contains("SecSet(&row, \"OccursLevel\", 1);"), "scroll action button: FieldType 13, ScrollAction 2, AssocFieldNum = grid index, at the grid's level");
        Check(Block(cpp, 4).Contains("SecSet(&row, \"FieldType\", 14);") && Block(cpp, 4).Contains("SecSet(&row, \"ToolAction\", 1);") && Block(cpp, 4).Contains("SecSet(&row, \"OccursLevel\", 0);"), "toolbar button: FieldType 14, ToolAction 1");
        Check(Block(cpp, 5).Contains("SecSet(&row, \"FieldType\", 21);") && Block(cpp, 5).Contains("SecSet(&row, \"SubPnlName\", \"ZZ_SEC_PG\");"), "secondary page button: FieldType 21, SubPnlName");
        Check(Regex.IsMatch(cpp, @"ArRowIs\(&q, 4, 13, ""ZZ_DEMO_WRK"", ""SAVE_PB"", \d+, \d+, \d+, \d+, 0, 1\)") && cpp.Contains("ArPageCount(\"ZZ_SEC_PG\") = 0"), "create read-back includes the association; opened page checked");
        var noScroll = Plan(PageSyncHandler.PathFor("ZZ_C8_NEW"), null, create.Replace("scroll: ZZ_C8_GRID", "scroll: ZZ_NOPE"));
        Check(noScroll.Problems.Any(p => p.Contains("ZZ_NOPE")), "scroll naming no grid / scroll area: problem");
        var farScroll = Plan(PageSyncHandler.PathFor("ZZ_C8_NEW"), null, create.Replace("- push_button: ZZ_DEMO_WRK.SAVE_PB\n  label: Add a row", "- static_text: between\n- push_button: ZZ_DEMO_WRK.SAVE_PB\n  label: Add a row"));
        Show(farScroll, "scroll action not after its grid");
        Check(farScroll.Problems.Any(p => p.Contains("right after")), "scroll action button not right after its grid: problem");
        var badTool = Plan(PageSyncHandler.PathFor("ZZ_C8_NEW"), null, create.Replace("toolbar_action: save", "toolbar_action: print"));
        Check(badTool.Problems.Any(p => p.Contains("print")), "unknown toolbar_action: problem");
        var noRel = Plan(PageSyncHandler.PathFor("ZZ_C8_NEW"), null, create.Replace("related_to: PSLANGUAGES.LANGUAGE_CD", "related_to: PSLANGUAGES.NOPE"));
        Check(noRel.Problems.Any(p => p.Contains("PSLANGUAGES.NOPE")), "related_to naming no control: problem");
        var secMissing = Plan(PageSyncHandler.PathFor("ZZ_C8_NEW"), null, create.Replace("opens: ZZ_SEC_PG", "opens: ZZ_SUB_PG"));
        Check(secMissing.Problems.Any(p => p.Contains("ZZ_SUB_PG")), "opens naming a subpage: problem");
        var link = Plan(PageSyncHandler.PathFor("ZZ_C8_NEW"), null, "page: ZZ_C8_NEW\ncontrols:\n- push_button: ZZ_DEMO_WRK.SAVE_PB\n  action: process\n  process_type: X\n  process: Y\n");
        Check(link.Problems.Any(p => p.Contains("process")), "process button: still refused");

        // ---- Task 8 review fixes
        // Read-back: OCCURSLEVEL of every row; a flag change is read back from FIELDUSE after the save (that bit only).
        Check(rp.Contains("OCCURSLEVEL FROM PSPNLFIELD") && rp.Contains("ArRowIs(&q, 7, 19, \"PSLANGUAGES\", \"\", 8, 220, 408, 328, 0, 1)"), "review: read-back compares OCCURSLEVEL of every row");
        string fp = flag.Program ?? "";
        int saveAt = fp.IndexOf("&d.UpdateDefn()");
        int useAt = fp.IndexOf("SELECT FIELDUSE FROM PSPNLFIELD WHERE PNLNAME = :1 AND FIELDNUM = :2\", \"ZZ_ED_PG\", 2, &use);");
        Check(saveAt > 0 && useAt > saveAt && fp.Contains("If ArHasBit(&use, 1) <> True Then"), "review: a display_only change is read back (FIELDUSE bit 1, after the save)");
        Check(!fp.Contains("16384"), "review: FIELDUSE 16384 is never compared");
        Check(up.Contains("If ArHasBit(&use, 16) <> False Then"), "review: related_to removal reads back bit 16 off");
        var hdr2 = Plan(path, baseline, baseline.Replace("description: Edit page", "description: Edit page\nlong_description: Longer words\ndeferred_processing: true").Replace("width: 600", "width: 640"));
        Show(hdr2, "header with long description and deferred processing");
        string h2 = hdr2.Program ?? "";
        Check(hdr2.CanApply && h2.Contains("DESCRLONG") && h2.Contains("DEFERPROC") && h2.Contains("Value(&v2) <> 640"), "review: header read-back checks long description, deferred processing, size as a number");

        // A grid holding an empty static text (sync leaves it out), first-column rebind, related_to set on an edit; FIELDNUMs with a gap.
        Dictionary<string, string> On(string page, Dictionary<string, string> r) { r["PNLNAME"] = page; return r; }
        tables["PSPNLDEFN"].Add(R("PNLNAME", "ZZ_ED_SP", "PNLTYPE", "0", "PANELRIGHT", "600", "PANELBOTTOM", "300", "DESCR", "Spacer page"));
        tables["PSPNLFIELD"].AddRange(new[]
        {
            On("ZZ_ED_SP", Row(1, 19, 1, 8, 8, 408, 116, "PSLANGUAGES", "", "Langs", use: 4096, pf: "ZZ_SP_GRID")),
            On("ZZ_ED_SP", Row(2, 4, 1, 0, 0, 60, 15, "PSLANGUAGES", "LANGUAGE_CD", "Code")),
            On("ZZ_ED_SP", Row(3, 4, 1, 0, 0, 80, 15, "PSLANGUAGES", "ISO_LOCALE", "Locale")),
            On("ZZ_ED_SP", Row(4, 0, 1, 300, 300, 0, 0, "", "", "")),
            On("ZZ_ED_SP", Row(5, 0, 0, 8, 130, 0, 0, "", "", "After")),
        });
        tables["PSPNLDEFN"].Add(R("PNLNAME", "ZZ_ED_GAP", "PNLTYPE", "0", "PANELRIGHT", "300", "PANELBOTTOM", "100"));
        tables["PSPNLFIELD"].AddRange(new[] { On("ZZ_ED_GAP", Row(1, 0, 0, 8, 8, 0, 0, "", "", "One")), On("ZZ_ED_GAP", Row(3, 0, 0, 8, 30, 0, 0, "", "", "Three")) });
        string spPath = PageSyncHandler.PathFor("ZZ_ED_SP");
        string spBase = new PageSyncHandler().Export("ZZ_ED_SP", db).First(f => f.RelativePath.EndsWith("page.yaml")).Content.Replace("\r\n", "\n");
        Console.WriteLine(spBase);
        string spGrid = Regex.Match(spBase, @"- grid: ZZ_SP_GRID\n(  .*\n)*").Value;
        Check(spGrid.Contains("ISO_LOCALE") && spBase.Contains("  - edit_box: PSLANGUAGES.LANGUAGE_CD\n") && spBase.Contains("  - edit_box: PSLANGUAGES.ISO_LOCALE\n"), "spacer page baseline as expected");
        var noSpGrid = Plan(spPath, spBase, spBase.Replace(spGrid, ""));
        Show(noSpGrid, "grid with a spacer deleted");
        Check(!noSpGrid.CanApply && noSpGrid.Problems.Any(p => p.Contains("ZZ_SP_GRID") && p.Contains("empty")), "review: deleting a grid that still holds an empty static text (not in the file): problem");
        var rebindFirst = Plan(spPath, spBase, spBase.Replace("  - edit_box: PSLANGUAGES.LANGUAGE_CD\n", "  - edit_box: PSLANGUAGES.LANGUAGE_DESCR\n"));
        Show(rebindFirst, "first column rebound");
        string rf = rebindFirst.Program ?? "";
        Check(rebindFirst.CanApply && rf.Contains("&d.Delete_Pft(2);") && rf.Contains("&row = &d.Append_Pft(1);") && rf.Contains("ArRowIs(&q, 2, 4, \"PSLANGUAGES\", \"LANGUAGE_DESCR\", 0, 0, 60, 15, 0, 1)"),
            "review: rebinding the first column puts the new one where the old one was (first), not last");
        var relate = Plan(spPath, spBase, spBase.Replace("  - edit_box: PSLANGUAGES.ISO_LOCALE\n", "  - edit_box: PSLANGUAGES.ISO_LOCALE\n    related_to: PSLANGUAGES.LANGUAGE_CD\n"));
        Show(relate, "related_to set on an edit");
        Check(relate.CanApply && relate.Warnings.Any(w => w.Contains("display_control")), "review: related_to set on an edit, naming a control that isn't display_control: warning");
        string gapBase = new PageSyncHandler().Export("ZZ_ED_GAP", db).First(f => f.RelativePath.EndsWith("page.yaml")).Content.Replace("\r\n", "\n");
        var gap = Plan(PageSyncHandler.PathFor("ZZ_ED_GAP"), gapBase, gapBase.Replace("static_text: One", "static_text: Uno"));
        Show(gap, "FIELDNUM gap");
        Check(!gap.CanApply && gap.Problems.Any(p => p.Contains("App Designer") && p.Contains("re-sync", StringComparison.OrdinalIgnoreCase)), "review: FIELDNUMs with a gap: problem");

        // ---- Task 7 review fixes
        var self = Plan(PageSyncHandler.PathFor("ZZ_SUB_PG"), "page: ZZ_SUB_PG\ntype: subpage\n", "page: ZZ_SUB_PG\ntype: subpage\ncontrols:\n- subpage: ZZ_SUB_PG\n");
        Check(self.Problems.Any(p => p.Contains("itself")), "a page placing itself as a subpage: problem");
        var selfNew = Plan(PageSyncHandler.PathFor("ZZ_C8_SELF"), null, "page: ZZ_C8_SELF\ncontrols:\n- push_button: ZZ_DEMO_WRK.SAVE_PB\n  action: secondary_page\n  opens: ZZ_C8_SELF\n");
        Check(selfNew.Problems.Any(p => p.Contains("itself")), "a button opening its own page: problem");
        var zeroNew = Plan(PageSyncHandler.PathFor("ZZ_C8_NEW"), null, "page: ZZ_C8_NEW\ncontrols:\n- edit_box: ZZ_DEMO_WRK.DESCR100\n  size: [0, 18]\n");
        Check(zeroNew.Problems.Any(p => p.Contains("size")), "create: size 0 on an edit box: problem");
        string recPath = RecordSyncHandler.PathFor("ZZ_DEMO_WRK");
        files[recPath] = "record: ZZ_DEMO_WRK\ntype: derived\nfields:\n- name: DESCR100\n- name: ZZ_SBR\n  subrecord: true\n";
        changed.Add(recPath);
        var viaSub = Plan(PageSyncHandler.PathFor("ZZ_C8_NEW"), null, "page: ZZ_C8_NEW\ncontrols:\n- edit_box: ZZ_DEMO_WRK.ZZ_SUBFLD\n");
        Show(viaSub, "field through a subrecord the agent adds");
        Check(viaSub.Problems.Count == 0 && viaSub.Waiting.Any(w => w.SatisfiedBy == recPath), "field from a subrecord the agent's record file adds: Waiting");
        files.Remove(recPath); changed.Remove(recPath);
        var ssNew = Plan(PageSyncHandler.PathFor("ZZ_C8_NEW"), null, "page: ZZ_C8_NEW\nstyle_sheet: PSSTYLEDEF_SWAN\ncontrols:\n- static_text: X\n");
        Check(ssNew.CanApply, "create: style sheet from PSSTYLSHEETDEFN accepted");
        tables["PSPNLDEFN"].Add(R("PNLNAME", "ZZ_FREE_PG", "PNLTYPE", "0"));
        var del = Plan(PageSyncHandler.PathFor("ZZ_FREE_PG"), "page: ZZ_FREE_PG\n", null);
        string delp = del.Program ?? "";
        Dump("page-delete2.pcode", delp);
        Check(del.CanApply && delp.Contains("SecCount1(\"PSPCMPROG\", \"OBJECTID1 = 9 AND OBJECTVALUE1 = :1 AND PROGSEQ = 0\", \"ZZ_FREE_PG\") <> 1") &&
              delp.IndexOf("<> 1 Then") < delp.IndexOf("&msg = ArDeletePc1();"), "delete: PeopleCode count (PROGSEQ 0 rows, one per program: final IMPORTANT-2) checked against the plan before the first delete");
        Check(delp.Contains("\"ERR: page PeopleCode \" | \"ZZ_FREE_PG.Activate\" | \": \" | &msg"), "delete: PeopleCode label in the ERR text goes through Str()");

        Console.WriteLine(fails == 0 ? "PageEditTests: all pass" : $"PageEditTests: {fails} FAILED");
        return fails;
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
