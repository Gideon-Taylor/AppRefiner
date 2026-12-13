using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync.Handlers;

/// <summary>Task 10b: PageLayoutHelper (layout_page / preview_page) and the submit-time layout warnings.</summary>
static class PageLayoutTests
{
    static int Tw(string s) => 6 * s.Length;

    static PageDocument Parse(string yaml)
    {
        if (!ManagedSql.TryParse<PageDocument>(yaml, out var doc, out var why)) throw new Exception("doesn't parse: " + why);
        return doc!;
    }

    static (int L, int T, int R, int B) Rect(PageControlDocument c) =>
        (c.At![0], c.At[1], c.At[0] + (c.Size?[0] ?? 0), c.At[1] + (c.Size?[1] ?? 0));

    static bool Intersects((int L, int T, int R, int B) a, (int L, int T, int R, int B) b) =>
        a.L < b.R && b.L < a.R && a.T < b.B && b.T < a.B;

    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

        // ---- 1. Three labelled edit boxes, no at: one left edge after the widest label, one per row, no overlaps.
        var three = Parse("""
            page: ZZ_LAYOUT_PG
            controls:
            - edit_box: ZZ_REC.NAME
              label: Name
            - edit_box: ZZ_REC.DESCR
              label: Description
            - edit_box: ZZ_REC.ID
              label: ID
            """);
        var laid = PageLayoutHelper.Layout(three, Tw, _ => null);
        var c3 = laid.Controls!;
        int column = (8 + Tw("Description") + PageLayoutHelper.LabelGap + 3) / 4 * 4;
        Check(c3.All(c => c.At != null && c.Size != null), "1: every control gets at and size");
        Check(c3.All(c => c.At![0] == column), $"1: one left edge after the widest label ({column}): " + string.Join(", ", c3.Select(c => c.At?[0])));
        Check(c3[0].At![1] == 8 && c3[1].At![1] > c3[0].At![1] && c3[2].At![1] - c3[1].At![1] == c3[1].At![1] - c3[0].At![1],
            "1: first row at the top margin, tops increase by one row height: " + string.Join(", ", c3.Select(c => c.At?[1])));
        Check(c3.All(c => c.At![0] % 4 == 0 && c.At[1] % 4 == 0), "1: positions on the 4 px grid");
        Check(c3[1].Size![0] == PageControlDefaults.DefaultSize("edit_box", 0).Width, "1: missing size filled the way Apply would");
        Check(three.Controls!.All(c => c.At == null && c.Size == null), "1: the input document is left as it was");
        var p1 = PageLayoutHelper.Check(laid, Tw);
        Check(p1.Count == 0, "1: laid-out page has no problems: " + string.Join(" | ", p1));

        // ---- 2. A control that has at stays; the others avoid it.
        var fixedDoc = Parse("""
            page: ZZ_LAYOUT_PG
            controls:
            - edit_box: ZZ_REC.NAME
              label: Name
            - edit_box: ZZ_REC.FIXED
              label: Fixed
              at: [80, 8]
              size: [100, 18]
            - edit_box: ZZ_REC.ID
              label: ID
            """);
        var laid2 = PageLayoutHelper.Layout(fixedDoc, Tw, _ => 10);
        var c2 = laid2.Controls!;
        Check(c2[1].At is [80, 8] && c2[1].Size is [100, 18], "2: the placed control keeps its at and size");
        Check(!Intersects(Rect(c2[0]), Rect(c2[1])) && !Intersects(Rect(c2[2]), Rect(c2[1])) && !Intersects(Rect(c2[0]), Rect(c2[2])),
            "2: the others avoid it: " + string.Join(", ", c2.Select(c => $"[{c.At?[0]},{c.At?[1]}]")));
        Check(c2[0].Size![0] == PageControlDefaults.DefaultSize("edit_box", 10).Width, "2: edit box width from the field length");
        var p2 = PageLayoutHelper.Check(laid2, Tw);
        Check(p2.Count == 0, "2: no problems after layout: " + string.Join(" | ", p2));

        // ---- 3. A group box grows to hold its children.
        var boxDoc = Parse("""
            page: ZZ_LAYOUT_PG
            controls:
            - group_box: Details
              controls:
              - edit_box: ZZ_REC.NAME
                label: Name
              - edit_box: ZZ_REC.DESCR
                label: Description
            - push_button: ZZ_REC.GO_PB
              label: Go
            """);
        var laid3 = PageLayoutHelper.Layout(boxDoc, Tw, f => f == "DESCR" ? 60 : 30);
        var box = laid3.Controls![0];
        var kids = box.Controls!;
        var br = Rect(box);
        Check(box.At is [8, 8], "3: group box at the top margin");
        Check(kids.All(k => k.At![1] >= br.T + 20), "3: children below the group box title");
        Check(kids.All(k => Rect(k).R + 8 <= br.R && Rect(k).B + 8 <= br.B && k.At![0] - Tw(k.Label!) - PageLayoutHelper.LabelGap >= br.L + 8),
            $"3: group box [{br.L},{br.T},{br.R},{br.B}] holds its children and their labels: " + string.Join(", ", kids.Select(k => $"{Rect(k)}")));
        Check(kids[0].At![0] == kids[1].At![0], "3: children share one left edge");
        var button = laid3.Controls[1];
        Check(button.At![1] >= br.B && button.Size is [93, 22], "3: push button on its own row below the box, Apply's size");
        var p3 = PageLayoutHelper.Check(laid3, Tw);
        Check(p3.Count == 0, "3: no problems: " + string.Join(" | ", p3));

        // A group box with at but no size and five children: grows past its default height.
        var tall = Parse("""
            page: ZZ_LAYOUT_PG
            controls:
            - group_box: Many
              at: [8, 40]
              controls:
              - edit_box: ZZ_REC.A
                label: A
              - edit_box: ZZ_REC.B
                label: B
              - edit_box: ZZ_REC.C
                label: C
              - edit_box: ZZ_REC.D
                label: D
              - edit_box: ZZ_REC.E
                label: E
            """);
        var tallBox = PageLayoutHelper.Layout(tall, Tw, _ => 10).Controls![0];
        Check(tallBox.At is [8, 40] && tallBox.Size![1] > PageControlDefaults.DefaultSize("group_box", 0).Height
              && tallBox.Controls!.All(k => Rect(k).B + 8 <= Rect(tallBox).B), "3: group box with five rows grows to hold them: " + $"{Rect(tallBox)}");

        // Grid columns: size only, no at.
        var gridDoc = Parse("""
            page: ZZ_LAYOUT_PG
            controls:
            - grid: ZZ_LINES
              record: ZZ_LINE
              columns:
              - edit_box: ZZ_LINE.DESCR
            """);
        var grid = PageLayoutHelper.Layout(gridDoc, Tw, _ => 30).Controls![0];
        Check(grid.At is [8, 8] && grid.Size != null && grid.Columns![0].At == null && grid.Columns[0].Size is [_, 15],
            "grid placed; its column gets size [width, 15] and no at");

        // ---- 4. Check.
        var bad = Parse("""
            page: ZZ_LAYOUT_PG
            size: {width: 400, height: 200}
            controls:
            - edit_box: ZZ_REC.ONE
              label: One
              at: [100, 20]
              size: [60, 18]
            - edit_box: ZZ_REC.TWO
              label: Two
              at: [100, 20]
              size: [60, 18]
            - push_button: ZZ_REC.OUT_PB
              label: Out
              at: [400, 100]
              size: [93, 22]
            - edit_box: ZZ_REC.LONG
              label: A very long label indeed
              at: [100, 60]
              size: [60, 18]
            - static_text: Blocker
              at: [40, 60]
            - group_box: Box
              at: [8, 120]
              size: [200, 60]
              controls:
              - edit_box: ZZ_REC.AWAY
                label: Away
                at: [300, 20]
                size: [40, 18]
            """);
        var p4 = PageLayoutHelper.Check(bad, Tw);
        foreach (var x in p4) Console.WriteLine("  check: " + x);
        Check(p4.Any(m => m.Contains("edit_box ZZ_REC.ONE") && m.Contains("edit_box ZZ_REC.TWO") && m.Contains("overlap")), "4: same rectangle: overlap");
        Check(p4.Any(m => m.Contains("push_button ZZ_REC.OUT_PB") && m.Contains("outside the page")), "4: x = page width: outside the page");
        Check(p4.Any(m => m.Contains("edit_box ZZ_REC.LONG") && m.Contains("label") && m.Contains("static_text Blocker")), "4: label runs into another control");
        Check(p4.Any(m => m.Contains("edit_box ZZ_REC.AWAY") && m.Contains("group_box Box") && m.Contains("outside")), "4: listed in a group box, placed outside it");
        Check(!p4.Any(m => m.Contains("edit_box ZZ_REC.ONE") && m.Contains("outside the page")), "4: a control inside the page isn't reported outside it");

        // ---- 5. MeasureText (GDI, MS Sans Serif 8 pt).
        int wDescr = PageLayoutHelper.MeasureText("Description", null), wId = PageLayoutHelper.MeasureText("ID", "PSSTYLEDEF");
        Check(wDescr > wId && wId > 0 && wDescr < 120, $"5: MeasureText: Description {wDescr} px, ID {wId} px");

        // ---- 6. RenderPng: a PNG the page's size; the sample page from the spec, laid out.
        var spec = Parse("""
            page: ZZ_DEMO_PG
            type: standard
            description: Demo page
            size: {width: 600, height: 300}
            controls:
            - group_box: Details
              at: [8, 8]
              size: [580, 120]
              controls:
              - edit_box: ZZ_DEMO_WRK.DESCR100
                at: [20, 36]
                size: [400, 20]
                label: Message
              - push_button: ZZ_DEMO_WRK.SAVE_PB
                at: [20, 72]
                size: [120, 24]
                label: Click me
            - static_text: Press the button to fill the message.
              at: [8, 140]
            """);
        var specProblems = PageLayoutHelper.Check(spec, s => PageLayoutHelper.MeasureText(s, null));
        foreach (var x in specProblems) Console.WriteLine("  spec check: " + x);
        byte[] png = PageLayoutHelper.RenderPng(spec, specProblems);
        Check(png.Length > 100 && png[0] == 0x89 && png[1] == (byte)'P' && png[2] == (byte)'N' && png[3] == (byte)'G', "6: RenderPng returns a PNG");
        using (var ms = new MemoryStream(png))
        using (var img = System.Drawing.Image.FromStream(ms))
            Check(img.Width == 600 && img.Height == 300, $"6: 1:1 with the page size ({img.Width} x {img.Height})");
        string scratch = Path.GetDirectoryName(HarnessPaths.Out("preview-spec.png"))!;
        File.WriteAllBytes(Path.Combine(scratch, "preview-spec.png"), png);

        var unplaced = Parse("""
            page: ZZ_DEMO_PG
            description: Demo page
            controls:
            - group_box: Details
              controls:
              - edit_box: ZZ_DEMO_WRK.DESCR100
                label: Message
              - edit_box: ZZ_DEMO_WRK.STATUS
                label: Status
              - check_box: ZZ_DEMO_WRK.ACTIVE
                label: Active
              - push_button: ZZ_DEMO_WRK.SAVE_PB
                label: Click me
            - static_text: Press the button to fill the message.
            - grid: ZZ_LINES
              record: ZZ_LINE
              label: Lines
              columns:
              - edit_box: ZZ_LINE.LINE_NBR
                label: Line
              - edit_box: ZZ_LINE.DESCR
                label: Description
            """);
        var laidSpec = PageLayoutHelper.Layout(unplaced, s => PageLayoutHelper.MeasureText(s, null), f => f switch { "DESCR100" => 100, "STATUS" => 1, "DESCR" => 30, _ => 3 });
        var laidProblems = PageLayoutHelper.Check(laidSpec, s => PageLayoutHelper.MeasureText(s, null));
        Check(laidProblems.Count == 0, "6: laid-out sample has no problems: " + string.Join(" | ", laidProblems));
        File.WriteAllBytes(Path.Combine(scratch, "preview-laidout.png"), PageLayoutHelper.RenderPng(laidSpec, laidProblems));
        string sketch = PageSyncHandler.Sketch(laidSpec, _ => null);
        Console.WriteLine(sketch);
        Check(sketch.Contains("Details") && sketch.Contains("DESCR100") && sketch.Contains("< Click me >") && sketch.Contains("grid ZZ_LINES"),
            "6: sketch drawn from a PageDocument");

        // ---- 7. Patching the agent's file: at / size go in after the type key, the rest is kept.
        string text = "# my notes\npage: ZZ_LAYOUT_PG\ncontrols:\n- edit_box: ZZ_REC.NAME   # first\n  label: Name\n- group_box: Box\n  controls:\n  - edit_box: ZZ_REC.ID\n    label: ID\n";
        var (patched, filled) = PageLayoutHelper.WriteLayout(text, PageLayoutHelper.Layout(Parse(text), Tw, _ => 10));
        Console.WriteLine(patched);
        Check(patched.StartsWith("# my notes\n") && patched.Contains("# first") && filled == 3, $"7: comments kept, 3 controls filled ({filled})");
        var reread = Parse(patched);
        Check(reread.Controls![0].At != null && reread.Controls[1].At != null && reread.Controls[1].Controls![0].At != null
              && reread.Controls[1].Controls![0].Label == "ID", "7: patched file reads back with positions");
        Check(patched.Contains("\n  at: [") && patched.Contains("\n    at: ["), "7: indentation follows the mapping");
        var again = PageLayoutHelper.WriteLayout(patched, PageLayoutHelper.Layout(reread, Tw, _ => 10));
        Check(again.Text == patched && again.Filled == 0, "7: laying out a laid-out file changes nothing");
        string crlf = text.Replace("\n", "\r\n");
        Check(PageLayoutHelper.WriteLayout(crlf, PageLayoutHelper.Layout(Parse(crlf), Tw, _ => 10)).Text.Contains("\r\n  at: ["), "7: CRLF file keeps CRLF");

        // ---- 8. PageChanges: overlap / bounds at submit are warnings.
        var db = FakeDb.Create(new()
        {
            ["PSRECDEFN"] = new() { R("RECNAME", "ZZ_DEMO_WRK", "RECTYPE", "2") },
            ["PSRECFIELD"] = new()
            {
                R("RECNAME", "ZZ_DEMO_WRK", "FIELDNAME", "DESCR100", "USEEDIT", "0"),
                R("RECNAME", "ZZ_DEMO_WRK", "FIELDNAME", "STATUS", "USEEDIT", "0"),
            },
            ["PSRECFIELDDB"] = new(),
            ["PSDBFIELD"] = new() { R("FIELDNAME", "DESCR100", "LENGTH", "100"), R("FIELDNAME", "STATUS", "LENGTH", "1") },
            ["PSPNLDEFN"] = new(),
            ["PSCONTDEFN"] = new(),
        });
        var type = new PageChanges();
        ManagedPlan Plan(string after) => type.Plan(new ManagedContext("pages/ZZ_LAY_PG/page.yaml", null, after, db, _ => null));
        var overlap = Plan("""
            page: ZZ_LAY_PG
            size: {width: 300, height: 100}
            controls:
            - edit_box: ZZ_DEMO_WRK.DESCR100
              label: Message
              at: [100, 8]
              size: [100, 18]
            - edit_box: ZZ_DEMO_WRK.STATUS
              label: Status
              at: [100, 8]
              size: [100, 18]
            - static_text: Way out
              at: [500, 8]
            """);
        foreach (var x in overlap.Problems) Console.WriteLine("  problem: " + x);
        foreach (var x in overlap.Warnings) Console.WriteLine("  warning: " + x);
        Check(overlap.Problems.Count == 0 && overlap.Warnings.Any(w => w.Contains("overlap")), "8: overlapping controls: a warning, not a problem");
        Check(overlap.Warnings.Any(w => w.Contains("static_text Way out") && w.Contains("outside the page")), "8: control outside the page: a warning");
        var stacked = Plan("""
            page: ZZ_LAY_PG
            controls:
            - edit_box: ZZ_DEMO_WRK.DESCR100
              label: Message
              at: [100, 8]
            - edit_box: ZZ_DEMO_WRK.STATUS
              label: Status
            """);
        Check(stacked.Problems.Count == 0 && !stacked.Warnings.Any(w => w.Contains("overlap")), "8: a control Apply stacks below the one before: no overlap warning");
        // A label taken from the agent's changed field / record file moves the control Apply places: those files are content.
        {
            const string noLabel = "page: ZZ_LAY_PG\ncontrols:\n- edit_box: ZZ_DEMO_WRK.DESCR100\n";
            var agentFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["fields/DESCR100.yaml"] = "field: DESCR100\ntype: character\nlength: 100\nlabels:\n- id: DESCR100\n  long: A very long description label indeed\n  short: Descr\n  default: true\n- id: ALT\n  long: Alt\n  short: Alt\n",
            };
            ManagedPlan PlanWith(string after, bool changed) => type.Plan(new ManagedContext("pages/ZZ_LAY_PG/page.yaml", null, after, db,
                p => agentFiles.TryGetValue(p, out var t) ? t : null, p => changed && agentFiles.ContainsKey(p)));
            var fromFile = PlanWith(noLabel, true);
            Check(fromFile.ContentFiles.SequenceEqual(new[] { "fields/DESCR100.yaml" }), "8b: label from the agent's field file: the file is content (" + string.Join(", ", fromFile.ContentFiles) + ")");
            Check(PlanWith(noLabel, false).ContentFiles.Count == 0, "8b: field file not a change: the label is the database's, no content file");
            Check(PlanWith(noLabel.Replace("DESCR100\n", "DESCR100\n  label: Message\n"), true).ContentFiles.Count == 0, "8b: the page gives the label itself: no content file");
            Check(PlanWith(noLabel.Replace("DESCR100\n", "DESCR100\n  at: [100, 8]\n"), true).ContentFiles.Count == 0, "8b: the page gives at: the label doesn't place it, no content file");
            agentFiles["records/ZZ_DEMO_WRK/record.yaml"] = "record: ZZ_DEMO_WRK\ntype: derived\nfields:\n- name: DESCR100\n  label_id: ALT\n- name: STATUS\n";
            var withRecord = PlanWith(noLabel, true);
            Check(withRecord.ContentFiles.OrderBy(f => f).SequenceEqual(new[] { "fields/DESCR100.yaml", "records/ZZ_DEMO_WRK/record.yaml" }),
                "8b: label id from the agent's record file: both files are content (" + string.Join(", ", withRecord.ContentFiles) + ")");
        }
        var outside = Plan("""
            page: ZZ_LAY_PG
            controls:
            - group_box: Box
              at: [8, 8]
              size: [200, 60]
              controls:
              - edit_box: ZZ_DEMO_WRK.STATUS
                label: Status
                at: [300, 20]
            """);
        Check(outside.Warnings.Count(w => w.Contains("placed outside it")) == 1, "8: outside a group box warned once: " + string.Join(" | ", outside.Warnings));

        // ---- 9. Fix round: label geometry (probe 2026-12-11: edit box / drop-down / long edit labels sit left of at).
        Check(PageControlDefaults.LabelSideOf("edit_box") == PageControlDefaults.LabelSide.Left && PageControlDefaults.LabelSideOf("drop_down") == PageControlDefaults.LabelSide.Left
              && PageControlDefaults.LabelSideOf("long_edit") == PageControlDefaults.LabelSide.Left && PageControlDefaults.LabelSideOf("check_box") == PageControlDefaults.LabelSide.Right
              && PageControlDefaults.LabelSideOf("push_button") == PageControlDefaults.LabelSide.None, "9: one label-side rule");
        var applyDoc = Parse("""
            page: ZZ_LAYOUT_PG
            controls:
            - static_text: Heading
            - edit_box: ZZ_REC.DESCR
              label: Description
            - group_box: Box
              at: [8, 100]
              size: [300, 80]
              controls:
              - edit_box: ZZ_REC.ID
                label: ID
            """);
        var applied = PageLayoutHelper.PlaceLikeApply(applyDoc, _ => 10, Tw);
        int room = PageLayoutHelper.LeftForLabel(0, Tw("Description"));
        Check(room == 80 && applied.Controls![1].At![0] == room, $"9: Apply leaves room for the label left of at ({applied.Controls[1].At![0]}, want {room})");
        Check(applied.Controls[2].Controls![0].At![0] == PageLayoutHelper.LeftForLabel(8, Tw("ID")), "9: inside a group box too");
        Check(PageLayoutHelper.Check(applied, Tw).Count == 0, "9: Apply's default placement has no label problems: " + string.Join(" | ", PageLayoutHelper.Check(applied, Tw)));

        // Check with field lengths: an edit box without size is as wide as Apply makes it.
        var sized = Parse("""
            page: ZZ_LAYOUT_PG
            controls:
            - edit_box: ZZ_REC.DESCR100
              label: D
              at: [40, 8]
            - edit_box: ZZ_REC.OTHER
              label: O
              at: [200, 8]
              size: [40, 18]
            """);
        Check(!PageLayoutHelper.Check(sized, Tw).Any(m => m.Contains("overlap")) && PageLayoutHelper.Check(sized, Tw, f => f == "DESCR100" ? 100 : null).Any(m => m.Contains("overlap")),
            "9: Check takes field lengths for a missing size");

        // Subpage size from the subpage.
        var sub = PageLayoutHelper.PlaceLikeApply(Parse("page: X\ncontrols:\n- subpage: ZZ_SUB\n"), _ => null, Tw, p => p == "ZZ_SUB" ? (300, 40) : null);
        Check(sub.Controls![0].Size is [300, 40], "9: a subpage takes the subpage's size");

        // Default labels fill a clone; WriteLayout writes only at / size.
        string unlabelled = "page: X\ncontrols:\n- edit_box: ZZ_REC.NAME\n- edit_box: ZZ_REC.ID\n  label: Own\n";
        var withLabels = PageLayoutHelper.WithLabels(Parse(unlabelled), (rec, fld) => fld == "NAME" ? "Full Name" : "nope");
        Check(withLabels.Controls![0].Label == "Full Name" && withLabels.Controls[1].Label == "Own", "9: WithLabels fills only missing labels");
        var labelledText = PageLayoutHelper.WriteLayout(unlabelled, PageLayoutHelper.Layout(withLabels, Tw, _ => 10)).Text;
        Check(!labelledText.Contains("Full Name") && labelledText.Contains("at: ["), "9: the default label isn't written into the file");

        // A comment above the second key stays with it.
        string commented = "page: X\ncontrols:\n- edit_box: ZZ_REC.NAME\n  # the label\n  label: Name\n";
        string placedText = PageLayoutHelper.WriteLayout(commented, PageLayoutHelper.Layout(Parse(commented), Tw, _ => 10)).Text;
        Check(placedText.Contains("- edit_box: ZZ_REC.NAME\n  at: [") && placedText.Contains("  # the label\n  label: Name"), "9: at goes after the first key, before a comment on the next: " + placedText);

        // Submit: unplaced controls are one layout_page warning, not label-edge warnings.
        var unplacedPlan = Plan("""
            page: ZZ_LAY_PG
            controls:
            - edit_box: ZZ_DEMO_WRK.DESCR100
              label: Message
            - edit_box: ZZ_DEMO_WRK.STATUS
              label: Status
            """);
        foreach (var x in unplacedPlan.Warnings) Console.WriteLine("  warning: " + x);
        foreach (var x in unplacedPlan.Operations) Console.WriteLine("  op: " + x);
        Check(unplacedPlan.Warnings.Any(w => w.Contains("2 control") && w.Contains("layout_page")) && !unplacedPlan.Warnings.Any(w => w.Contains("left edge") || w.Contains("off the left")),
            "9: unplaced controls: one 'call layout_page' warning, no label-edge warnings");
        int want = PageLayoutHelper.LeftForLabel(0, PageLayoutHelper.MeasureText("Message", null));
        Check(unplacedPlan.Operations.Any(o => o.Contains("DESCR100") && o.Contains($"at [{want}, 8]")), $"9: Apply puts the first edit box right of its label (at [{want}, 8])");
        var givenAt = Plan("""
            page: ZZ_LAY_PG
            controls:
            - edit_box: ZZ_DEMO_WRK.DESCR100
              label: Message
              at: [8, 8]
            """);
        Check(givenAt.Warnings.Any(w => w.Contains("off the left of the page")), "9: a label the file's own at pushes off the page: warned");

        // Sync sketch: LBLLOC isn't the label's side (probe: type 4 labels sit left of the field with LBLLOC 0 and 1).
        var syncDb = FakeDb.Create(new()
        {
            ["PSPNLDEFN"] = new() { R("PNLNAME", "ZZ_DEMO_PG", "PNLTYPE", "0", "PANELRIGHT", "600", "PANELBOTTOM", "100") },
            ["PSPNLFIELD"] = new()
            {
                R("PNLNAME", "ZZ_DEMO_PG", "FIELDNUM", "1", "FIELDTYPE", "4", "OCCURSLEVEL", "0", "FIELDLEFT", "148", "FIELDTOP", "8", "FIELDRIGHT", "300",
                  "FIELDBOTTOM", "26", "RECNAME", "ZZ_REC", "FIELDNAME", "DESCR", "LBLTEXT", "Description", "LBLTYPE", "3", "LBLLOC", "1", "FIELDUSE", "0"),
            },
        });
        string syncSketch = new PageSyncHandler().Export("ZZ_DEMO_PG", syncDb).First(f => f.RelativePath.Replace('\\', '/').EndsWith("layout.txt")).Content;
        Check(syncSketch.Contains("Description: [DESCR") && !syncSketch.Contains("] Description"), "9: sync sketch draws an LBLLOC 1 edit box label on the left: " + syncSketch);

        return fails;
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
