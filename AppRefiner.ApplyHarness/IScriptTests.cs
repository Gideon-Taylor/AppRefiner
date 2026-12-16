using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync;

// iScripts end to end: permission list web_libraries (PSAUTHITEM Ait rows) and content references with an iScript target (USCR).
static class IScriptTests
{
    const string PlPath = "permission_lists/ZZ_PL.yaml";
    const string PlHead = "permission_list: ZZ_PL\ndescription: Demo\ntimeout_minutes: 0\n";
    const string WebA = "web_libraries:\n- weblib: WEBLIB_ZZ\n  field: ISCRIPT1\n  event: FieldFormula\n  functions:\n  - IScript_One\n";
    const string ProgPath = "records/WEBLIB_ZZ/ISCRIPT1.FieldFormula.pcode";
    const string NewProgPath = "records/WEBLIB_ZZN/ISCRIPT1.FieldFormula.pcode";

    const string CrefPath = "portal_registry/EMPLOYEE/PT_PEOPLETOOLS/ZZ_FOLDER/ZZ_IS_CREF.yaml";
    const string CrefNew =
        "content_reference: ZZ_IS_CREF\nportal: EMPLOYEE\nlabel: IS Cref\nsecurity:\n  permission_lists:\n  - ZZ_PL\n" +
        "target:\n  type: iscript\n  iscript: WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_One\n";

    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + "iscript: " + what); if (!ok) fails++; }
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSCLASSDEFN"] = new() { R("CLASSID", "ZZ_PL"), R("CLASSID", "ZZ_PL2") },
            ["PSPCMPROG"] = new()
            {
                R("OBJECTID1", "1", "OBJECTVALUE1", "WEBLIB_ZZ", "OBJECTID2", "2", "OBJECTVALUE2", "ISCRIPT1", "OBJECTID3", "12", "OBJECTVALUE3", "FieldFormula"),
            },
            ["PSAUTHITEM"] = new()
            {
                R("CLASSID", "ZZ_PL", "MENUNAME", "WEBLIB_ZZ", "BARNAME", "ISCRIPT1", "BARITEMNAME", "FieldFormula", "PNLITEMNAME", "IScript_One",
                  "DISPLAYONLY", "0", "AUTHORIZEDACTIONS", "4"),
            },
            ["PSPRSMDEFN"] = new()
            {
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PORTAL_ROOT_OBJECT", "PORTAL_PRNTOBJNAME", "", "PORTAL_PRODUCT", "PT"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "PT_PEOPLETOOLS", "PORTAL_PRNTOBJNAME", "PORTAL_ROOT_OBJECT", "PORTAL_PRODUCT", "PT"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "F", "PORTAL_OBJNAME", "ZZ_FOLDER", "PORTAL_PRNTOBJNAME", "PT_PEOPLETOOLS", "PORTAL_PRODUCT", "ZZP"),
                // An iScript cref already using s/WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_Taken.
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_IS_TAKEN", "PORTAL_PRNTOBJNAME", "ZZ_FOLDER", "PORTAL_LABEL", "Taken",
                  "PORTAL_SEQ_NUM", "3", "PORTAL_CREF_URLT", "USCR", "PORTAL_URI_SEG1", "WEBLIB_ZZ", "PORTAL_URI_SEG2", "ISCRIPT1", "PORTAL_URI_SEG3", "FieldFormula",
                  "PORTAL_URI_SEG4", "IScript_Taken", "PORTAL_URLTEXT", "s/WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_Taken"),
                // An existing component cref (to switch to an iScript).
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_IS_COMP", "PORTAL_PRNTOBJNAME", "ZZ_FOLDER", "PORTAL_LABEL", "Comp",
                  "PORTAL_SEQ_NUM", "4", "PORTAL_CREF_URLT", "UPGE", "PORTAL_URI_SEG1", "ZZ_MENU", "PORTAL_URI_SEG2", "ZZ_COMP", "PORTAL_URI_SEG3", "GBL",
                  "PORTAL_URLTEXT", "c/ZZ_MENU.ZZ_COMP.GBL"),
                // An existing iScript cref with URL parameters the file doesn't show.
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_IS_PARM", "PORTAL_PRNTOBJNAME", "ZZ_FOLDER", "PORTAL_LABEL", "Parm",
                  "PORTAL_SEQ_NUM", "5", "PORTAL_CREF_URLT", "USCR", "PORTAL_URI_SEG1", "WEBLIB_ZZ", "PORTAL_URI_SEG2", "ISCRIPT1", "PORTAL_URI_SEG3", "FieldFormula",
                  "PORTAL_URI_SEG4", "IScript_One", "PORTAL_URLTEXT", "s/WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_One?X=1"),
            },
            ["PSPRSMPERM"] = new()
            {
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_IS_COMP", "PORTAL_PERMNAME", "ZZ_PL", "PORTAL_PERMTYPE", "P"),
                R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_IS_PARM", "PORTAL_PERMNAME", "ZZ_PL", "PORTAL_PERMTYPE", "P"),
            },
            ["PSPRSMSYSATTRVL"] = new(),
            ["PSPRSMATTRVAL"] = new(),
            ["PSPRSMSYSATTR"] = new(),
            ["PSMENUITEM"] = new()
            {
                R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_COMP", "PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL"),
                R("MENUNAME", "ZZ_MENU", "BARNAME", "USE", "ITEMNAME", "ZZ_COMP2", "PNLGRPNAME", "ZZ_COMP2", "MARKET", "GBL"),
            },
            ["PSPNLGRPDEFN"] = new() { R("PNLGRPNAME", "ZZ_COMP", "MARKET", "GBL"), R("PNLGRPNAME", "ZZ_COMP2", "MARKET", "GBL") },
        };
        var db = FakeDb.Create(tables);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ManagedPlan Plan(IManagedDefinition type, string path, string? before, string? after) =>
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
        bool NoWrites(string? p) => p != null && !p.Contains("INSERT") && !p.Contains("UPDATE PS") && !p.Contains("DELETE FROM");
        var pl = new PermissionListChanges();
        var cref = new ContentReferenceChanges();
        string synced = PlHead + WebA;
        files[ProgPath] = "Function IScript_One()\n   %Response.Write(\"one\");\nEnd-Function;\n\nFunction IScript_Two()\n   %Response.Write(\"two\");\nEnd-Function;\n";

        // ---------------------------------------------------------------- permission lists
        // Add a function to an existing weblib/field/event.
        var add = Plan(pl, PlPath, synced, synced + "  - IScript_Two\n");
        Show(add, "add a function");
        Check(add.CanApply && add.Operations.Count == 1 && add.Operations[0] == "Give access to iScript WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_Two",
            "add a function: one op \"Give access to iScript ...\"");
        string ap = add.Program ?? "";
        Check(ap.Contains("Append_Ait") && ap.Contains("SecSet(&row, \"MenuName\", \"WEBLIB_ZZ\")") && ap.Contains("SecSet(&row, \"BarName\", \"ISCRIPT1\")")
              && ap.Contains("SecSet(&row, \"BarItemName\", \"FieldFormula\")") && ap.Contains("SecSet(&row, \"PnlItemName\", \"IScript_Two\")")
              && ap.Contains("SecSet(&row, \"AuthorizedActions\", 4)") && ap.Contains("SecSet(&row, \"DisplayOnly\", False)"),
            "add: Ait row MenuName=record, BarName=field, BarItemName=event, PnlItemName=function (case kept), actions 4, not display only");
        Check(ap.Contains("already has iScript") && ap.IndexOf("already has iScript") < ap.IndexOf("Append_Ait"), "add: duplicate check before the append");
        Check(ap.Contains("AUTHORIZEDACTIONS = 4 AND DISPLAYONLY = 0") && ap.Contains("UpdateDefn"), "add: PSAUTHITEM read-back with actions 4");
        Check(ap.Contains("PSPCMPROG"), "add: the program checks the web library program exists before the save");
        Check(NoWrites(ap), "add: no SQL writes");
        Dump("is-pl-add.pcode", ap);

        // Remove a function (the entry's list goes empty).
        var remove = Plan(pl, PlPath, synced, PlHead + "web_libraries: []\n");
        Show(remove, "remove");
        Check(remove.CanApply && remove.Operations.SequenceEqual(new[] { "Remove access to iScript WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_One" }), "remove: one op");
        string rp = remove.Program ?? "";
        Check(rp.Contains("Delete_Ait") && rp.Contains("\"WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_One\"") && rp.Contains("still has iScript"),
            "remove: Delete_Ait on the matched row (event and function case kept) and a read-back that it's gone");
        Check(NoWrites(rp), "remove: no SQL writes");
        Dump("is-pl-remove.pcode", rp);

        // Renaming the case of a function is a remove plus an add.
        var recase = Plan(pl, PlPath, synced, synced.Replace("IScript_One", "iScript_One"));
        Check(recase.CanApply && recase.Operations.Count == 2, "function name case differs: remove + add");

        // Event written in another case: canonical event.
        var evtCase = Plan(pl, PlPath, synced, synced.Replace("event: FieldFormula", "event: fieldformula") + "  - IScript_Two\n");
        Show(evtCase, "event case");
        Check(evtCase.CanApply && evtCase.Operations.SequenceEqual(new[] { "Give access to iScript WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_Two" }),
            "event in lower case is read as FieldFormula (no remove of the synced rows)");

        // Unchanged / reordered: nothing.
        var two = PlHead + WebA + "  - IScript_Two\n";
        var reorder = Plan(pl, PlPath, two, PlHead + WebA.Replace("  - IScript_One\n", "  - IScript_Two\n  - IScript_One\n"));
        Check(reorder.NothingToDo && reorder.Program == null, "reordered functions: nothing to do");

        // A new entry on a program that doesn't exist and nobody writes: a problem.
        string newEntry = "- weblib: WEBLIB_ZZN\n  field: ISCRIPT1\n  event: FieldFormula\n  functions:\n  - IScript_New\n";
        var missing = Plan(pl, PlPath, synced, synced + newEntry);
        Show(missing, "missing program");
        Check(!missing.CanApply && missing.Problems.Any(p => p.Contains("WEBLIB_ZZN.ISCRIPT1.FieldFormula") && p.Contains(NewProgPath)), "program missing: a problem naming the file to write");

        // The agent's own program file creates it: Waiting on that file.
        files[NewProgPath] = "Function IScript_New()\n   %Response.Write(\"new\");\nEnd-Function;\n";
        changed.Add(NewProgPath);
        var waits = Plan(pl, PlPath, synced, synced + newEntry);
        Show(waits, "agent program");
        Check(!waits.CanApply && waits.Problems.Count == 0 && waits.Waiting.Any(w => w.SatisfiedBy == NewProgPath), "program in the agent's file: Waiting on it");
        Check(waits.Warnings.Count == 0, "function defined in the agent's file: no warning");

        // The function isn't in the agent's program text: a warning (still Waiting, not refused).
        var noFn = Plan(pl, PlPath, synced, synced + newEntry.Replace("IScript_New", "IScript_Other"));
        Show(noFn, "function missing from text");
        Check(noFn.Problems.Count == 0 && noFn.Warnings.Any(w => w.Contains("IScript_Other") && w.Contains(NewProgPath)), "function not in the program text: a warning");
        changed.Remove(NewProgPath);
        files.Remove(NewProgPath);

        // Function missing from the synced program file of an existing program: a warning too.
        var noFnDb = Plan(pl, PlPath, synced, synced + "  - IScript_Three\n");
        Check(noFnDb.CanApply && noFnDb.Warnings.Any(w => w.Contains("IScript_Three")), "existing program whose file lacks the function: warning, still applies");

        // Names.
        var badRec = Plan(pl, PlPath, synced, synced + "- weblib: ZZ_NOTWEB\n  field: ISCRIPT1\n  event: FieldFormula\n  functions:\n  - IScript_X\n");
        Check(badRec.Problems.Any(p => p.Contains("WEBLIB_")), "a record not named WEBLIB_...: a problem");
        var badFn = Plan(pl, PlPath, synced, synced + "  - IScript_Bad\"X\n");
        Check(badFn.Problems.Any(p => p.Contains("A-Z")) && badFn.Program == null, "a function with a quote: a problem");
        var notIs = Plan(pl, PlPath, synced, synced + "  - Helper\n");
        Check(notIs.Problems.Any(p => p.Contains("IScript_")), "a function not starting IScript_: a problem");
        var badEvt = Plan(pl, PlPath, synced, synced.Replace("event: FieldFormula", "event: Bogus") + "  - IScript_Two\n");
        Check(badEvt.Problems.Any(p => p.Contains("Bogus")), "an unknown event: a problem");
        var dup = Plan(pl, PlPath, synced, synced + "  - IScript_One\n");
        Check(dup.Problems.Any(p => p.Contains("twice")), "a function listed twice: a problem");

        // Pages and web libraries together: one program, one loop.
        string pagesAndWeb = PlHead + WebA;
        var mixed = Plan(pl, PlPath, two, pagesAndWeb.Replace("  - IScript_One\n", "  - IScript_Two\n"));
        Show(mixed, "remove one of two");
        Check(mixed.CanApply && mixed.Operations.SequenceEqual(new[] { "Remove access to iScript WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_One" }), "remove one of two functions");

        // A page row and a web library row removed together: the web library Evaluate runs only for a row no page When matched.
        string pagesSynced = PlHead + "pages:\n- menu: ZZ_MENU\n  bar: USE\n  component: ZZ_COMP\n  page: ZZ_PAGE\n  actions:\n  - add\n  authorized_actions: 1\n" + WebA;
        var both = Plan(pl, PlPath, pagesSynced, PlHead + "pages: []\nweb_libraries: []\n");
        Show(both, "remove a page row and a web library row");
        string bp = both.Program ?? "";
        Check(both.CanApply && bp.Contains("Evaluate &key") && bp.Contains("Evaluate &wkey")
              && System.Text.RegularExpressions.Regex.IsMatch(bp, @"&matched = False;[\s\S]*Evaluate &key[\s\S]*&matched = True;[\s\S]*If Not &matched Then\s+Evaluate &wkey"),
            "remove page + web library rows: the web library Evaluate runs only when no page When matched the row");
        Dump("is-pl-both.pcode", bp);
        var webPage = Plan(pl, PlPath, synced, synced + "pages:\n- menu: WEBLIB_ZZ\n  bar: ISCRIPT1\n  component: FieldFormula\n  page: IScript_Two\n  authorized_actions: 4\n");
        Check(webPage.Problems.Any(p => p.Contains("web_libraries")) && webPage.Program == null, "a new pages: row whose menu starts WEBLIB_: a problem pointing at web_libraries");

        // Declares: a function without parentheses is still declared; a longer name isn't it.
        Check(WebLibraries.Declares("Function IScript_Bare\n   %Response.Write(\"x\");\nEnd-Function;\n", "IScript_Bare"), "Declares: Function IScript_X with no parentheses");
        Check(!WebLibraries.Declares("Function IScript_BareMore()\nEnd-Function;\n", "IScript_Bare"), "Declares: Function IScript_XMore isn't IScript_X");
        Check(WebLibraries.Declares("function iscript_bare();\n", "IScript_Bare"), "Declares: any case");

        // ---------------------------------------------------------------- record delete takes the record PeopleCode first
        // (RecordDefn DeleteDefn leaves it behind: committed runs on EP92U058, derived and SQL table records.)
        var rdTables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSRECDEFN"] = new() { R("RECNAME", "ZZ_RD_TBL", "RECTYPE", "0"), R("RECNAME", "ZZ_RD_NOPC", "RECTYPE", "2") },
            ["PSPCMPROG"] = new()
            {
                R("OBJECTID1", "1", "OBJECTVALUE1", "ZZ_RD_TBL", "OBJECTID2", "2", "OBJECTVALUE2", "DESCR", "OBJECTID3", "12", "OBJECTVALUE3", "FieldChange", "OBJECTID4", "0", "PROGSEQ", "0"),
                R("OBJECTID1", "1", "OBJECTVALUE1", "ZZ_RD_TBL", "OBJECTID2", "2", "OBJECTVALUE2", "DESCR", "OBJECTID3", "12", "OBJECTVALUE3", "FieldChange", "OBJECTID4", "0", "PROGSEQ", "1"),
                R("OBJECTID1", "1", "OBJECTVALUE1", "ZZ_RD_TBL", "OBJECTID2", "2", "OBJECTVALUE2", "DESCR", "OBJECTID3", "12", "OBJECTVALUE3", "RowInit", "OBJECTID4", "0", "PROGSEQ", "0"),
            },
        };
        var rdDb = FakeDb.Create(rdTables);
        var rec = new RecordDefinitionChanges();
        ManagedPlan RecDelete(string name, string type) => rec.Plan(new ManagedContext($"records/{name}/record.yaml",
            $"record: {name}\ntype: {type}\nfields:\n- name: DESCR\n", null, rdDb, _ => null));
        var rd = RecDelete("ZZ_RD_TBL", "table");
        Show(rd, "record delete with PeopleCode");
        string rdp = rd.Program ?? "";
        int del = rdp.IndexOf("&rm.DeleteDefn(");
        Check(rd.CanApply && rdp.Contains("PeopleCodeProgram_Manager") && rdp.Contains("create %metadata:Key(1, \"ZZ_RD_TBL\", 2, \"DESCR\", 12, \"FieldChange\")")
              && rdp.Contains("create %metadata:Key(1, \"ZZ_RD_TBL\", 2, \"DESCR\", 12, \"RowInit\")"),
            "record delete: deletes each record PeopleCode program (2, not one per PROGSEQ row) through PeopleCodeProgram_Manager");
        int countCheck = rdp.IndexOf("PROGSEQ = 0");
        int pcCall = rdp.IndexOf("= ArDeletePc1();");
        int readBack = rdp.IndexOf("still has record PeopleCode");
        Check(countCheck > 0 && pcCall > countCheck && readBack > pcCall && del > readBack,
            "record delete: program count check, then the program deletes, then a PSPCMPROG read-back, then DeleteDefn");
        Check(rdp.Contains("OBJECTID1 = 1 AND OBJECTVALUE1 = :1"), "record delete: the read-back is PSPCMPROG WHERE OBJECTID1 = 1 AND OBJECTVALUE1 = :1");
        Check(rd.Operations.Any(o => o.Contains("record PeopleCode") && o.Contains("DESCR.FieldChange")), "record delete: the plan says its PeopleCode goes too");
        Dump("rd-delete.pcode", rdp);
        var rdNo = RecDelete("ZZ_RD_NOPC", "derived");
        string rnp = rdNo.Program ?? "";
        Check(rdNo.CanApply && !rnp.Contains("PeopleCodeProgram_Manager") && rnp.Contains("OBJECTID1 = 1 AND OBJECTVALUE1 = :1") && rnp.IndexOf("PROGSEQ = 0") < rnp.IndexOf("&rm.DeleteDefn("),
            "record delete without PeopleCode: still checks none appeared since planning and reads back none is left");
        Dump("rd-delete-nopc.pcode", rnp);

        // ---------------------------------------------------------------- content references
        var c1 = Plan(cref, CrefPath, null, CrefNew);
        Show(c1, "iscript cref create");
        Check(c1.CanApply && c1.Operations.Any(o => o.StartsWith("Create content reference EMPLOYEE/ZZ_IS_CREF") && o.Contains("s/WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_One")),
            "create: op opens s/WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_One");
        string cp = c1.Program ?? "";
        Check(cp.Contains("SecSet(&d, \"CrefURLType\", \"USCR\")") && cp.Contains("SecSet(&d, \"URISeg1\", \"WEBLIB_ZZ\")") && cp.Contains("SecSet(&d, \"URISeg2\", \"ISCRIPT1\")")
              && cp.Contains("SecSet(&d, \"URISeg3\", \"FieldFormula\")") && cp.Contains("SecSet(&d, \"URISeg4\", \"IScript_One\")")
              && cp.Contains("SecSet(&d, \"URLLogical\", \"s/WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_One\")"),
            "create: USCR, URI segments 1-4, URLLogical s/REC.FIELD.EVENT.FUNCTION");
        Check(cp.Contains("SecSet(&d, \"LanguageCd\", \"ENG\")") && cp.Contains("SecSet(&d, \"CntPrvName\", \"LOCAL_NODE\")") && cp.Contains("\"TemplateName\""),
            "create: the same base fields as a component cref");
        Check(!cp.Contains("\"UPGE\""), "create: no UPGE");
        int save = cp.IndexOf("SaveNewDefn");
        Check(save > 0 && cp.IndexOf("ArIScriptUrlUser(") < save && cp.IndexOf("PSPCMPROG") < save, "create: URL and program checks before the save");
        Check(cp.LastIndexOf("PORTAL_URI_SEG4") > save && cp.LastIndexOf("USCR") > save, "create: read-back of SEG4 and URL type after the save");
        Check(NoWrites(cp), "create: no SQL writes");
        Check(!c1.Warnings.Any(w => w.Contains("not authorized")), "create: ZZ_PL grants the iScript: no warning (folder security warnings aside)");
        Dump("is-cref-create.pcode", cp);

        // No permission list grants it: warning.
        var nogrant = Plan(cref, CrefPath, null, CrefNew.Replace("  - ZZ_PL\n", "  - ZZ_PL2\n"));
        Show(nogrant, "no grant");
        Check(nogrant.CanApply && nogrant.Warnings.Any(w => w.Contains("web_libraries")), "create: no listed permission list grants the iScript: a warning");
        // ... unless the agent's permission list file adds it.
        string pl2Path = "permission_lists/ZZ_PL2.yaml";
        files[pl2Path] = "permission_list: ZZ_PL2\n" + WebA;
        changed.Add(pl2Path);
        var grantedByFile = Plan(cref, CrefPath, null, CrefNew.Replace("  - ZZ_PL\n", "  - ZZ_PL2\n"));
        Check(!grantedByFile.Warnings.Any(w => w.Contains("not authorized")), "create: the agent's permission list file grants it: no warning");
        changed.Remove(pl2Path);
        files.Remove(pl2Path);

        // Missing program, the agent's program, URL taken, bad iscript.
        var cMissing = Plan(cref, CrefPath, null, CrefNew.Replace("WEBLIB_ZZ.ISCRIPT1", "WEBLIB_ZZN.ISCRIPT1").Replace("IScript_One", "IScript_New"));
        Check(!cMissing.CanApply && cMissing.Problems.Any(p => p.Contains(NewProgPath)), "create: program missing: a problem");
        files[NewProgPath] = "Function IScript_New()\nEnd-Function;\n";
        changed.Add(NewProgPath);
        var cWait = Plan(cref, CrefPath, null, CrefNew.Replace("WEBLIB_ZZ.ISCRIPT1", "WEBLIB_ZZN.ISCRIPT1").Replace("IScript_One", "IScript_New"));
        Show(cWait, "cref waits on program");
        Check(cWait.Problems.Count == 0 && cWait.Waiting.Any(w => w.SatisfiedBy == NewProgPath), "create: the agent's program file: Waiting on it");
        changed.Remove(NewProgPath);
        files.Remove(NewProgPath);
        var taken = Plan(cref, CrefPath, null, CrefNew.Replace("IScript_One", "IScript_Taken"));
        Check(taken.Problems.Any(p => p.Contains("ZZ_IS_TAKEN")), "create: URL used by another cref: a problem naming it");
        var three = Plan(cref, CrefPath, null, CrefNew.Replace("WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_One", "WEBLIB_ZZ.ISCRIPT1.IScript_One"));
        Check(three.Problems.Any(p => p.Contains("RECORD.FIELD.EVENT.FUNCTION")), "create: iscript without 4 parts: a problem");
        var notWeb = Plan(cref, CrefPath, null, CrefNew.Replace("WEBLIB_ZZ.", "ZZ_REC."));
        Check(notWeb.Problems.Any(p => p.Contains("WEBLIB_")), "create: record not WEBLIB_: a problem");
        var url = Plan(cref, CrefPath, null, CrefNew.Replace("type: iscript\n  iscript: WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_One", "type: external_url\n  url: https://x"));
        Check(url.Problems.Any(p => p.Contains("component") && p.Contains("iScript")) && url.Program == null, "create: a URL target is still refused");
        var noSec = Plan(cref, CrefPath, null, CrefNew.Replace("security:\n  permission_lists:\n  - ZZ_PL\n", ""));
        Check(noSec.Problems.Any(p => p.Contains("security")), "create: no security: a problem");

        // Update: change the iScript function.
        string isSynced = "content_reference: ZZ_IS_PARM\nportal: EMPLOYEE\nlabel: Parm\nparent: ZZ_FOLDER\nsequence: 5\n" +
                          "security:\n  permission_lists:\n  - ZZ_PL\ntarget:\n  type: iscript\n  iscript: WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_One\n  node: LOCAL_NODE\n";
        var parm = Plan(cref, "portal_registry/EMPLOYEE/PT_PEOPLETOOLS/ZZ_FOLDER/ZZ_IS_PARM.yaml", isSynced, isSynced.Replace("IScript_One", "IScript_Two"));
        Show(parm, "retarget a cref whose URL has parameters");
        Check(!parm.CanApply && parm.Problems.Any(p => p.Contains("?X=1")), "update: an iScript cref whose URL has parameters the file doesn't show: changing it is a problem");
        var relabel = Plan(cref, "portal_registry/EMPLOYEE/PT_PEOPLETOOLS/ZZ_FOLDER/ZZ_IS_PARM.yaml", isSynced, isSynced.Replace("label: Parm", "label: Parm Two"));
        Check(relabel.CanApply && relabel.Operations.SequenceEqual(new[] { "Label: Parm Two" }) && !(relabel.Program ?? "").Contains("URISeg"),
            "update: relabel an iScript cref leaves its target alone");

        tables["PSPRSMDEFN"].Add(R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_IS_CREF", "PORTAL_PRNTOBJNAME", "ZZ_FOLDER", "PORTAL_LABEL", "IS Cref",
            "PORTAL_SEQ_NUM", "6", "PORTAL_CREF_URLT", "USCR", "PORTAL_URI_SEG1", "WEBLIB_ZZ", "PORTAL_URI_SEG2", "ISCRIPT1", "PORTAL_URI_SEG3", "FieldFormula",
            "PORTAL_URI_SEG4", "IScript_One", "PORTAL_URLTEXT", "s/WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_One"));
        tables["PSPRSMPERM"].Add(R("PORTAL_NAME", "EMPLOYEE", "PORTAL_REFTYPE", "C", "PORTAL_OBJNAME", "ZZ_IS_CREF", "PORTAL_PERMNAME", "ZZ_PL", "PORTAL_PERMTYPE", "P"));
        string crefSynced = isSynced.Replace("ZZ_IS_PARM", "ZZ_IS_CREF").Replace("label: Parm", "label: IS Cref").Replace("sequence: 5", "sequence: 6");
        var retarget = Plan(cref, CrefPath, crefSynced, crefSynced.Replace("IScript_One", "IScript_Two"));
        Show(retarget, "retarget iscript");
        string up = retarget.Program ?? "";
        Check(retarget.CanApply && retarget.Operations.SequenceEqual(new[] { "Opens s/WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_Two" }), "update: change the function: one op");
        Check(up.Contains("SecSet(&d, \"URISeg4\", \"IScript_Two\")") && up.Contains("SecSet(&d, \"URLLogical\", \"s/WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_Two\")")
              && up.IndexOf("ArIScriptUrlUser(") < up.IndexOf("UpdateDefn"), "update: sets SEG4 and URLLogical, URL checked before the save");
        Dump("is-cref-update.pcode", up);

        // Switch component -> iScript.
        string compSynced = "content_reference: ZZ_IS_COMP\nportal: EMPLOYEE\nlabel: Comp\nparent: ZZ_FOLDER\nsequence: 4\n" +
                            "security:\n  permission_lists:\n  - ZZ_PL\ntarget:\n  type: component\n  menu: ZZ_MENU\n  component: ZZ_COMP\n  market: GBL\n  node: LOCAL_NODE\n";
        string compPath = "portal_registry/EMPLOYEE/PT_PEOPLETOOLS/ZZ_FOLDER/ZZ_IS_COMP.yaml";
        var toIs = Plan(cref, compPath, compSynced, compSynced.Replace("  type: component\n  menu: ZZ_MENU\n  component: ZZ_COMP\n  market: GBL\n",
            "  type: iscript\n  iscript: WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_Two\n"));
        Show(toIs, "component -> iscript");
        string tp = toIs.Program ?? "";
        Check(toIs.CanApply && tp.Contains("SecSet(&d, \"CrefURLType\", \"USCR\")") && tp.Contains("SecSet(&d, \"URISeg4\", \"IScript_Two\")"),
            "update: component -> iScript sets USCR and the four segments");
        Dump("is-cref-switch.pcode", tp);
        // And back.
        var toComp = Plan(cref, CrefPath, crefSynced, crefSynced.Replace("  type: iscript\n  iscript: WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_One\n",
            "  type: component\n  menu: ZZ_MENU\n  component: ZZ_COMP\n  market: GBL\n"));
        Show(toComp, "iscript -> component");
        Check(toComp.Problems.Any(p => p.Contains("c/ZZ_MENU.ZZ_COMP.GBL")), "update: iScript -> a component whose URL another cref uses: a problem naming the URL");
        var toComp2 = Plan(cref, CrefPath, crefSynced, crefSynced.Replace("  type: iscript\n  iscript: WEBLIB_ZZ.ISCRIPT1.FieldFormula.IScript_One\n",
            "  type: component\n  menu: ZZ_MENU\n  component: ZZ_COMP2\n  market: GBL\n"));
        Show(toComp2, "iscript -> free component");
        string cp2 = toComp2.Program ?? "";
        Check(toComp2.CanApply && cp2.Contains("SecSet(&d, \"CrefURLType\", \"UPGE\")") && cp2.Contains("SecSet(&d, \"URISeg4\", \" \")")
              && cp2.Contains("SecSet(&d, \"URLLogical\", \"c/ZZ_MENU.ZZ_COMP2.GBL\")") && cp2.Contains("PORTAL_CREF_URLT = :3"),
            "update: iScript -> component sets UPGE, URISeg4 ' ', the c/ URL, and reads back the URL type");

        // ---------------------------------------------------------------- docs the agent reads
        var asm = typeof(ManagedDefinitions).Assembly;
        string Resource(string name)
        {
            using var stream = typeof(AppRefiner.ProjectSync.SyncYaml).Assembly.GetManifestResourceStream("ProjectSyncSchemas." + name)!;
            return new StreamReader(stream).ReadToEnd();
        }
        string plSchema = Resource("permission_list.schema.json"), crefSchema = Resource("portal_content_reference.schema.json");
        Check(!plSchema.Contains("Changes to web_libraries") && !plSchema.Contains("Not applied yet: changes are refused.\", \"items\": {\n        \"type\": \"object\",\n        \"additionalProperties\": false,\n        \"required\": [\"weblib\"")
              && plSchema.Contains("web_libraries") && System.Text.RegularExpressions.Regex.IsMatch(plSchema, "\"web_libraries\"[^\\]]*Applied"),
            "permission_list schema: web_libraries are applied");
        Check(crefSchema.Contains("type: iscript") && !crefSchema.Contains("create (component targets only)"), "content reference schema: iScript targets are created");
        string guide = (string)typeof(AppRefiner.ProjectSync.SyncYaml).Assembly.GetType("AppRefiner.ProjectSync.SyncGuide")!.GetProperty("Text", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        Check(!guide.Contains("permission list's `web_libraries` and `component_interfaces`"), "guide: web_libraries no longer listed as not applied");
        Check(guide.Contains("iScript") && guide.Contains("web_libraries") && guide.Contains("type: iscript") && guide.Contains("FieldFormula.pcode"),
            "guide: a line on shipping an iScript (program, web_libraries, optional iScript content reference)");
        return fails;
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>();
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
