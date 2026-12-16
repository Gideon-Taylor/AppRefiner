using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Connector;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using System.Drawing;
using System.Reflection;

// E2E feedback E2 (push button style: button / hyperlink) and E3 (labels of fields that are only the agent's fields/*.yaml).
static class E2eFixBTests
{
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }

    const string GreetingField = """
        field: ZZ_X_GREETING
        type: char
        length: 60
        labels:
        - id: ZZ_X_GREETING
          long: Greeting
          short: Greeting
          default: true
        """;

    public static int Run()
    {
        fails = 0;
        Console.WriteLine("==== E2eFixBTests");
        Labels();
        Style();
        RoundTrip();
        return fails;
    }

    // ------------------------------------------------------------------ E3

    static void Labels()
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSRECDEFN"] = new() { R("RECNAME", "ZZ_X_WRK", "RECTYPE", "2"), R("RECNAME", "ZZ_OLD_WRK", "RECTYPE", "2") },
            ["PSRECFIELD"] = new()
            {
                R("RECNAME", "ZZ_OLD_WRK", "FIELDNAME", "DESCR", "USEEDIT", "0", "LABEL_ID", ""),
                R("RECNAME", "ZZ_OLD_WRK", "FIELDNAME", "NAME", "USEEDIT", "0", "LABEL_ID", "NAME_ALT"),
            },
            ["PSRECFIELDDB"] = new(),
            ["PSDBFIELD"] = new() { R("FIELDNAME", "DESCR", "LENGTH", "30"), R("FIELDNAME", "NAME", "LENGTH", "50") },
            ["PSDBFLDLABL"] = new()
            {
                R("FIELDNAME", "DESCR", "LABEL_ID", "DESCR", "LONGNAME", "Description", "DEFAULT_LABEL", "1"),
                R("FIELDNAME", "NAME", "LABEL_ID", "NAME", "LONGNAME", "Name", "DEFAULT_LABEL", "1"),
                R("FIELDNAME", "NAME", "LABEL_ID", "NAME_ALT", "LONGNAME", "Full Name", "DEFAULT_LABEL", "0"),
            },
        };
        var db = FakeDb.Create(tables);

        // The shared lookup.
        var agent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [FieldSyncHandler.PathFor("ZZ_X_GREETING")] = GreetingField,
        };
        var labels = new PageFieldLabels(p => agent.TryGetValue(p, out var t) ? t : null, db);
        Check(labels.DefaultLabel("ZZ_X_WRK", "ZZ_X_GREETING") == "Greeting", "E3: a field only in the agent's fields/ZZ_X_GREETING.yaml: its default label (Greeting): " + labels.DefaultLabel("ZZ_X_WRK", "ZZ_X_GREETING"));
        Check(labels.DefaultLabel("ZZ_OLD_WRK", "DESCR") == "Description", "E3: a database field: PSDBFLDLABL default label");
        Check(labels.DefaultLabel("ZZ_OLD_WRK", "NAME") == "Full Name", "E3: the record field's LABEL_ID picks the label");
        agent[FieldSyncHandler.PathFor("DESCR")] = "field: DESCR\ntype: char\nlength: 30\nlabels:\n- id: DESCR\n  long: Describe it\n  short: Descr\n  default: true\n";
        var labels2 = new PageFieldLabels(p => agent.TryGetValue(p, out var t) ? t : null, db);
        Check(labels2.DefaultLabel("ZZ_OLD_WRK", "DESCR") == "Describe it", "E3: the agent's field file wins over the database");
        agent[RecordSyncHandler.PathFor("ZZ_X_WRK")] = "record: ZZ_X_WRK\ntype: derived\nfields:\n- name: ZZ_X_GREETING\n  label_id: ZZ_X_GREET2\n";
        agent[FieldSyncHandler.PathFor("ZZ_X_GREETING")] = GreetingField + "\n- id: ZZ_X_GREET2\n  long: Your greeting\n  short: Greeting\n";
        var labels3 = new PageFieldLabels(p => agent.TryGetValue(p, out var t) ? t : null, db);
        Check(labels3.DefaultLabel("ZZ_X_WRK", "ZZ_X_GREETING") == "Your greeting", "E3: the agent's record file's label_id picks among the agent's labels: " + labels3.DefaultLabel("ZZ_X_WRK", "ZZ_X_GREETING"));
        var blankLong = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [FieldSyncHandler.PathFor("DESCR")] = "field: DESCR\ntype: char\nlength: 30\nlabels:\n- id: DESCR\n  long: ''\n  short: Descr\n  default: true\n",
            [RecordSyncHandler.PathFor("ZZ_OLD_WRK")] = "record: ZZ_OLD_WRK\ntype: derived\nfields:\n- name: DESCR\n- name: NAME\n",
        };
        var labels4 = new PageFieldLabels(p => blankLong.TryGetValue(p, out var t) ? t : null, db);
        Check(labels4.DefaultLabel("ZZ_OLD_WRK", "DESCR") == "Description", "E3 review fix: an agent field file with no usable long label falls through to PSDBFLDLABL: " + labels4.DefaultLabel("ZZ_OLD_WRK", "DESCR"));
        Check(labels4.DefaultLabel("ZZ_OLD_WRK", "NAME") == "Full Name", "E3 review fix: a record file without label_id still takes PSRECFIELD.LABEL_ID: " + labels4.DefaultLabel("ZZ_OLD_WRK", "NAME"));
        var none = new PageFieldLabels(_ => null, null);
        Check(none.DefaultLabel("ZZ_X_WRK", "ZZ_X_GREETING") == null, "E3: no file and no database: null");
        agent.Remove(RecordSyncHandler.PathFor("ZZ_X_WRK"));
        agent[FieldSyncHandler.PathFor("ZZ_X_GREETING")] = GreetingField;

        // preview_page / layout_page through the connector, in a session folder with the agent's field file.
        string root = Path.Combine(Path.GetTempPath(), "ar-e3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            void Write(string rel, string text)
            {
                string full = SyncPaths.Absolute(root, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text);
            }
            Write(FieldSyncHandler.PathFor("ZZ_X_GREETING"), GreetingField);
            const string Page = "page: ZZ_X_PG\ncontrols:\n- edit_box: ZZ_X_WRK.ZZ_X_GREETING\n- push_button: ZZ_X_WRK.ZZ_X_BTN\n  label: Say Hello\n";
            Write(PageSyncHandler.PathFor("ZZ_X_PG"), Page);
            var session = new CodeAssistSession(root, "ZZ_X", null!);
            var tools = new ConnectorTools();
            string preview = "";
            try { preview = tools.PreviewPageAsync(session, PageSyncHandler.PathFor("ZZ_X_PG"), CancellationToken.None).Result["sketch"]?.ToString() ?? ""; }
            catch (Exception ex) { preview = "threw " + ex; }
            Check(preview.Contains("Greeting") && !SketchShowsRawName(preview),
                "E3: preview_page labels the agent's new field Greeting, not ZZ_X_GREETING: " + Short(preview));
            string layout = "";
            try { layout = tools.LayoutPageAsync(session, PageSyncHandler.PathFor("ZZ_X_PG"), CancellationToken.None).Result["sketch"]?.ToString() ?? ""; }
            catch (Exception ex) { layout = "threw " + ex; }
            Check(layout.Contains("Greeting") && !SketchShowsRawName(layout), "E3: layout_page labels it Greeting too: " + Short(layout));
            string laid = File.ReadAllText(SyncPaths.Absolute(root, PageSyncHandler.PathFor("ZZ_X_PG")));
            // The label column is measured with "Greeting" (narrower than ZZ_X_GREETING): the edit box starts left of where the raw name would put it.
            int greetingLeft = AtX(laid, "edit_box");
            int rawLeft = AtX(PageLayoutHelper.WriteLayout(Page, PageLayoutHelper.Layout(PageLayoutHelper.WithLabels(Parse(Page), (r, f) => f),
                t => PageLayoutHelper.MeasureText(t, null), _ => 60, _ => null)).Text, "edit_box");
            Check(greetingLeft > 0 && greetingLeft < rawLeft, $"E3: label column measured with Greeting ({greetingLeft} < {rawLeft} with the raw name)");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }

        // PageChanges uses the same lookup: a new page over the agent's new field places the edit box right of "Greeting".
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [FieldSyncHandler.PathFor("ZZ_X_GREETING")] = GreetingField,
            [RecordSyncHandler.PathFor("ZZ_X_WRK")] = "record: ZZ_X_WRK\ntype: derived\nfields:\n- name: ZZ_X_GREETING\n",
        };
        var changed = new HashSet<string>(files.Keys, StringComparer.OrdinalIgnoreCase);
        var type = new PageChanges();
        var plan = type.Plan(new ManagedContext(PageSyncHandler.PathFor("ZZ_X_PG"), null, "page: ZZ_X_PG\ncontrols:\n- edit_box: ZZ_X_WRK.ZZ_X_GREETING\n", db,
            p => files.TryGetValue(p, out var t) ? t : null, p => changed.Contains(p),
            folder => files.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList()));
        int expect = PageLayoutHelper.LeftForLabel(0, PageLayoutHelper.MeasureText("Greeting", null));
        Console.WriteLine("  ops: " + string.Join(" | ", plan.Operations) + " waiting: " + string.Join(" | ", plan.Waiting.Select(w => w.Message)));
        Check(plan.Operations.Any(o => o.Contains($"at [{expect}, 8]")), $"E3: Apply places the edit box after the label Greeting (at [{expect}, 8])");
    }

    static bool SketchShowsRawName(string sketch) => Count(sketch, "ZZ_X_GREETING") > Count(sketch, "[ZZ_X_GREETING");
    static int Count(string s, string what) => System.Text.RegularExpressions.Regex.Matches(s, System.Text.RegularExpressions.Regex.Escape(what)).Count;
    static string ReplaceFirst(string s, string a, string b) { int i = s.IndexOf(a, StringComparison.Ordinal); return i < 0 ? s : s[..i] + b + s[(i + a.Length)..]; }
    static string Short(string s) => s.Length > 600 ? s[..600] + "..." : s;
    static PageDocument Parse(string yaml) => ManagedSql.TryParse(yaml, out PageDocument? d, out _) ? d! : new PageDocument();
    static int AtX(string yaml, string type)
    {
        var doc = Parse(yaml);
        var c = doc.Controls?.FirstOrDefault(x => x.TypeAndValue().Type == type);
        return c?.At is [int x, _] ? x : -1;
    }

    // ------------------------------------------------------------------ E2 round trip: keys sync leaves out at their default

    static void RoundTrip()
    {
        string root = Path.Combine(Path.GetTempPath(), "ar-e2rt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            ResyncKind Classify(string path, string agent, string readBack, string? baseline = null)
            {
                string full = SyncPaths.Absolute(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, agent);
                return SaveResync.ClassifyFile(root, path, baseline == null ? null : System.Text.Encoding.UTF8.GetBytes(baseline), System.Text.Encoding.UTF8.GetBytes(readBack)).Kind;
            }
            string page = PageSyncHandler.PathFor("ZZ_RT_PG");
            const string ReadBack = "page: ZZ_RT_PG\ntype: standard\ncontrols:\n- push_button: ZZ_RT_WRK.GO_BTN\n  at: [8, 8]\n  size: [93, 22]\n  label: Go\n  action: peoplecode\n";
            const string Agent = "page: ZZ_RT_PG\ncontrols:\n- push_button: ZZ_RT_WRK.GO_BTN\n  label: Go\n  style: button\n";
            Check(Classify(page, Agent, ReadBack) == ResyncKind.AgentVersionSaved,
                "E2 round trip: a new button with style: button, read back without style (sync leaves the default out): the agent's version saved");
            Check(Classify(page, Agent.Replace("style: button", "style: hyperlink"), ReadBack) == ResyncKind.SavedDifferently,
                "E2 round trip: style: hyperlink missing from the read-back is still saved differently");
            Check(Classify(page, Agent.Replace("  style: button\n", "  style: button\n  display_only: false\n"), ReadBack) == ResyncKind.AgentVersionSaved,
                "E2 round trip: display_only: false (sync writes it only when true) is a default too");
            Check(Classify(page, Agent.Replace("  style: button\n", "  style: button\n  display_only: true\n"), ReadBack) == ResyncKind.SavedDifferently,
                "E2 round trip: display_only: true missing from the read-back is a difference");
            string record = RecordSyncHandler.PathFor("ZZ_RT_WRK");
            Check(Classify(record, "record: ZZ_RT_WRK\ntype: derived\nfields:\n- name: GO_BTN\n  required: false\n  use_edit: 0\n",
                    "record: ZZ_RT_WRK\ntype: derived\nfields:\n- name: GO_BTN\n") == ResyncKind.AgentVersionSaved,
                "E2 round trip: record field required: false / use_edit: 0 left out by sync: saved");
            Check(Classify("trees/ZZ_RT_TREE.yaml", "tree: ZZ_RT_TREE\nvalid: false\n", "tree: ZZ_RT_TREE\n") == ResyncKind.SavedDifferently,
                "E2 round trip: a key the table doesn't name for that file (a tree's valid: false, which sync omits when true) is still a difference");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    // ------------------------------------------------------------------ E2

    static Dictionary<string, string> Btn(string page, int num, int type, int l, int t, int r, int b, string rec, string fld, string label, int style) =>
        R("PNLNAME", page, "FIELDNUM", num.ToString(), "PNLFLDID", (num + 100).ToString(), "FIELDTYPE", type.ToString(), "OCCURSLEVEL", "0",
          "FIELDLEFT", l.ToString(), "FIELDTOP", t.ToString(), "FIELDRIGHT", r.ToString(), "FIELDBOTTOM", b.ToString(),
          "RECNAME", rec, "FIELDNAME", fld, "LBLTEXT", label, "FIELDUSE", "0", "ASSOCFIELDNUM", "0", "PNLFIELDNAME", "", "SUBPNLNAME", "",
          "SCROLLACTION", "0", "TOOLACTION", "0", "GRDLBLMSGSET", "0", "GRDLBLMSGNUM", "0", "ONVALUE", "", "OFFVALUE", "", "CONTNAME", "",
          "PBDISPLAYTYPE", style.ToString());

    static void Style()
    {
        const string Page = "ZZ_BT_PG";
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPNLDEFN"] = new() { R("PNLNAME", Page, "PNLTYPE", "0", "PANELRIGHT", "400", "PANELBOTTOM", "200", "DESCR", "Buttons") },
            ["PSPNLFIELD"] = new()
            {
                Btn(Page, 1, 12, 8, 8, 101, 30, "ZZ_DEMO_WRK", "SAVE_PB", "Button", 0),
                Btn(Page, 2, 12, 8, 40, 101, 62, "ZZ_DEMO_WRK", "LINK_PB", "Link", 1),
                Btn(Page, 3, 12, 8, 72, 101, 94, "ZZ_DEMO_WRK", "WIDGET_PB", "Widget", 4),
            },
            ["PSRECDEFN"] = new() { R("RECNAME", "ZZ_DEMO_WRK", "RECTYPE", "2") },
            ["PSRECFIELD"] = new()
            {
                R("RECNAME", "ZZ_DEMO_WRK", "FIELDNAME", "SAVE_PB", "USEEDIT", "0"), R("RECNAME", "ZZ_DEMO_WRK", "FIELDNAME", "LINK_PB", "USEEDIT", "0"),
                R("RECNAME", "ZZ_DEMO_WRK", "FIELDNAME", "WIDGET_PB", "USEEDIT", "0"), R("RECNAME", "ZZ_DEMO_WRK", "FIELDNAME", "DESCR", "USEEDIT", "0"),
            },
            ["PSRECFIELDDB"] = new(),
            ["PSDBFIELD"] = new() { R("FIELDNAME", "SAVE_PB", "LENGTH", "1"), R("FIELDNAME", "LINK_PB", "LENGTH", "1"), R("FIELDNAME", "WIDGET_PB", "LENGTH", "1"), R("FIELDNAME", "DESCR", "LENGTH", "30") },
            ["PSDBFLDLABL"] = new(),
            ["PSPNLGROUP"] = new(), ["PSPNLGRPDEFN"] = new(), ["PSPCMPROG"] = new(), ["PSCONTDEFN"] = new(), ["PSSTYLSHEETDEFN"] = new(),
        };
        var db = FakeDb.Create(tables);

        // ---- sync: style only when it isn't a button
        string synced = "";
        try { synced = new PageSyncHandler().Export(Page, db).First(f => f.RelativePath.Replace('\\', '/').EndsWith("page.yaml")).Content.Replace("\r\n", "\n"); }
        catch (Exception ex) { Console.WriteLine("export threw: " + ex); }
        Console.WriteLine(synced);
        var doc = Parse(synced);
        var buttons = doc.Controls?.Where(c => c.PushButton != null).ToList() ?? new();
        Check(buttons.Count == 3 && buttons[0].Style == null && buttons[1].Style == "hyperlink" && buttons[2].Style == "code_4",
            "E2 sync: PBDISPLAYTYPE 0 writes no style (button is the default), 1 style: hyperlink, 4 style: code_4: " + string.Join(",", buttons.Select(b => b.Style ?? "-")));
        var schemas = typeof(AppRefiner.ProjectSync.SyncYaml).Assembly.GetType("AppRefiner.ProjectSync.SyncSchemas")!;
        string schema = (string)schemas.GetMethod("SchemaFor")!.Invoke(null, new object[] { PageSyncHandler.PathFor(Page) })!;
        IReadOnlyList<string> SchemaCheck(string y) => (IReadOnlyList<string>)schemas.GetMethod("Check")!.Invoke(null, new object[] { y, schema })!;
        Check(SchemaCheck(synced).Count == 0, "E2 schema: the synced page with style passes: " + string.Join("; ", SchemaCheck(synced)));
        Check(SchemaCheck(synced.Replace("style: hyperlink", "style: fancy")).Count > 0, "E2 schema: style: fancy is refused");
        Check(SchemaCheck(synced.Replace("style: hyperlink", "style: button")).Count == 0, "E2 schema: style: button is fine");
        string schemaText = File.ReadAllText(Path.Combine(HarnessPaths.Schemas, "page.schema.json"));
        Check(schemaText.Contains("\"style\": {") && schemaText.Contains("hyperlink (link text)") && schemaText.Contains("unless style: hyperlink"), "E2 schema: style is described");

        // ---- create
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var type = new PageChanges();
        ManagedPlan Plan(string? before, string? after, string page = "ZZ_BT_NEW") =>
            type.Plan(new ManagedContext(PageSyncHandler.PathFor(page), before, after, db, p => files.TryGetValue(p, out var t) ? t : null, _ => false,
                folder => files.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList()));
        void Show(ManagedPlan p, string title)
        {
            Console.WriteLine($"---- {title}: {p.Action} canApply={p.CanApply} nothing={p.NothingToDo}");
            foreach (var x in p.Problems) Console.WriteLine("  problem: " + x);
            foreach (var x in p.Warnings) Console.WriteLine("  warning: " + x);
            foreach (var x in p.Operations) Console.WriteLine("  op: " + x);
        }
        const string ReadStyle = "SELECT PBDISPLAYTYPE FROM PSPNLFIELD WHERE PNLNAME = :1 AND FIELDNUM = :2";
        string create = "page: ZZ_BT_NEW\ncontrols:\n- push_button: ZZ_DEMO_WRK.SAVE_PB\n  label: Say Hello\n- push_button: ZZ_DEMO_WRK.LINK_PB\n  label: Read more\n  style: hyperlink\n- push_button: ZZ_DEMO_WRK.WIDGET_PB\n  label: Plain\n  style: button\n";
        var made = Plan(null, create);
        Show(made, "create buttons");
        string prog = made.Program ?? "";
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "e2-create.pcode"), prog);
        int Pos(string what, int from = 0) => prog.IndexOf(what, from, StringComparison.Ordinal);
        int r1 = Pos("Append_Pft(0)"), r2 = Pos("Append_Pft(1)"), r3 = Pos("Append_Pft(2)");
        string Seg(int a, int b) => a >= 0 && b > a ? prog[a..b] : "";
        Check(made.CanApply && r1 > 0 && r2 > r1 && r3 > r2, "E2 create: three buttons");
        Check(Seg(r1, r2).Contains("SecSet(&row, \"PbDisplayType\", 0);") && !Seg(r1, r2).Contains("\"PbDisplayType\", 1"),
            "E2 create: a push_button without style is a button (PbDisplayType 0, not the hyperlink 1)");
        Check(Seg(r2, r3).Contains("SecSet(&row, \"PbDisplayType\", 1);") && !Seg(r2, r3).Contains("\"PbDisplayType\", 0"),
            "E2 create: style: hyperlink sets PbDisplayType 1 (in place of the default)");
        Check(Seg(r3, Pos("MaxPnlFldID", r3)).Contains("SecSet(&row, \"PbDisplayType\", 0);") && !Seg(r3, Pos("MaxPnlFldID", r3)).Contains("\"PbDisplayType\", 1"),
            "E2 create: style: button sets PbDisplayType 0");
        Check(prog.Contains(ReadStyle) && Pos(ReadStyle) > Pos("SaveNewDefn"), "E2 create: the read-back reads each button's PBDISPLAYTYPE after the save");
        Check(System.Text.RegularExpressions.Regex.Matches(prog, System.Text.RegularExpressions.Regex.Escape(ReadStyle)).Count == 3
              && prog.Contains("\"ZZ_BT_NEW\", 1, &v1);") && prog.Contains("If Value(&v1) <> 0 Then") && prog.Contains("If Value(&v1) <> 1 Then"),
            "E2 create: the read-back compares PBDISPLAYTYPE with 0 / 1 per button");
        Check(made.Operations.Any(o => o.Contains("ZZ_DEMO_WRK.LINK_PB") && o.Contains("hyperlink")) && made.Operations.Any(o => o.Contains("ZZ_DEMO_WRK.SAVE_PB") && !o.Contains("hyperlink")),
            "E2 create: the operation names a hyperlink");
        var widget = Plan(null, "page: ZZ_BT_NEW\ncontrols:\n- push_button: ZZ_DEMO_WRK.SAVE_PB\n  style: action_widget\n");
        Show(widget, "action widget");
        Check(!widget.CanApply && widget.Problems.Any(p => p.Contains("style") && p.Contains("action_widget") && p.Contains("button") && p.Contains("hyperlink")),
            "E2 create: style: action_widget (or any other) is refused, naming button and hyperlink");
        var code = Plan(null, "page: ZZ_BT_NEW\ncontrols:\n- push_button: ZZ_DEMO_WRK.SAVE_PB\n  style: code_4\n");
        Check(!code.CanApply && code.Problems.Any(p => p.Contains("style")), "E2 create: style: code_4 is refused");
        var onEdit = Plan(null, "page: ZZ_BT_NEW\ncontrols:\n- edit_box: ZZ_DEMO_WRK.DESCR\n  style: hyperlink\n");
        Check(!onEdit.CanApply && onEdit.Problems.Any(p => p.Contains("style") && p.Contains("push_button")), "E2 create: style on an edit box is refused");
        var cased = Plan(null, "page: ZZ_BT_NEW\ncontrols:\n- push_button: ZZ_DEMO_WRK.SAVE_PB\n  style: Hyperlink\n");
        Check(!cased.CanApply, "E2 create: style is lower case, like action (the schema says so)");

        // ---- edit
        string path = PageSyncHandler.PathFor(Page);
        var toLink = Plan(synced, synced.Replace("  label: Button\n", "  label: Button\n  style: hyperlink\n"), Page);
        Show(toLink, "button -> hyperlink");
        string ep = toLink.Program ?? "";
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "e2-edit.pcode"), ep);
        Check(toLink.CanApply && toLink.Operations.Any(o => o.Contains("row 1") && o.Contains("style hyperlink")), "E2 edit: style: hyperlink on a button is a change of row 1");
        int g1 = ep.IndexOf("&row = &d.Get_Pft(1);", StringComparison.Ordinal);
        Check(g1 > 0 && ep.IndexOf("SecSet(&row, \"PbDisplayType\", 1);", g1, StringComparison.Ordinal) > g1, "E2 edit: sets PbDisplayType 1 on row 1");
        Check(ep.Contains(ReadStyle) && ep.IndexOf(ReadStyle, StringComparison.Ordinal) > ep.IndexOf("UpdateDefn", StringComparison.Ordinal) && ep.Contains("If Value(&v1) <> 1 Then"),
            "E2 edit: the read-back checks PBDISPLAYTYPE 1 after the save");
        var keep = Plan(synced, synced.Replace("  style: hyperlink\n", ""), Page);
        Show(keep, "hyperlink, style left out");
        Check(keep.NothingToDo || keep.Operations.Count == 0, "E2 review fix: style left out of an existing hyperlink keeps it (no change)");
        var keepCode = Plan(synced, synced.Replace("  style: code_4\n", ""), Page);
        Check(keepCode.NothingToDo || keepCode.Operations.Count == 0, "E2 review fix: style left out of an existing code_4 button keeps it");
        var toButton = Plan(synced, synced.Replace("style: hyperlink", "style: button"), Page);
        Show(toButton, "hyperlink -> button");
        Check(toButton.CanApply && toButton.Operations.Any(o => o.Contains("row 2") && o.Contains("style button"))
              && (toButton.Program ?? "").Contains("SecSet(&row, \"PbDisplayType\", 0);"), "E2 edit: style: button on a hyperlink makes it a button (PbDisplayType 0)");
        // A baseline synced before style: was written (no style anywhere) over a stored hyperlink.
        string oldBaseline = synced.Replace("  style: hyperlink\n", "").Replace("  style: code_4\n", "");
        var oldSame = Plan(oldBaseline, oldBaseline, Page);
        Check(oldSame.NothingToDo || oldSame.Operations.Count == 0, "E2 review fix: old baseline and agent file without style on a stored hyperlink: no change");
        var oldExplicit = Plan(oldBaseline, oldBaseline.Replace("  label: Link\n", "  label: Link\n  style: hyperlink\n"), Page);
        Show(oldExplicit, "old baseline, explicit hyperlink on a stored hyperlink");
        Check(oldExplicit.NothingToDo || oldExplicit.Operations.Count == 0, "E2 review fix: an explicit style equal to the stored PBDISPLAYTYPE changes nothing");
        var oldToButton = Plan(oldBaseline, oldBaseline.Replace("  label: Link\n", "  label: Link\n  style: button\n"), Page);
        Check(oldToButton.CanApply && oldToButton.Operations.Any(o => o.Contains("row 2") && o.Contains("style button")), "E2 review fix: style: button on a stored hyperlink (old baseline) is a change");
        var oldButtonSame = Plan(oldBaseline, oldBaseline.Replace("  label: Button\n", "  label: Button\n  style: button\n"), Page);
        Check(oldButtonSame.NothingToDo || oldButtonSame.Operations.Count == 0, "E2 review fix: style: button on a stored button changes nothing");

        // The stale check: a baseline older than the sync format (only style: added) isn't called a database change.
        Check(ManagedApplier.OnlySyncFormatAdditions(oldBaseline, synced), "E2 review fix: only style: added since the baseline is a sync format difference");
        Check(!ManagedApplier.OnlySyncFormatAdditions(oldBaseline, synced.Replace("label: Link", "label: Linked")), "E2 review fix: a changed value isn't");
        Check(!ManagedApplier.OnlySyncFormatAdditions(oldBaseline, synced.Replace("  label: Link\n", "  label: Link\n  display_only: true\n")), "E2 review fix: another added key isn't");
        Check(!ManagedApplier.OnlySyncFormatAdditions(synced, synced), "E2 review fix: identical texts aren't a format difference (not stale at all)");
        string staleText = ManagedApplier.StaleText("Page ZZ_BT_PG", oldBaseline, synced);
        Check(staleText.Contains("sync") && staleText.Contains("style") && staleText.Contains("get_definition") && !staleText.Contains("was changed in the database since"),
            "E2 review fix: the stale message for a format-only difference says so: " + staleText);
        Check(ManagedApplier.StaleText("Page ZZ_BT_PG", oldBaseline, synced.Replace("label: Link", "label: Linked")).Contains("was changed in the database since"),
            "E2 review fix: a real difference keeps the database message");
        var same = Plan(synced, synced, Page);
        Check(same.NothingToDo || same.Operations.Count == 0, "E2 edit: unchanged styles (code_4 included) change nothing");
        var other = Plan(synced, synced.Replace("style: code_4", "style: code_5"), Page);
        Check(!other.CanApply && other.Problems.Any(p => p.Contains("style")), "E2 edit: style: code_5 is refused");
        var widgetToButton = Plan(synced, synced.Replace("style: code_4", "style: button"), Page);
        Check(widgetToButton.CanApply && (widgetToButton.Program ?? "").Contains("SecSet(&row, \"PbDisplayType\", 0);"), "E2 edit: a code_4 button can be made a plain button");

        // ---- preview: a hyperlink is drawn as link text, not a button face
        static (int Face, int Blue) Pixels(string yaml)
        {
            var d = Parse(yaml);
            var png = PageLayoutHelper.RenderPng(d, Array.Empty<string>());
            using var bmp = new Bitmap(new MemoryStream(png));
            int face = 0, blue = 0;
            for (int x = 8; x < 101 && x < bmp.Width; x++)
                for (int y = 8; y < 30 && y < bmp.Height; y++)
                {
                    var c = bmp.GetPixel(x, y);
                    if (c.R == 0xE1 && c.G == 0xE1 && c.B == 0xE1) face++;
                    if (c.B > 120 && c.B > c.R + 60) blue++;
                }
            return (face, blue);
        }
        var asButton = Pixels("page: ZZ_P\ncontrols:\n- push_button: ZZ_DEMO_WRK.SAVE_PB\n  label: Say Hello\n  at: [8, 8]\n  size: [93, 22]\n");
        var asLink = Pixels("page: ZZ_P\ncontrols:\n- push_button: ZZ_DEMO_WRK.SAVE_PB\n  label: Say Hello\n  style: hyperlink\n  at: [8, 8]\n  size: [93, 22]\n");
        Check(asButton.Face > 500 && asButton.Blue == 0, $"E2 preview: a button has a button face ({asButton})");
        Check(asLink.Face == 0 && asLink.Blue > 10, $"E2 preview: a hyperlink is blue link text with no face ({asLink})");
    }
}
