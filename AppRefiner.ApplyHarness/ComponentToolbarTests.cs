using System.Reflection;
using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;
using AppRefiner.LiveProject;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;

/// <summary>
/// component.yaml toolbar / pagebar / multi-page navigation / processing mode (developer gap 2026-12-11: new components had no
/// Save button and no folder tabs). Bits decoded from psded.dll (Internet / Fluid tab load and save, new-component defaults).
/// </summary>
static class ComponentToolbarTests
{
    // TBARBTNS bits (psded.dll 8.63: Internet tab save 0x157f4.., load 0x1a12a..).
    const int Save = 0x1, ReturnToList = 0x2, NextPage = 0x4, PrevPage = 0x8, Add = 0x10, UpdateDisplay = 0x20, UpdateDisplayAll = 0x40, Correction = 0x80,
        NextInList = 0x100, PrevInList = 0x200, Refresh = 0x800, ViewWorklist = 0x1000, NextWl = 0x2000, PrevWl = 0x4000, Notify = 0x8000, Cancel = 0x10000,
        SpellCheck = 0x20000, Home = 0x40000, Logout = 0x80000, Back = 0x100000, NavBar = 0x200000, FluidNotifications = 0x800000, AddTo = 0x1000000,
        PageNavHistory = 0x4000000, HideBack = 0x10000000, ReturnToLast = 0x20000000;

    const string NewFile =
        "component: ZZ_NEW\nmarket: GBL\ndescription: New component\nsearch_record: INSTALLATION\nactions:\n- add\n- update_display\n" +
        "pages:\n- page: ZZ_PG1\n  label: Page One\n";

    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

        // ================================================================ sync: named keys
        string Export(int tbarbtns, int showtbar, int navflags, int deferproc)
        {
            var tables = new Dictionary<string, List<Dictionary<string, string>>>
            {
                ["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "ZZ_TB", "MARKET", "GBL", "DESCR", "Toolbar", "SEARCHRECNAME", "INSTALLATION", "ACTIONS", "3",
                    "TBARBTNS", tbarbtns.ToString(), "SHOWTBAR", showtbar.ToString(), "PNLNAVFLAGS", navflags.ToString(), "DEFERPROC", deferproc.ToString(), "FLUIDMODE", "0") },
                ["PSPNLGROUP"] = new() { R("PNLGRPNAME", "ZZ_TB", "MARKET", "GBL", "PNLNAME", "ZZ_PG1", "ITEMNAME", "ZZ_PG1", "SUBITEMNUM", "1", "ITEMLABEL", "One") },
                ["PSPNLFIELD"] = new(),
            };
            var db = ExportDb.Create(tables);
            var item = new LiveProjectItem
            {
                ObjectType = ProjectObjectType.Component,
                Keys = new List<LiveProjectKey> { new((int)PSCLASSID.COMPONENT, "ZZ_TB"), new((int)PSCLASSID.MARKET, "GBL") },
            };
            try { return new ComponentSyncHandler().Export(item, db).First().Content.Replace("\r\n", "\n"); }
            catch (Exception ex) { return "EXPORT FAILED: " + ex; }
        }

        // The most common delivered value (2035 components): save, return to list, add, update/display, next/previous in list, worklist x3, notify, cancel.
        string common = Export(127795, 61, 11, 1);
        Console.WriteLine(common);
        Check(!common.Contains("show_code") && !common.Contains("buttons_code") && !common.Contains("deferred_processing"),
            "sync: no raw show_code / buttons_code / deferred_processing keys any more");
        Check(common.Contains("\nprocessing_mode: deferred\n"), "sync: DEFERPROC 1 is processing_mode: deferred");
        Check(common.Contains("toolbar:\n  show: true\n  buttons:\n  - save\n  - cancel\n  - notify\n  - return_to_list\n  - next_in_list\n  - previous_in_list\n" +
                              "  - view_worklist\n  - next_in_worklist\n  - previous_in_worklist\n  - add\n  - update_display\n"),
            "sync: TBARBTNS 127795 is toolbar show: true and named buttons in App Designer's order");
        Check(common.Contains("pagebar:\n  show: true\n  links: []\n"), "sync: SHOWTBAR 61 is pagebar shown with no links (all four hidden)");
        Check(common.Contains("multi_page_navigation:\n  folder_tabs: true\n  hyperlinks: true\n  other_code: 8\n"),
            "sync: PNLNAVFLAGS 11 is folder tabs + hyperlinks, the undecoded 8 kept as other_code");

        string everything = Export(0x3bdf333 | 0x400 | PageNavHistory | ReturnToLast | HideBack | SpellCheck | Refresh, 3 | 4 | 64, 0x40, 0);
        Console.WriteLine(everything);
        Check(everything.Contains("\nprocessing_mode: interactive\n"), "sync: DEFERPROC 0 is processing_mode: interactive");
        Check(everything.Contains("  fluid_header:\n  - home\n  - logout\n  - back\n  - nav_bar\n  - notifications\n  - add_to\n"),
            "sync: the Fluid tab's header toolbar bits are toolbar.fluid_header");
        Check(everything.Contains($"  other_buttons_code: {0x400 | 0x2000000}\n"), "sync: undecoded TBARBTNS bits (0x400, 0x2000000) round-trip as toolbar.other_buttons_code");
        Check(everything.Contains("  - spell_check\n") && everything.Contains("  - refresh\n") && everything.Contains("  - hide_back_button\n"),
            "sync: spell check, refresh, hide back button named");
        Check(everything.Contains("multi_page_navigation:\n  folder_tabs: false\n  hyperlinks: false\n  page_navigation_in_history: true\n  return_to_last_page_in_history: true\n  other_code: 64\n"),
            "sync: the history bits (stored in TBARBTNS) sit with multi_page_navigation; PNLNAVFLAGS 0x40 kept as other_code");
        Check(everything.Contains("pagebar:\n  show: false\n  links:\n  - copy_url\n  - new_window\n  - customize_page\n  other_code: 64\n"),
            "sync: SHOWTBAR 3|4|64: pagebar disabled, help link hidden, others shown, 64 kept as pagebar.other_code");
        string bare = Export(0, 0, 0, 1);
        Check(bare.Contains("toolbar:\n  show: false\n  buttons: []\n") && bare.Contains("pagebar:\n  show: true\n  links:\n  - help\n  - copy_url\n  - new_window\n  - customize_page\n") &&
              bare.Contains("multi_page_navigation:\n  folder_tabs: false\n  hyperlinks: false\n"),
            "sync: all-zero codes: toolbar disabled with buttons: [] written (an empty list isn't left out), every pagebar link, no tabs or links");

        // ================================================================ planning
        var tablesP = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSPNLGRPDEFN"] = new()
            {
                R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "TBARBTNS", (Save | 1024).ToString(), "SHOWTBAR", "1", "PNLNAVFLAGS", "9", "DEFERPROC", "1"),
                R("PNLGRPNAME", "ZZ_RICH", "MARKET", "GBL", "TBARBTNS", (Save | 1024 | Home | PageNavHistory).ToString(), "SHOWTBAR", "1", "PNLNAVFLAGS", "9", "DEFERPROC", "1"),
                R("PNLGRPNAME", "ZZ_BARE", "MARKET", "GBL", "TBARBTNS", "0", "SHOWTBAR", "1", "PNLNAVFLAGS", "0", "DEFERPROC", "1"),
            },
            ["PSPNLGROUP"] = new()
            {
                R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "PNLNAME", "ZZ_PG1", "ITEMNAME", "ZZ_PG1", "SUBITEMNUM", "1"),
                R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL", "PNLNAME", "ZZ_PG2", "ITEMNAME", "ZZ_PG2", "SUBITEMNUM", "2"),
                R("PNLGRPNAME", "ZZ_RICH", "MARKET", "GBL", "PNLNAME", "ZZ_PG1", "ITEMNAME", "ZZ_PG1", "SUBITEMNUM", "1"),
                R("PNLGRPNAME", "ZZ_RICH", "MARKET", "GBL", "PNLNAME", "ZZ_PG2", "ITEMNAME", "ZZ_PG2", "SUBITEMNUM", "2"),
                R("PNLGRPNAME", "ZZ_BARE", "MARKET", "GBL", "PNLNAME", "ZZ_PG1", "ITEMNAME", "ZZ_PG1", "SUBITEMNUM", "1"),
                R("PNLGRPNAME", "ZZ_BARE", "MARKET", "GBL", "PNLNAME", "ZZ_PG2", "ITEMNAME", "ZZ_PG2", "SUBITEMNUM", "2"),
            },
            ["PSPNLDEFN"] = new() { R("PNLNAME", "ZZ_PG1"), R("PNLNAME", "ZZ_PG2"), R("PNLNAME", "ZZ_PG3"), R("PNLNAME", "ZZ_SRCHPG") },
            ["PSRECDEFN"] = new() { R("RECNAME", "INSTALLATION"), R("RECNAME", "ZZ_KEYED"), R("RECNAME", "ZZ_SUBKEYED"), R("RECNAME", "ZZ_KEYSUB") },
            ["PSRECFIELD"] = new()
            {
                R("RECNAME", "INSTALLATION", "FIELDNAME", "X", "USEEDIT", "0"),
                R("RECNAME", "ZZ_KEYED", "FIELDNAME", "ZZ_ID", "USEEDIT", "2049"),
                R("RECNAME", "ZZ_SUBKEYED", "FIELDNAME", "ZZ_KEYSUB", "USEEDIT", "0", "SUBRECORD", "Y"),
                R("RECNAME", "ZZ_SUBKEYED", "FIELDNAME", "DESCR", "USEEDIT", "0", "SUBRECORD", "N"),
                R("RECNAME", "ZZ_KEYSUB", "FIELDNAME", "ZZ_ID", "USEEDIT", "1", "SUBRECORD", "N"),
            },
            ["PSMENUITEM"] = new(), ["PSAUTHITEM"] = new(), ["PSPRSMDEFN"] = new(), ["PSPCMPROG"] = new(), ["PSBCDEFN"] = new(),
        };
        var dbP = FakeDb.Create(tablesP);
        var type = new ComponentChanges();
        ManagedPlan Plan(string path, string? before, string? after) =>
            type.Plan(new ManagedContext(path, before, after, dbP, _ => null, _ => false, _ => new List<string>()));
        void Show(ManagedPlan p, string title)
        {
            Console.WriteLine($"---- {title}: {p.Action} canApply={p.CanApply} nothing={p.NothingToDo}");
            foreach (var x in p.Problems) Console.WriteLine("  problem: " + x);
            foreach (var x in p.Warnings) Console.WriteLine("  warning: " + x);
            foreach (var x in p.Operations) Console.WriteLine("  op: " + x);
        }
        string newPath = ComponentChanges.PathFor("ZZ_NEW", "GBL");

        // ---- New component, defaults.
        var c1 = Plan(newPath, null, NewFile);
        Show(c1, "new, INSTALLATION, one page");
        string p1 = c1.Program ?? "";
        int basic = Save | Cancel | Refresh | Notify;
        Check(c1.CanApply && p1.Contains($"\"BtnFlags\", {basic}") && p1.Contains($"TBARBTNS = {basic}"),
            $"new component, defaults: Save, Cancel, Refresh, Notify (BtnFlags {basic}) set and read back");
        Check(p1.Contains("\"ShowTbar\", 1") && p1.Contains("SHOWTBAR = 1") && p1.Contains("\"NavFlags\", 0") && p1.Contains("PNLNAVFLAGS = 0"),
            "new component, one page: toolbar and pagebar shown (ShowTbar 1), no folder tabs (NavFlags 0), both read back");
        Check(p1.Contains("\"DeferProcMode\", True") && p1.Contains("DEFERPROC = 1"), "new component: processing mode deferred by default, read back");
        Check(c1.Operations.Any(o => o.Contains("Toolbar") && o.Contains("save, cancel, refresh, notify") && o.Contains("default")),
            "plan line names the default toolbar buttons: " + string.Join(" | ", c1.Operations));
        Check(c1.Operations.Any(o => o.Contains("Processing mode") && o.Contains("deferred") && o.Contains("default")), "plan line names the default processing mode");

        var c2 = Plan(newPath, null, NewFile.Replace("search_record: INSTALLATION", "search_record: ZZ_KEYED") + "- page: ZZ_PG2\n  label: Page Two\n- page: ZZ_PG3\n  label: Hidden\n  hidden: true\n");
        Show(c2, "new, keyed search record, two visible pages");
        string p2 = c2.Program ?? "";
        int listed = basic | ReturnToList | NextInList | PrevInList;
        Check(c2.CanApply && p2.Contains($"\"BtnFlags\", {listed}"), $"search record with keys: Return to List, Next/Previous in List added (BtnFlags {listed})");
        Check(p2.Contains("\"NavFlags\", 1") && p2.Contains("PNLNAVFLAGS = 1"), "two visible pages: folder tabs on (NavFlags 1)");
        Check(c2.Operations.Any(o => o.Contains("return to list") && o.Contains("ZZ_KEYED")), "plan line says why the list buttons are there (ZZ_KEYED has keys)");
        Check(c2.Operations.Any(o => o.Contains("folder tabs") && o.Contains("default")), "plan line names the default folder tabs");

        var c2b = Plan(newPath, null, NewFile + "search_page: ZZ_SRCHPG\n");
        Check((c2b.Program ?? "").Contains($"\"BtnFlags\", {listed}"), "a search page also brings the list buttons");

        // ---- New component, explicit.
        var c3 = Plan(newPath, null, NewFile + "- page: ZZ_PG2\n  label: Two\nprocessing_mode: interactive\ntoolbar:\n  show: true\n  buttons: [save, next_page_in_component]\n" +
                                       "multi_page_navigation:\n  folder_tabs: false\n  hyperlinks: true\n");
        Show(c3, "new, explicit");
        string p3 = c3.Program ?? "";
        Check(c3.CanApply && p3.Contains($"\"BtnFlags\", {Save | NextPage}") && p3.Contains("\"NavFlags\", 2") && p3.Contains("\"DeferProcMode\", False") && p3.Contains("DEFERPROC = 0"),
            "explicit keys: buttons as listed, hyperlinks only (NavFlags 2), interactive (DeferProcMode False)");
        Check(!c3.Operations.Any(o => o.StartsWith("Toolbar: buttons") && o.Contains("default")), "explicit buttons: no 'default' on the toolbar line");
        var c4 = Plan(newPath, null, NewFile + "toolbar:\n  buttons: [save, launch_rockets]\n");
        Check(c4.Problems.Any(p => p.Contains("launch_rockets") && p.Contains("return_to_list")), "unknown button: a problem listing the names");
        var c4b = Plan(newPath, null, NewFile + "processing_mode: batch\n");
        Check(c4b.Problems.Any(p => p.Contains("processing_mode")), "unknown processing_mode: a problem");
        var c5 = Plan(newPath, null, NewFile + "- page: ZZ_PG2\n  label: Two\nmulti_page_navigation:\n  folder_tabs: false\n  hyperlinks: false\n");
        Show(c5, "new, two pages, no navigation");
        Check(c5.CanApply && c5.Warnings.Any(w => w.Contains("ZZ_PG2") || w.Contains("reach")), "two visible pages with no tabs, hyperlinks or next page button: a warning");
        var c6 = Plan(newPath, null, NewFile + "toolbar:\n  buttons: [cancel]\n");
        Check(c6.CanApply && c6.Warnings.Any(w => w.Contains("Save") || w.Contains("save")), "no save button on a component that adds/updates: a warning");
        var c7 = Plan(newPath, null, NewFile + "toolbar:\n  show: false\n");
        Check(c7.CanApply && c7.Warnings.Any(w => w.Contains("save", StringComparison.OrdinalIgnoreCase)) && (c7.Program ?? "").Contains("\"ShowTbar\", 0"),
            "toolbar show: false: ShowTbar 0 and a warning (no Save)");
        var c8 = Plan(newPath, null, NewFile + "pagebar:\n  show: false\n  links: [help]\n");
        Check(c8.CanApply && (c8.Program ?? "").Contains($"\"ShowTbar\", {1 | 2 | 8 | 16 | 32}"), "pagebar off with only the help link: ShowTbar 59");

        // ---- Old keys still read (backward compatible), with a warning.
        var legacy = Plan(newPath, null, NewFile + "deferred_processing: true\ntoolbar:\n  show_code: 1\n  buttons_code: 5\n");
        Show(legacy, "new, old-format keys");
        Check(legacy.CanApply && (legacy.Program ?? "").Contains("\"BtnFlags\", 5") && (legacy.Program ?? "").Contains("\"DeferProcMode\", True") &&
              legacy.Warnings.Any(w => w.Contains("processing_mode") && w.Contains("buttons")), "old keys (deferred_processing, show_code, buttons_code) still apply, with a warning naming the new keys");
        var clash = Plan(newPath, null, NewFile + "deferred_processing: true\nprocessing_mode: interactive\n");
        Check(clash.Problems.Any(p => p.Contains("deferred_processing") && p.Contains("processing_mode")), "deferred_processing and processing_mode disagreeing: a problem");

        // ---- Updates (new-format baseline, as sync writes it now).
        string path = ComponentChanges.PathFor("ZZ_COMP", "GBL");
        string synced =
            "component: ZZ_COMP\nmarket: GBL\ndescription: Demo\nsearch_record: INSTALLATION\nactions:\n- add\n- update_display\n" +
            "default_action_code: 1\nprimary_action_code: 1\nprocessing_mode: deferred\n" +
            "toolbar:\n  show: true\n  buttons:\n  - save\n  other_buttons_code: 1024\n" +
            "pagebar:\n  show: true\n  links:\n  - help\n  - copy_url\n  - new_window\n  - customize_page\n" +
            "multi_page_navigation:\n  folder_tabs: true\n  hyperlinks: false\n  other_code: 8\n" +
            "pages:\n- page: ZZ_PG1\n  label: One\n- page: ZZ_PG2\n  label: Two\n";
        var u0 = Plan(path, synced, synced);
        Check(u0.NothingToDo, "unchanged new-format file: nothing to do");
        var u1 = Plan(path, synced, synced.Replace("  - save\n", "  - save\n  - refresh\n"));
        Show(u1, "update, add refresh");
        Check(u1.CanApply && (u1.Program ?? "").Contains($"\"BtnFlags\", {Save | Refresh | 1024}") && (u1.Program ?? "").Contains($"TBARBTNS = {Save | Refresh | 1024}") &&
              !(u1.Program ?? "").Contains("\"NavFlags\"") && !(u1.Program ?? "").Contains("\"ShowTbar\""),
            "update: refresh added, other_buttons_code kept, nothing else written");
        Check(u1.Operations.Any(o => o.Contains("refresh")), "update: the plan line names the buttons");
        var u2 = Plan(path, synced, synced.Replace("toolbar:\n  show: true\n  buttons:\n  - save\n  other_buttons_code: 1024\n", ""));
        Check(u2.NothingToDo, "update: the toolbar block left out is unchanged");
        var u3 = Plan(path, synced, synced.Replace("  show: true\n  buttons:\n  - save\n", "  show: true\n"));
        Check(u3.NothingToDo, "update: toolbar.buttons left out is unchanged");
        var u4 = Plan(path, synced, synced.Replace("processing_mode: deferred", "processing_mode: interactive"));
        Check(u4.CanApply && (u4.Program ?? "").Contains("\"DeferProcMode\", False") && (u4.Program ?? "").Contains("DEFERPROC = 0"), "update: interactive");
        var u5 = Plan(path, synced, synced.Replace("  folder_tabs: true\n", "  folder_tabs: false\n"));
        Show(u5, "update, tabs off");
        Check(u5.CanApply && (u5.Program ?? "").Contains("\"NavFlags\", 8") && u5.Warnings.Any(w => w.Contains("reach") || w.Contains("ZZ_PG2")),
            "update: folder tabs off keeps other_code 8 (NavFlags 8) and warns the second page can't be reached");
        var u6 = Plan(path, synced, synced.Replace("  other_buttons_code: 1024\n", ""));
        Check(u6.NothingToDo, "update: other_buttons_code left out keeps the stored bits (review fix 1)");
        var u6b = Plan(path, synced, synced.Replace("  other_buttons_code: 1024\n", "  other_buttons_code: 0\n"));
        Check(u6b.CanApply && (u6b.Program ?? "").Contains($"\"BtnFlags\", {Save}"), "update: other_buttons_code: 0 written out clears the bits");
        var u6c = Plan(path, synced, synced.Replace("  other_code: 8\n", ""));
        Check(u6c.NothingToDo, "update: multi_page_navigation.other_code left out keeps the stored bits");
        var u6d = Plan(path, synced, synced.Replace("  other_code: 8\n", "  other_code: 0\n"));
        Check(u6d.CanApply && (u6d.Program ?? "").Contains("\"NavFlags\", 1"), "update: other_code: 0 written out clears PNLNAVFLAGS 8");
        var u7 = Plan(path, synced, synced.Replace("  - help\n", ""));
        Check(u7.CanApply && (u7.Program ?? "").Contains($"\"ShowTbar\", {1 | 4}"), "update: help link removed: ShowTbar 5");
        var u8 = Plan(path, synced, synced.Replace("multi_page_navigation:\n  folder_tabs: true\n  hyperlinks: false\n  other_code: 8\n", ""));
        Check(u8.NothingToDo, "update: multi_page_navigation left out is unchanged");
        // Old-format synced copy (before this change) and an agent edit in the new keys: the stored codes fill what the old copy lacks.
        string oldSynced = synced.Replace("processing_mode: deferred\n", "deferred_processing: true\n")
            .Replace("toolbar:\n  show: true\n  buttons:\n  - save\n  other_buttons_code: 1024\n", "toolbar:\n  show_code: 1\n  buttons_code: 1025\n")
            .Replace("pagebar:\n  show: true\n  links:\n  - help\n  - copy_url\n  - new_window\n  - customize_page\n", "")
            .Replace("multi_page_navigation:\n  folder_tabs: true\n  hyperlinks: false\n  other_code: 8\n", "");
        var u9 = Plan(path, oldSynced, oldSynced.Replace("toolbar:\n  show_code: 1\n  buttons_code: 1025\n", "toolbar:\n  show: true\n  buttons: [save, cancel]\n  other_buttons_code: 1024\n"));
        Show(u9, "update from an old-format copy");
        Check(u9.CanApply && (u9.Program ?? "").Contains($"\"BtnFlags\", {Save | Cancel | 1024}") && !(u9.Program ?? "").Contains("\"ShowTbar\""),
            "update from an old-format copy: buttons change, show_code 1 = show: true unchanged");

        // ---- Review fixes: fluid header / history flags left out are kept; only what the file changes goes onto the stored codes.
        string rich = synced.Replace("ZZ_COMP", "ZZ_RICH").Replace("  other_buttons_code: 1024\n", "  fluid_header:\n  - home\n  other_buttons_code: 1024\n")
            .Replace("  other_code: 8\n", "  page_navigation_in_history: true\n  other_code: 8\n");
        string richPath = ComponentChanges.PathFor("ZZ_RICH", "GBL");
        int richStored = Save | 1024 | Home | PageNavHistory;
        Check(Plan(richPath, rich, rich.Replace("  fluid_header:\n  - home\n", "")).NothingToDo, "update: fluid_header left out keeps the stored Fluid bits");
        Check(Plan(richPath, rich, rich.Replace("  page_navigation_in_history: true\n", "")).NothingToDo, "update: a history flag left out keeps the stored bit");
        var r3 = Plan(richPath, rich, rich.Replace("  fluid_header:\n  - home\n", "  fluid_header: []\n"));
        Check(r3.CanApply && (r3.Program ?? "").Contains($"\"BtnFlags\", {richStored & ~Home}"), "update: fluid_header: [] clears the Fluid bits");
        var r4 = Plan(richPath, rich, rich.Replace("  page_navigation_in_history: true\n", "  page_navigation_in_history: false\n"));
        Check(r4.CanApply && (r4.Program ?? "").Contains($"\"BtnFlags\", {richStored & ~PageNavHistory}"), "update: page_navigation_in_history: false clears the bit");
        // The synced copy says cancel too (the stored row doesn't): adding refresh writes refresh onto the stored bits, not the copy's cancel.
        string withCancel = synced.Replace("  - save\n", "  - save\n  - cancel\n");
        var r5 = Plan(path, withCancel, withCancel.Replace("  - cancel\n", "  - cancel\n  - refresh\n"));
        Check(r5.CanApply && (r5.Program ?? "").Contains($"\"BtnFlags\", {Save | Refresh | 1024}"), "update: only the bits the file changes go onto the stored value");
        // Old raw key and a named key that disagree: a problem telling the agent to drop the old key.
        var k1 = Plan(newPath, null, NewFile + "toolbar:\n  show_code: 1\n  show: false\n");
        Check(k1.Problems.Any(p => p.Contains("show_code") && p.Contains("old key")), "show_code and show disagreeing: a problem naming the old key");
        var k2 = Plan(newPath, null, NewFile + "toolbar:\n  buttons_code: 1\n  buttons: [cancel]\n");
        Check(k2.Problems.Any(p => p.Contains("buttons_code") && p.Contains("old key")), "buttons_code and buttons disagreeing: a problem naming the old key");
        var k3 = Plan(newPath, null, NewFile + "toolbar:\n  show_code: 1\npagebar:\n  links: [help]\n");
        Check(k3.Problems.Any(p => p.Contains("show_code") && p.Contains("old key")), "show_code and pagebar.links disagreeing: a problem");
        var k4 = Plan(newPath, null, NewFile + "toolbar:\n  buttons_code: 1\n  buttons: [save]\n  show_code: 1\n  show: true\n");
        Check(k4.CanApply && !k4.Problems.Any(), "old and named keys that agree: no problem");
        // Warnings on any update, from the stored codes.
        string bareCopy = synced.Replace("ZZ_COMP", "ZZ_BARE").Replace("  buttons:\n  - save\n  other_buttons_code: 1024\n", "  buttons: []\n")
            .Replace("  folder_tabs: true\n", "  folder_tabs: false\n").Replace("  other_code: 8\n", "");
        var w1 = Plan(ComponentChanges.PathFor("ZZ_BARE", "GBL"), bareCopy, bareCopy.Replace("description: Demo", "description: Demo two"));
        Show(w1, "update, description only, stored no tabs / no save");
        Check(w1.CanApply && w1.Warnings.Any(w => w.Contains("ZZ_PG2")) && w1.Warnings.Any(w => w.Contains("Save")),
            "update touching only the description still warns: page 2 unreachable, no Save (stored codes)");
        // Minor fixes.
        var m1 = Plan(newPath, null, NewFile + "deferred_processing: false\n");
        Check((m1.Program ?? "").Contains("\"DeferProcMode\", False"), "new component: deferred_processing: false is honoured (interactive)");
        var m2 = Plan(newPath, null, NewFile + "disable_save: true\n");
        Show(m2, "new, disable_save");
        Check(m2.Warnings.Any(w => w.Contains("disable_save")) && !m2.Operations.Any(o => o.StartsWith("Toolbar: buttons save")),
            "disable_save: a warning that Save is hidden, and save isn't listed as an applied default");
        var m3 = Plan(newPath, null, NewFile.Replace("search_record: INSTALLATION", "search_record: ZZ_SUBKEYED"));
        Check((m3.Program ?? "").Contains($"\"BtnFlags\", {listed}"), "a search record whose keys are in a subrecord brings the list buttons");

        // ================================================================ stale check and read-back
        string current = Export(127795, 61, 11, 1);
        string legacyCopy = current.Replace("processing_mode: deferred\n", "deferred_processing: true\n");
        legacyCopy = legacyCopy.Substring(0, legacyCopy.IndexOf("toolbar:\n")) + "toolbar:\n  show_code: 61\n  buttons_code: 127795\n" +
                     legacyCopy.Substring(legacyCopy.IndexOf("pages:\n"));
        Console.WriteLine("legacy copy:\n" + legacyCopy);
        string stale = ManagedApplier.StaleText("Component ZZ_TB.GBL", legacyCopy, current);
        Check(stale.Contains("sync") && stale.Contains("toolbar") && stale.Contains("multi_page_navigation") && stale.Contains("get_definition") &&
              !stale.Contains("was changed in the database since"), "stale: an old-format copy is called a sync format change, naming the keys: " + stale);
        Check(ManagedApplier.StaleText("Component ZZ_TB.GBL", legacyCopy.Replace("buttons_code: 127795", "buttons_code: 127794"), current).Contains("was changed in the database since"),
            "stale: a real toolbar difference keeps the database message");
        Check(ManagedApplier.StaleText("Component ZZ_TB.GBL", legacyCopy.Replace("description: Toolbar", "description: Other"), current).Contains("was changed in the database since"),
            "stale: another real difference keeps the database message");

        string agentNew = NewFile;
        string readBack = NewFile.Replace("actions:", "processing_mode: deferred\ntoolbar:\n  show: true\n  buttons:\n  - save\n  - cancel\nactions:");
        Check(YamlDefaults.FilledIn(agentNew, readBack, null, newPath) is { Count: > 0 } f1 && f1.Contains("toolbar") && f1.Contains("processing_mode"),
            "read-back: toolbar and processing_mode left out are filled-in defaults");
        string agentExplicit = readBack.Replace("  - cancel\n", "  - cancel\n  fluid_header: []\n  other_buttons_code: 0\n") +
                               "multi_page_navigation:\n  folder_tabs: true\n  hyperlinks: false\n  page_navigation_in_history: false\n  other_code: 0\n";
        string readBack2 = readBack + "multi_page_navigation:\n  folder_tabs: true\n  hyperlinks: false\n";
        Check(YamlDefaults.FilledIn(agentExplicit, readBack2, null, newPath) != null, "read-back: fluid_header: [], other codes 0 and a false history flag written out are sync's defaults, not differences");
        string agentOld = NewFile + "deferred_processing: true\ntoolbar:\n  show_code: 1\n  buttons_code: 1\n";
        string readOld = NewFile + "processing_mode: deferred\ntoolbar:\n  show: true\n  buttons:\n  - save\npagebar:\n  show: true\n";
        Check(YamlDefaults.FilledIn(agentOld, readOld, null, newPath) != null, "read-back: the old keys the agent wrote, now written as the new ones, aren't differences");

        // Read-back: these blocks keep their stored value when left out (KeptKeys), compared in depth.
        string compPath = ComponentChanges.PathFor("ZZ_COMP", "GBL");
        string noToolbar = synced.Replace("toolbar:\n  show: true\n  buttons:\n  - save\n  other_buttons_code: 1024\n", "");
        Check(YamlDefaults.FilledIn(noToolbar, synced, synced, compPath) != null, "read-back: a toolbar block left out and read back as the baseline's is kept, not a difference");
        Check(YamlDefaults.FilledIn(synced.Replace("  other_buttons_code: 1024\n", ""), synced, synced, compPath) != null,
            "read-back: other_buttons_code left out and read back as before is kept");
        Check(YamlDefaults.FilledIn(noToolbar, synced.Replace("  - save\n", "  - save\n  - cancel\n"), synced, compPath) == null,
            "read-back: a block left out that reads back different from the baseline is a difference");
        Check(YamlDefaults.FilledIn(synced.Replace("multi_page_navigation:\n  folder_tabs: true\n  hyperlinks: false\n  other_code: 8\n", "").Replace("processing_mode: deferred\n", ""),
            synced, synced, compPath) != null, "read-back: multi_page_navigation and processing_mode left out are kept");

        // ================================================================ schema and guide
        var asm = typeof(ManagedDefinitions).Assembly;
        var schemasType = typeof(AppRefiner.ProjectSync.SyncYaml).Assembly.GetType("AppRefiner.ProjectSync.SyncSchemas")!;
        var check = schemasType.GetMethod("Check", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        IReadOnlyList<string> Validate(string yaml) => (IReadOnlyList<string>)check.Invoke(null, new object[] { yaml, "component" })!;
        var ok = Validate(synced.Replace("  other_code: 8\n", "  page_navigation_in_history: true\n  other_code: 8\n"));
        Check(ok.Count == 0, "schema: the new keys validate" + (ok.Count > 0 ? ": " + string.Join("; ", ok) : ""));
        Check(Validate(common).Count == 0, "schema: the exported file validates: " + string.Join("; ", Validate(common)));
        Check(Validate(everything).Count == 0, "schema: the exported file with fluid/other codes validates: " + string.Join("; ", Validate(everything)));
        Check(Validate(NewFile + "toolbar:\n  buttons: [launch_rockets]\n").Count > 0, "schema: an unknown button is refused");
        Check(Validate(NewFile + "processing_mode: batch\n").Count > 0, "schema: an unknown processing mode is refused");
        Check(Validate(NewFile + "deferred_processing: true\ntoolbar:\n  show_code: 1\n  buttons_code: 1\n").Count == 0, "schema: the old keys still validate (marked as old)");
        var guideType = typeof(AppRefiner.ProjectSync.SyncYaml).Assembly.GetType("AppRefiner.ProjectSync.SyncGuide")!;
        string guide = (string)guideType.GetProperty("Text", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!;
        int gs = guide.IndexOf("## Building a classic component", StringComparison.Ordinal);
        int ge = gs < 0 ? -1 : guide.IndexOf("\n## ", gs + 5, StringComparison.Ordinal);
        string section = gs < 0 ? "" : ge < 0 ? guide[gs..] : guide[gs..ge];
        Check(section.Contains("toolbar") && section.Contains("multi_page_navigation") && section.Contains("processing_mode") && section.Contains("folder_tabs"),
            "guide: the component step explains toolbar, multi_page_navigation, processing_mode");
        Check(section.Contains("save") && section.Contains("cancel") && section.Contains("refresh") && section.Contains("notify") && section.Contains("return_to_list"),
            "guide: the component step names the default buttons");
        return fails;
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}

/// <summary>FakeDb that also answers GetRecordsWithField (the generic definition reader asks which tables carry the keys).</summary>
public class ExportDb : FakeDb
{
    public static new IDataManager Create(Dictionary<string, List<Dictionary<string, string>>> tables)
    {
        var dm = DispatchProxy.Create<IDataManager, ExportDb>();
        ((FakeDb)(object)dm).Tables = tables;
        return dm;
    }

    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
        if (m!.Name == "GetRecordsWithField")
            return Tables.Keys.Where(t => Tables[t].Any(r => r.ContainsKey((string)a![0]!)) || t is "PSPNLGRPDEFN" or "PSPNLGROUP")
                .Select(t => (t, t)).ToList();
        return base.Invoke(m, a);
    }
}
