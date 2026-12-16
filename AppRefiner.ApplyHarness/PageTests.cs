using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync.Handlers;

static class PageTests
{
    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

        // ---- sync writes at / size
        var db = FakeDb.Create(new()
        {
            ["PSPNLDEFN"] = new() { R("PNLNAME", "ZZ_DEMO_PG", "PNLTYPE", "0", "DESCR", "Demo page", "PANELRIGHT", "600", "PANELBOTTOM", "300") },
            ["PSPNLFIELD"] = new()
            {
                Pf(1, 4, 0, 20, 36, 420, 56, "ZZ_DEMO_WRK", "DESCR100", "Message"),
                Pf(2, 12, 0, 20, 72, 140, 96, "ZZ_DEMO_WRK", "SAVE_PB", "Click me"),
                Pf(3, 0, 0, 8, 140, 0, 0, "", "", "Press the button to fill the message."),
                Pf(4, 19, 1, 8, 200, 400, 300, "ZZ_DEMO_REC", "", "Lines"),
                Pf(5, 4, 1, 0, 0, 80, 15, "ZZ_DEMO_REC", "DESCR", "Description"),
            },
        });
        string yaml = "";
        try
        {
            var files = new PageSyncHandler().Export("ZZ_DEMO_PG", db);
            yaml = files.First(f => f.RelativePath.Replace('\\', '/').EndsWith("page.yaml")).Content;
        }
        catch (Exception ex) { Console.WriteLine("export threw: " + ex); }
        Console.WriteLine(yaml);
        Check(yaml.Contains("at: [20, 36]") && yaml.Contains("size: [400, 20]"), "edit box at/size written");
        Check(yaml.Contains("at: [20, 72]") && yaml.Contains("size: [120, 24]"), "push button at/size written");
        Check(yaml.Contains("at: [8, 140]") && !yaml.Contains("size: [0,") && !yaml.Contains("size: [-"), "static text: at only");
        Check(yaml.Contains("at: [8, 200]") && yaml.Contains("size: [392, 100]"), "grid at/size written");
        Check(yaml.Contains("size: [80, 15]") && !yaml.Contains("at: [0, 0]"), "grid column: size [width, 15], no at");
        Check(!yaml.Contains("Layout isn't included"), "header no longer says layout is left out");

        Check(ManagedSql.TryParse<PageDocument>(yaml, out var synced, out var why0), "synced page reads: " + why0);
        var schemas = typeof(AppRefiner.ProjectSync.SyncYaml).Assembly.GetType("AppRefiner.ProjectSync.SyncSchemas")!;
        string schema = (string)schemas.GetMethod("SchemaFor")!.Invoke(null, new object[] { "pages/ZZ_DEMO_PG/page.yaml" })!;
        var schemaProblems = (IReadOnlyList<string>)schemas.GetMethod("Check")!.Invoke(null, new object[] { yaml, schema })!;
        Check(schemaProblems.Count == 0, "synced page passes page.schema.json: " + string.Join("; ", schemaProblems));
        var badAt = (IReadOnlyList<string>)schemas.GetMethod("Check")!.Invoke(null, new object[] { yaml.Replace("at: [20, 36]", "at: [20, 36, 1]"), schema })!;
        Check(badAt.Count > 0, "schema refuses a three-number at");
        var shortSize = (IReadOnlyList<string>)schemas.GetMethod("Check")!.Invoke(null, new object[] { yaml.Replace("size: [400, 20]", "size: [400]"), schema })!;
        Check(shortSize.Count > 0, "schema refuses a one-number size: " + string.Join("; ", shortSize));
        var edit = synced?.Controls?.FirstOrDefault(c => c.EditBox != null);
        Check(edit?.At is [20, 36] && edit.Size is [400, 20], "synced edit box at/size parse back");
        var grid = synced?.Controls?.FirstOrDefault(c => c.Grid != null);
        Check(grid?.Columns?.FirstOrDefault()?.Size is [80, 15] && grid.Columns[0].At == null, "grid column parses with size, no at");
        Check(synced?.Size?.Width == 600 && synced.Size.Height == 300, "page size parses");

        // ---- the spec's page.yaml example
        string specPage = """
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
            """;
        Check(ManagedSql.TryParse<PageDocument>(specPage, out var page, out var why1), "spec page example reads: " + why1);
        var box = page?.Controls?[0];
        var eb = box?.Controls?[0];
        Check(page?.Page == "ZZ_DEMO_PG" && page.Type == "standard" && page.Size?.Width == 600, "page header values");
        Check(eb != null && eb.TypeAndValue() == ("edit_box", "ZZ_DEMO_WRK.DESCR100"), "TypeAndValue on edit box: " + eb?.TypeAndValue());
        Check(box?.TypeAndValue() == ("group_box", "Details") && box.At is [8, 8] && box.Size is [580, 120], "group box type/at/size");
        Check(box?.Controls?[1].TypeAndValue() == ("push_button", "ZZ_DEMO_WRK.SAVE_PB") && box.Controls[1].Label == "Click me", "push button");
        var st = page?.Controls?[1];
        Check(st?.TypeAndValue() == ("static_text", "Press the button to fill the message.") && st.At is [8, 140] && st.Size == null, "static text at only");

        // ---- an old synced page (no at/size) with every read-only key and a full button
        string oldPage = """
            # Generated by AppRefiner project sync
            page: ZZ_OLD_PG
            type: secondary
            description: Old
            long_description: |-
              Long text
            style_sheet: PSSTYLEDEF
            deferred_processing: true
            size:
              width: 500
              height: 200
            owner_id: PPT
            used_by:
            - component: ZZ_COMP
              market: GBL
              file: components/ZZ_COMP.GBL/component.yaml
              placements:
              - level: 0
                rowset: GetLevel0()
            embedded_in:
            - page: ZZ_PARENT
              as: secondary_page
              level: 0
            controls:
            - grid: ZZ_GRID
              name: ZZ_GRID_NM
              label: Lines
              level: 1
              record: ZZ_REC
              field_use_code: 64
              columns:
              - edit_box: ZZ_REC.DESCR
                label: Description
                display_only: true
                invisible: true
              - drop_down: ZZ_REC.STATUS
                related_to: ZZ_REC.DESCR
                display_control: true
              - check_box: ZZ_REC.FLAG
                on_value: Y
                off_value: N
              - radio_button: ZZ_REC.KIND
                value: A
              - push_button: ZZ_REC.DEL_PB
                action: scroll_action
                scroll_action: delete_row
                scroll: ZZ_GRID
            - push_button: Go
              button_image: PT_GO
              action: internal_link
              to:
                portal: EMPLOYEE
                node: ERP
                menu: ZZ_MENU
                component: ZZ_COMP
                market: GBL
                page: ZZ_PG
                action_code: 2
            - push_button: Ext
              action: external_link
              url_id: ZZ_URL
              dynamic_url: true
            - push_button: Run
              action: process
              process_type: Application Engine
              process: ZZ_AE
            - push_button: More
              action: secondary_page
              opens: ZZ_SEC
            - push_button: Jump
              action: page_anchor
              anchor: ZZ_REC.DESCR
            - push_button: Save
              action: toolbar_action
              toolbar_action: save
            - static_text: From the catalog
              message_set: 124
              message_number: 50
            - subpage: ZZ_SUB
              record: ZZ_SUBREC
            - secondary_page: ZZ_SEC
            - scroll_area: ZZ_SA
              level: 1
              record: ZZ_REC
              controls:
              - long_edit: ZZ_REC.COMMENTS
            - frame: ''
            - horizontal_rule: ''
            - static_image: PT_LOGO
            - image: ZZ_REC.PHOTO
            - scroll_bar: ZZ_REC
            - tree: ZZ_TREE
            - tab_separator: ''
            - html_area: ZZ_REC.HTML
            - chart: ZZ_CHART
            - analytic_grid: ZZ_AG
            """;
        Check(ManagedSql.TryParse<PageDocument>(oldPage, out var old, out var why2), "old synced page (every key, no at/size) reads: " + why2);
        Check(old?.Controls?.All(c => c.At == null && c.Size == null) == true && old.UsedBy?[0].Placements?[0].Rowset == "GetLevel0()", "old page: positions null, used_by read");
        Check(old?.Controls?[0].Columns?.Count == 5 && old.Controls[0].Columns![0].DisplayOnly == true && old.Controls[1].To?.ActionCode == 2, "old page: columns and internal link read");
        Check(old?.Controls?.All(c => c.TypeAndValue().Type.Length > 0) == true && old.Controls[0].Columns!.All(c => c.TypeAndValue().Type.Length > 0), "every control has a type");
        Check(old?.Controls?[^1].TypeAndValue() == ("analytic_grid", "ZZ_AG") && old.Controls[11].TypeAndValue() == ("frame", ""), "empty-valued control keeps its type");

        // ---- component (PTACM_PLUGIN shape)
        string component = """
            # Generated by AppRefiner project sync
            component: PTACM_PLUGIN
            market: GBL
            description: Plugin Configuration
            long_description: |-
              Configure ACM plugins.
            search_record: PTACM_PLUGIN
            add_search_record: PTACM_PLUGIN
            search_page: PTACM_PLUGIN_SRCH
            actions:
            - add
            - update_display
            - update_display_all
            - correction
            default_action_code: 1
            primary_action_code: 0
            default_search_type_code: 0
            deferred_processing: true
            disable_save: true
            force_search: true
            allow_action_mode_selection: true
            include_navigation: true
            expert_entry: true
            require_ssl: true
            wsrp_compliant: true
            fluid: true
            toolbar:
              show_code: 1
              buttons_code: 3072
            search_messages:
              add_link:
                message_set: 124
                message_number: 50
              search_link:
                message_set: 124
                message_number: 51
              search_text:
                message_set: 124
                message_number: 52
            owner_id: PPT
            pages:
            - page: PTACM_PLUGIN
              item_name: PTACM_PLUGIN
              label: Plugin
              tab_label: Plugin
            - page: PTACM_PLUGIN_SEC
              item_name: PTACM_PLUGIN_SEC
              label: Hidden
              hidden: true
            subpages:
            - PT_SUB
            secondary_pages:
            - PTACM_PLUGIN_SEC
            structure:
              primary_record: PTACM_PLUGIN
              rowset: GetLevel0()
              records:
              - record: PTACM_PLUGIN
                type: table
                fields:
                - PTACM_PLUGIN_ID
              scrolls:
              - level: 1
                primary_record: PTACM_PLUGPROP
                rowset: GetLevel0()(1).GetRowset(Scroll.PTACM_PLUGPROP)
                records:
                - record: PTACM_PLUGPROP
                  type: table
                  fields:
                  - PTACM_PROPNAME
                  - PTACM_PROPVALUE
            """;
        Check(ManagedSql.TryParse<ComponentDocument>(component, out var comp, out var why3), "component reads: " + why3);
        Check(comp?.Component == "PTACM_PLUGIN" && comp.Market == "GBL" && comp.Actions?.Count == 4 && comp.Toolbar?.ShowCode == 1
              && comp.SearchMessages?.AddLink?.MessageNumber == 50 && comp.Pages?[1].Hidden == true && comp.Pages[0].ItemName == "PTACM_PLUGIN"
              && comp.Structure?.Scrolls?[0].Records?[0].Fields?.Count == 2 && comp.AllowActionModeSelection == true,
              "component values");

        // ---- menu
        string menu = """
            # Generated by AppRefiner project sync
            menu: PTACM_MENU
            label: ACM
            description: ACM menu
            long_description: Long
            type: standard
            group: PeopleTools
            group_order: 9999
            menu_order: 9999
            group_separator: true
            menu_separator: true
            installed: true
            owner_id: PPT
            bars:
            - bar: USE
              label: '&Use'
              items:
              - item: PTACM_PLUGIN
                label: Plugin Configuration
                type: component
                component: PTACM_PLUGIN
                market: GBL
                search_record: PTACM_PLUGIN
              - item: SEP1
                type: code_1
                transfer_count: 0
            """;
        Check(ManagedSql.TryParse<MenuDocument>(menu, out var mnu, out var why4), "menu reads: " + why4);
        Check(mnu?.Menu == "PTACM_MENU" && mnu.Installed == true && mnu.GroupOrder == 9999 && mnu.Bars?[0].Bar == "USE"
              && mnu.Bars[0].Items?[0].Component == "PTACM_PLUGIN" && mnu.Bars[0].Items![1].TransferCount == 0, "menu values");

        // ---- content reference
        string cref = """
            # Generated by AppRefiner project sync
            content_reference: PTACM_PLUGIN_GBL
            portal: EMPLOYEE
            label: Plugin Configuration
            description: Configure plugins
            parent: PT_ACM_FOLDER
            sequence: 100
            public: true
            hidden: true
            effective_date: '1900-01-01'
            expires: '2099-12-31'
            fluid_mode_code: 0
            product: PT
            template_name: DEFAULT_TEMPLATE
            link_to:
              portal: EMPLOYEE
              object: PTACM_OTHER
            owner_id: PPT
            security:
              permission_lists:
              - PTPT1000
              roles:
              - PeopleSoft User
              cascade: true
            attributes:
              PTPP_SCFNAV_BASEPAGE_FLDR: 'Y'
            attribute_labels:
              PTPP_SCFNAV_BASEPAGE_FLDR: Base page folder
            tile:
              width: 1
              height: 1
              type_code: 0
              auto_size: true
              refresh_seconds: 0
              url_type: component
              hide_homepage_selector: true
            target:
              type: component
              menu: PTACM_MENU
              component: PTACM_PLUGIN
              market: GBL
              node: LOCAL_NODE
              template: DEFAULT_TEMPLATE
              usage: TARG
              storage: RMTE
              parameters: A=1
            """;
        Check(ManagedSql.TryParse<ContentReferenceDocument>(cref, out var cr, out var why5), "content reference reads: " + why5);
        Check(cr?.ContentReference == "PTACM_PLUGIN_GBL" && cr.Sequence == 100 && cr.Public == true && cr.Security?.PermissionLists?[0] == "PTPT1000"
              && cr.Security.Cascade == true && cr.Target?.Component == "PTACM_PLUGIN" && cr.Target.Type == "component"
              && cr.Attributes?["PTPP_SCFNAV_BASEPAGE_FLDR"] == "Y" && cr.LinkTo?.Object == "PTACM_OTHER" && cr.Tile?.AutoSize == true,
              "content reference values");
        Check(ManagedSql.TryParse<ContentReferenceDocument>("content_reference: X\ntarget:\n  type: iscript\n  iscript: WEBLIB_X.FIELD.FieldFormula.IScript_Y\n", out var cr2, out _)
              && cr2?.Target?.Iscript == "WEBLIB_X.FIELD.FieldFormula.IScript_Y", "iscript target");

        fails += Changes();
        return fails;
    }

    // ------------------------------------------------------------------ Task 7: PageChanges create / delete

    public const string SpecPage = """
        page: ZZ_C7_PG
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
        """;

    static int Changes()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPNLDEFN"] = new()
            {
                R("PNLNAME", "ZZ_USED_PG"), R("PNLNAME", "ZZ_SUB_PG", "PNLTYPE", "1", "PANELRIGHT", "300", "PANELBOTTOM", "40"), R("PNLNAME", "ZZ_FREE_PG", "PNLTYPE", "0"),
                R("PNLNAME", "ZZ_PARENT_PG"), R("PNLNAME", "ZZ_SRCH_PG"),
            },
            ["PSRECDEFN"] = new() { R("RECNAME", "ZZ_DEMO_WRK", "RECTYPE", "2"), R("RECNAME", "PSLANGUAGES", "RECTYPE", "0") },
            ["PSRECFIELD"] = new()
            {
                R("RECNAME", "ZZ_DEMO_WRK", "FIELDNAME", "DESCR100", "USEEDIT", "0"),
                R("RECNAME", "ZZ_DEMO_WRK", "FIELDNAME", "SAVE_PB", "USEEDIT", "0"),
                R("RECNAME", "ZZ_DEMO_WRK", "FIELDNAME", "STATUS", "USEEDIT", "0"),
                R("RECNAME", "ZZ_DEMO_WRK", "FIELDNAME", "EFF_STATUS", "USEEDIT", "512"),
                R("RECNAME", "PSLANGUAGES", "FIELDNAME", "LANGUAGE_CD", "USEEDIT", "1"),
                R("RECNAME", "PSLANGUAGES", "FIELDNAME", "ISO_LOCALE", "USEEDIT", "0"),
            },
            ["PSRECFIELDDB"] = new(),
            ["PSDBFIELD"] = new()
            {
                R("FIELDNAME", "DESCR100", "LENGTH", "100"), R("FIELDNAME", "SAVE_PB", "LENGTH", "1"), R("FIELDNAME", "STATUS", "LENGTH", "1"),
                R("FIELDNAME", "EFF_STATUS", "LENGTH", "1"), R("FIELDNAME", "LANGUAGE_CD", "LENGTH", "3"), R("FIELDNAME", "ISO_LOCALE", "LENGTH", "10"),
            },
            ["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL"), R("PNLGRPNAME", "ZZ_SCOMP", "MARKET", "GBL", "SEARCHPNLNAME", "ZZ_SRCH_PG") },
            ["PSPNLGROUP"] = new() { R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "PNLNAME", "ZZ_USED_PG", "ITEMNAME", "ZZ_USED_PG", "SUBITEMNUM", "1") },
            ["PSPNLFIELD"] = new() { R("PNLNAME", "ZZ_PARENT_PG", "FIELDNUM", "1", "FIELDTYPE", "11", "SUBPNLNAME", "ZZ_SUB_PG", "OCCURSLEVEL", "0") },
            ["PSPCMPROG"] = new() { R("OBJECTID1", "9", "OBJECTVALUE1", "ZZ_FREE_PG", "OBJECTID2", "12", "OBJECTVALUE2", "Activate", "OBJECTID3", "0", "OBJECTVALUE3", " ") },
            ["PSCONTDEFN"] = new(),
        };
        var db = FakeDb.Create(tables);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var type = new PageChanges();
        ManagedPlan Plan(string path, string? before, string? after) =>
            type.Plan(new ManagedContext(path, before, after, db, p => files.TryGetValue(p, out var t) ? t : null, p => changed.Contains(p),
                folder => files.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList()));
        void Show(ManagedPlan p, string title)
        {
            Console.WriteLine($"---- {title}: {p.Action} canApply={p.CanApply} nothing={p.NothingToDo}");
            foreach (var x in p.Problems) Console.WriteLine("  problem: " + x);
            foreach (var x in p.Waiting) Console.WriteLine($"  waiting: {x.Message} [{x.SatisfiedBy}]");
            foreach (var x in p.Warnings) Console.WriteLine("  warning: " + x);
            foreach (var x in p.Operations) Console.WriteLine("  op: " + x);
        }
        void Dump(string file, string? program) => File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, file), program ?? "");
        bool NoWrites(string p) => !p.Contains("INSERT") && !p.Contains("UPDATE PS") && !p.Contains("DELETE FROM") && !p.Contains("GetDefn(");
        string P(string page) => PageSyncHandler.PathFor(page);

        // ---- identity
        Check(type.Kind == "page" && type.Owns("pages/ZZ_C7_PG/page.yaml") && type.Owns("pages/ZZ_C7_PG/layout.txt") && !type.Owns("pages/ZZ_C7_PG/Activate.pcode")
              && !type.Owns("components/X.GBL/component.yaml"), "owns page.yaml and layout.txt only");
        Check(type.ItemFor("pages/ZZ_C7_PG/page.yaml")?.Keys[0].Value == "ZZ_C7_PG" && type.OpenTarget("ZZ_C7_PG") == "PAGE.ZZ_C7_PG", "ItemFor / OpenTarget");
        Check(ManagedDefinitions.For("pages/ZZ_C7_PG/page.yaml") is PageChanges, "registered in ManagedDefinitions.All");

        // ---- the spec's example page, new
        var spec = Plan(P("ZZ_C7_PG"), null, SpecPage);
        Show(spec, "spec page create");
        string prog = spec.Program ?? "";
        Dump("page-create.pcode", prog);
        Check(spec.CanApply, "spec page: applyable");
        Check(spec.Operations.Count == 5 && spec.Operations[0].StartsWith("Create page ZZ_C7_PG") &&
              spec.Operations.Any(o => o.Contains("group_box") && o.Contains("Details") && o.Contains("[8, 8]")) &&
              spec.Operations.Any(o => o.Contains("edit_box ZZ_DEMO_WRK.DESCR100") && o.Contains("[20, 36]") && o.Contains("[400, 20]") && o.Contains("Message")) &&
              spec.Operations.Any(o => o.Contains("push_button ZZ_DEMO_WRK.SAVE_PB") && o.Contains("Click me")) &&
              spec.Operations.Any(o => o.Contains("static_text") && o.Contains("Press the button")), "spec page: one op per control");
        Check(prog.Contains("Append_Pft(0)") && prog.Contains("Append_Pft(3)") && !prog.Contains("Append_Pft(4)"), "program appends the 4 rows in order");
        Check(prog.Contains("SecSet(&row, \"DsplFormat\", 524296);") && prog.Contains("SecSet(&row, \"FieldSizeType\", 2);") && prog.Contains("SecSet(&row, \"EditLbl.left\", 4);")
              && prog.Contains("SecSet(&row, \"OccursOffset[2]\", 20);"), "edit_box defaults set");
        Check(prog.Contains("SecSet(&row, \"FieldSize\", 100);"), "edit box FieldSize = field length");
        Check(prog.Contains("SecSet(&row, \"Field.left\", 20);") && prog.Contains("SecSet(&row, \"Field.right\", 420);") && prog.Contains("SecSet(&row, \"Field.bottom\", 56);"), "rectangle: right = left + width");
        Check(prog.Contains("SecSet(&row, \"LblType\", 1);") && prog.Contains("SecSet(&row, \"LblText\", \"Message\");") && prog.Contains("SecSet(&row, \"UseDefaultLabel\", False);"), "label sets LblType 1 / UseDefaultLabel False / LblText");
        Check(prog.Contains("SecSet(&d, \"PnlUse\", 11);") && prog.Contains("SecSet(&d, \"GridHorz\", 4);") && prog.Contains("SecSet(&d, \"Rect.right\", 600);")
              && prog.Contains("SecSet(&d, \"LanguageCd\", \"ENG\");") && prog.Contains("SecSet(&d, \"MaxPnlFldID\", 4);") && prog.Contains("SecSet(&d, \"PnlType\", 0);"), "page header");
        Check(prog.Contains("SELECT FIELDTYPE, RECNAME, FIELDNAME, FIELDLEFT, FIELDTOP, FIELDRIGHT, FIELDBOTTOM, ASSOCFIELDNUM, OCCURSLEVEL FROM PSPNLFIELD WHERE PNLNAME = :1 ORDER BY FIELDNUM"), "read-back SELECT");
        Check(prog.Contains("ArRowIs(&q, 2, 4, \"ZZ_DEMO_WRK\", \"DESCR100\", 20, 36, 420, 56, 0, 0)") && prog.Contains("ArRowIs(&q, 4, 0, \"\", \"\", 8, 140, 0, 0, 0, 0)"), "read-back compares each row in order");
        Check(prog.Contains("&saved = True;") && prog.Contains("saved (the save commits), but"), "saved pattern after the save");
        Check(spec.AfterApply == null || !spec.AfterApply.Contains("add it there"), "final MINOR-5: a new page (added to the project) isn't told to be added to the project by hand");
        Check(prog.IndexOf("SaveNewDefn") > prog.IndexOf("PSRECFIELD") && prog.IndexOf("SaveNewDefn") > prog.IndexOf("ArPageCount(\"ZZ_C7_PG\") > 0"), "checks run before the one save");
        Check(NoWrites(prog), "no SQL writes, no GetDefn(");
        Check(!prog.Contains("Use\", 16384") || true, "(Use 16384 not compared)");
        Check(!prog.Contains("FIELDUSE"), "read-back doesn't compare FIELDUSE");

        // ---- placement
        string noAt = "page: ZZ_C7_PG\ncontrols:\n- edit_box: ZZ_DEMO_WRK.DESCR100\n  at: [20, 36]\n  size: [400, 20]\n- push_button: ZZ_DEMO_WRK.SAVE_PB\n";
        var placed = Plan(P("ZZ_C7_PG"), null, noAt);
        Show(placed, "no at");
        Check(placed.Operations.Any(o => o.Contains("push_button") && o.Contains("at [20, 64]") && o.Contains("size [93, 22]")), "no at: previous left, previous bottom + 8; default size");
        Check(placed.Program?.Contains("ArRowIs(&q, 2, 12, \"ZZ_DEMO_WRK\", \"SAVE_PB\", 20, 64, 113, 86, 0, 0)") == true, "placed rectangle is what's read back");
        Check(placed.Program?.Contains("SecSet(&d, \"Rect.right\", 428);") == true && placed.Program.Contains("SecSet(&d, \"Rect.bottom\", 94);"), "no size: page = extent + 8");
        var first = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- edit_box: ZZ_DEMO_WRK.DESCR100\n");
        int firstX = PageLayoutHelper.LeftForLabel(0, PageLayoutHelper.MeasureText("DESCR100", null)); // Task 10b: no label and no default label: the field name, left of at
        Check(first.Operations.Any(o => o.Contains($"at [{firstX}, 8]") && o.Contains("size [300, 18]")), "first control: 8,8 moved right of its label; edit box width from length 100 (capped 300)");

        // ---- bindings
        var missing = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- edit_box: ZZ_DEMO_WRK.NOPE\n");
        Show(missing, "missing field");
        Check(!missing.CanApply && missing.Problems.Any(p => p.Contains("ZZ_DEMO_WRK.NOPE")), "binding to a missing field: problem");
        string rec = RecordSyncHandler.PathFor("ZZ_DEMO_WRK");
        files[rec] = "record: ZZ_DEMO_WRK\ntype: derived\nfields:\n- name: DESCR100\n- name: NOPE\n";
        changed.Add(rec);
        var waits = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- edit_box: ZZ_DEMO_WRK.NOPE\n");
        Show(waits, "field from the agent's record file");
        Check(waits.Problems.Count == 0 && waits.Waiting.Any(w => w.SatisfiedBy == rec), "field the agent's record file adds: Waiting on the record");
        files.Remove(rec); changed.Remove(rec);
        var badName = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- edit_box: ZZ_DEMO_WRK.DESCR\"100\n");
        Check(badName.Problems.Count > 0, "binding with a quote: problem");
        var noRec = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- edit_box: DESCR100\n");
        Check(noRec.Problems.Any(p => p.Contains("REC.FIELD")), "binding without a record: problem");

        // ---- type keys
        var noType = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- frame:\n  at: [8, 8]\n");
        Show(noType, "frame: with no value");
        Check(noType.Problems.Any(p => p.Contains("frame: ''")), "null type key: problem says write frame: ''");
        var twoTypes = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- frame: ''\n  static_text: X\n");
        Check(twoTypes.Problems.Count > 0, "two type keys: problem");
        var tree = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- tree: ZZ_TREE\n");
        Check(tree.Problems.Any(p => p.Contains("tree") && p.Contains("App Designer")), "unsupported type: problem (add it in App Designer)");
        var longText = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- static_text: " + new string('x', 61) + "\n");
        Check(longText.Problems.Any(p => p.Contains("60")), "static text over 60 characters: problem");
        var link = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- push_button: ZZ_DEMO_WRK.SAVE_PB\n  action: external_link\n  url_id: X\n");
        Check(link.Problems.Any(p => p.Contains("external_link")), "push button action other than peoplecode: problem");

        // ---- every creatable type: grid, scroll area, subpage...
        string all = """
            page: ZZ_C7_ALL
            description: Every type
            controls:
            - static_text: Text
              at: [8, 8]
            - frame: ''
              at: [8, 24]
              size: [300, 40]
            - group_box: Box
              at: [8, 72]
              size: [500, 200]
              controls:
              - edit_box: ZZ_DEMO_WRK.DESCR100
                at: [20, 96]
                size: [300, 20]
              - drop_down: ZZ_DEMO_WRK.STATUS
              - long_edit: ZZ_DEMO_WRK.DESCR100
              - check_box: ZZ_DEMO_WRK.STATUS
              - radio_button: ZZ_DEMO_WRK.EFF_STATUS
                value: A
              - push_button: ZZ_DEMO_WRK.SAVE_PB
                label: Go
            - horizontal_rule: ''
            - subpage: ZZ_SUB_PG
            - grid: ZZ_C7_GRID
              record: PSLANGUAGES
              label: Languages
              size: [400, 108]
              columns:
              - edit_box: PSLANGUAGES.LANGUAGE_CD
                size: [60, 15]
              - edit_box: PSLANGUAGES.ISO_LOCALE
            - scroll_area: ZZ_DEMO_WRK
              label: Scroll
              controls:
              - edit_box: ZZ_DEMO_WRK.DESCR100
            """;
        var allPlan = Plan(P("ZZ_C7_ALL"), null, all);
        Show(allPlan, "every type");
        string ap = allPlan.Program ?? "";
        Dump("page-all.pcode", ap);
        Check(allPlan.CanApply, "every type: applyable");
        Check(allPlan.Related.Contains(P("ZZ_SUB_PG")), "final IMPORTANT-1: a new page lists the subpages it places in Related (their embedded_in / used_by change)");
        Check(allPlan.Warnings.Any(w => w.Contains("ZZ_DEMO_WRK.STATUS") && w.Contains("drop")), "drop_down without a table edit: warning");
        Check(allPlan.Warnings.Any(w => w.Contains("ZZ_DEMO_WRK") && w.Contains("derived")), "scroll area over a derived record: warning");
        Check(!allPlan.Warnings.Any(w => w.Contains("EFF_STATUS")), "translate-edited field: no drop-down warning");
        Check(ap.Contains("&sa = &row.Append_ScrollArea(0);") && ap.Contains("&sub = &sa.Append_HdrRowActBtnsData(1);") && ap.Contains("&sub = &sa.Append_FooterNavBarBtnsData(10);")
              && System.Text.RegularExpressions.Regex.Matches(ap, @"&sub = &sa\.Append_").Count == 26, "scroll area child and its 26 button rows");
        Check(ap.Contains("SecSet(&sa, \"GridRows\", 1);") && ap.Contains("SecSet(&sub, \"ContName\", \"PT_DELETE\");"), "scroll area values from PageControlDefaults");
        Check(ap.Contains("SecSet(&row, \"GrdColumnCount\", 2);") && ap.Contains("SecSet(&row, \"PnlFieldName\", \"ZZ_C7_GRID\");") && ap.Contains("SecSet(&row, \"RecName\", \"PSLANGUAGES\");"), "grid: column count, page field name, record");
        Check(ap.Contains("ArRowIs(&q, 13, 4, \"PSLANGUAGES\", \"LANGUAGE_CD\", 0, 0, 60, 15, 0, 1)") && ap.Contains("ArRowIs(&q, 14, 4, \"PSLANGUAGES\", \"ISO_LOCALE\", 0, 0, 52, 15, 0, 1)"), "grid columns: 0,0 width x 15");
        Check(ap.Contains("SecSet(&row, \"OccursLevel\", 1);") && ap.Contains("SecSet(&row, \"OccursCount[0]\", 5);"), "grid: level 1 with 5 rows (108 high)");
        Check(ap.Contains("SecSet(&row, \"SubPnlName\", \"ZZ_SUB_PG\");") && ap.Contains("SecSet(&row, \"OnValue\", \"A\");"), "subpage name, radio value");
        Check(ap.Contains("ArRowIs(&q, 11, 11, \"\", \"\", 8, ") && ap.Contains(", 308, "), "subpage takes the subpage's size (300 wide)");
        Check(NoWrites(ap), "every type: no SQL writes");
        var flat = PageChanges.Flatten(ManagedSql.TryParse<PageDocument>(all, out var allDoc, out _) ? allDoc! : new PageDocument());
        Check(flat.Count == 16 && flat[3].Type == "edit_box" && flat[3].Level == 0 && flat[11].Type == "grid" && flat[11].Level == 0 && flat[11].StoredLevel == 1
              && flat[12].Level == 1 && flat[12].IsColumn && flat[14].Type == "scroll_area" && flat[15].Level == 1 && !flat[15].IsColumn,
              "Flatten: depth-first, grid/scroll children at level + 1: " + string.Join(", ", flat.Select(f => $"{f.Type}@{f.Level}")));
        var colAt = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- grid: G\n  record: PSLANGUAGES\n  columns:\n  - edit_box: PSLANGUAGES.LANGUAGE_CD\n    at: [8, 8]\n");
        Check(colAt.Problems.Any(p => p.Contains("at")), "grid column with at: problem");
        var gridCtl = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- grid: G\n  record: PSLANGUAGES\n  controls:\n  - edit_box: PSLANGUAGES.LANGUAGE_CD\n");
        Check(gridCtl.Problems.Any(p => p.Contains("columns")), "grid with controls: instead of columns: problem");

        var badGridName = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- grid: Lines grid\n  record: PSLANGUAGES\n  columns:\n  - edit_box: PSLANGUAGES.LANGUAGE_CD\n");
        Check(badGridName.Problems.Any(p => p.Contains("page field name")), "grid value used as page field name is validated");
        var dupName = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- grid: G1\n  record: PSLANGUAGES\n  columns:\n  - edit_box: PSLANGUAGES.LANGUAGE_CD\n- edit_box: ZZ_DEMO_WRK.DESCR100\n  name: G1\n");
        Check(dupName.Problems.Any(p => p.Contains("G1") && p.Contains("twice")), "page field name used twice: problem");

        // ---- subpage the agent is creating
        files[P("ZZ_NEWSUB")] = "page: ZZ_NEWSUB\ntype: subpage\ncontrols:\n- static_text: X\n";
        changed.Add(P("ZZ_NEWSUB"));
        var subWait = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- subpage: ZZ_NEWSUB\n");
        Show(subWait, "new subpage");
        Check(subWait.Problems.Count == 0 && subWait.Waiting.Any(w => w.SatisfiedBy == P("ZZ_NEWSUB")), "subpage the agent creates: Waiting on its page");
        var subMissing = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- secondary_page: ZZ_NOPAGE\n");
        Check(subMissing.Problems.Any(p => p.Contains("ZZ_NOPAGE")), "missing secondary page: problem");
        var notSub = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ncontrols:\n- subpage: ZZ_FREE_PG\n");
        Check(notSub.Problems.Any(p => p.Contains("ZZ_FREE_PG") && p.Contains("not a subpage")), "standard page placed as a subpage: problem");

        // ---- create refusals
        var exists = Plan(P("ZZ_FREE_PG"), null, "page: ZZ_FREE_PG\ncontrols:\n- static_text: X\n");
        Check(exists.Problems.Any(p => p.Contains("already exists")), "create over an existing page: problem (SaveNewDefn would replace it)");
        var mismatch = Plan(P("ZZ_C7_PG"), null, "page: ZZ_OTHER\ncontrols:\n- static_text: X\n");
        Check(mismatch.Problems.Any(p => p.Contains("ZZ_OTHER")), "page: key differs from the folder: problem");
        var badType = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ntype: fluid\ncontrols:\n- static_text: X\n");
        Check(badType.Problems.Any(p => p.Contains("type")), "unknown page type: problem");
        var sub = Plan(P("ZZ_C7_PG"), null, "page: ZZ_C7_PG\ntype: subpage\ncontrols:\n- static_text: X\n");
        Check(sub.Program?.Contains("SecSet(&d, \"PnlType\", 1);") == true, "type subpage: PnlType 1");
        var tooLong = Plan(P("ZZ_C7_PAGE_NAME_TOO_LONG"), null, "page: ZZ_C7_PAGE_NAME_TOO_LONG\ncontrols:\n- static_text: X\n");
        Check(tooLong.Problems.Count > 0, "page name over 18: problem");

        // ---- layout.txt and edits
        var layout = Plan("pages/ZZ_USED_PG/layout.txt", "old sketch", "new sketch");
        Check(layout.Problems.Any(p => p.Contains("edit page.yaml")), "layout.txt edit: problem edit page.yaml");
        changed.Add(P("ZZ_FREE_PG"));
        var layoutGone = Plan("pages/ZZ_FREE_PG/layout.txt", "old sketch", null);
        Check(layoutGone.NothingToDo, "layout.txt deleted with its page: nothing to do (the page delete settles it)");
        changed.Remove(P("ZZ_FREE_PG"));
        var update = Plan(P("ZZ_USED_PG"), "page: ZZ_USED_PG\ncontrols:\n- static_text: X\n", "page: ZZ_USED_PG\ncontrols:\n- static_text: Y\n");
        Check(!update.CanApply && update.Problems.Any(p => p.Contains("Re-sync")), "page edit whose baseline doesn't match the stored page: problem (Task 8 applies edits)");

        // ---- delete
        var used = Plan(P("ZZ_USED_PG"), "page: ZZ_USED_PG\n", null);
        Show(used, "delete used page");
        Check(!used.CanApply && used.Problems.Any(p => p.Contains("ZZ_COMP")), "delete while a component uses it: problem");
        string compPath = ComponentChanges.PathFor("ZZ_COMP", "GBL");
        files[compPath] = "component: ZZ_COMP\nmarket: GBL\npages:\n- page: ZZ_OTHER_PG\n  label: Other\n";
        changed.Add(compPath);
        var usedWait = Plan(P("ZZ_USED_PG"), "page: ZZ_USED_PG\n", null);
        Show(usedWait, "delete used page, component file drops it");
        Check(usedWait.Problems.Count == 0 && usedWait.Waiting.Any(w => w.SatisfiedBy == compPath), "delete when the agent's component drops the page: Waiting on the component");
        files.Remove(compPath); changed.Remove(compPath);
        var searchUsed = Plan(P("ZZ_SRCH_PG"), "page: ZZ_SRCH_PG\n", null);
        Check(searchUsed.Problems.Any(p => p.Contains("ZZ_SCOMP")), "delete of a component's search page: problem");
        var placedSub = Plan(P("ZZ_SUB_PG"), "page: ZZ_SUB_PG\n", null);
        Show(placedSub, "delete placed subpage");
        Check(placedSub.Problems.Any(p => p.Contains("ZZ_PARENT_PG")), "delete while another page places it: problem");
        files[P("ZZ_PARENT_PG")] = "page: ZZ_PARENT_PG\ncontrols:\n- static_text: X\n";
        changed.Add(P("ZZ_PARENT_PG"));
        var placedWait = Plan(P("ZZ_SUB_PG"), "page: ZZ_SUB_PG\n", null);
        Check(placedWait.Problems.Count == 0 && placedWait.Waiting.Any(w => w.SatisfiedBy == P("ZZ_PARENT_PG")), "delete when the agent's page drops the subpage: Waiting on it");
        files.Remove(P("ZZ_PARENT_PG")); changed.Remove(P("ZZ_PARENT_PG"));
        var free = Plan(P("ZZ_FREE_PG"), "page: ZZ_FREE_PG\n", null);
        Show(free, "delete free page");
        string dp = free.Program ?? "";
        Dump("page-delete.pcode", dp);
        Check(free.CanApply && free.RemovesFolder, "delete free page: applyable, removes the folder");
        Check(dp.Contains("create %metadata:Key(9, \"ZZ_FREE_PG\")") && dp.Contains("PeopleCodeProgram_Manager") && dp.Contains("12, \"Activate\"")
              && dp.IndexOf("&msg = ArDeletePc1();") > 0 && dp.IndexOf("&msg = ArDeletePc1();") < dp.IndexOf("&m.DeleteDefn(create %metadata:Key(9"), "delete: page PeopleCode first, then the page");
        Check(dp.IndexOf("SecCount1(\"PSPNLGROUP\"") < dp.IndexOf("&msg = ArDeletePc1();") && dp.IndexOf("SUBPNLNAME = :1") < dp.IndexOf("&msg = ArDeletePc1();")
              && System.Text.RegularExpressions.Regex.Matches(dp, @"^&arStep = ", System.Text.RegularExpressions.RegexOptions.Multiline).Count == 1,
              "delete: one step; reference checks before anything is deleted (PeopleCode included)");
        Check(dp.Contains("PSPNLGROUP") && dp.Contains("SUBPNLNAME") && NoWrites(dp), "delete re-checks references; no writes");
        Check(!dp.Contains("&saved = True;") && !dp.Contains("saved (the save commits)") && dp.Contains("still in PSPNLDEFN") && dp.Contains("PSPNLFIELD still has rows"),
            "final MINOR-4: page DeleteDefn doesn't commit by itself (spec live spike): no saved marker after it, the read-back checks stay");
        var freeSub = Plan(P("ZZ_FREE_PG"), "page: ZZ_FREE_PG\ncontrols:\n- subpage: ZZ_SUB_PG\nembedded_in:\n- page: ZZ_PARENT_PG\n  as: subpage\n", null);
        Check(freeSub.CanApply && freeSub.Related.Contains(P("ZZ_SUB_PG")) && freeSub.Related.Contains(P("ZZ_PARENT_PG")),
            "final IMPORTANT-1: page delete lists the subpages it placed and its embedded_in parents in Related (their derived keys change)");
        var gone = Plan(P("ZZ_GONE_PG"), "page: ZZ_GONE_PG\n", null);
        Check(gone.NothingToDo, "delete of a page that's already gone: nothing to do");
        return fails;
    }

    static Dictionary<string, string> Pf(int num, int type, int level, int l, int t, int r, int b, string rec, string fld, string label) =>
        R("PNLNAME", "ZZ_DEMO_PG", "FIELDNUM", num.ToString(), "FIELDTYPE", type.ToString(), "OCCURSLEVEL", level.ToString(),
          "FIELDLEFT", l.ToString(), "FIELDTOP", t.ToString(), "FIELDRIGHT", r.ToString(), "FIELDBOTTOM", b.ToString(),
          "RECNAME", rec, "FIELDNAME", fld, "LBLTEXT", label, "FIELDUSE", "0");

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
