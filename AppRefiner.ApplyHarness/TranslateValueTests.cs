using AppRefiner.CodeAssist.Managed;

/// <summary>Field translate values (PSXLATITEM via TranslateDefn), field format / owner id, and the page drop-down check.</summary>
static class TranslateValueTests
{
    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var db = FakeDb.Create(new()
        {
            ["PSDBFIELD"] = new()
            {
                R("FIELDNAME", "ZZ_XL_PAY", "FIELDTYPE", "0", "LENGTH", "4", "DECIMALPOS", "0", "FORMAT", "0"),
                R("FIELDNAME", "ZZ_XL_NONE", "FIELDTYPE", "0", "LENGTH", "2", "DECIMALPOS", "0", "FORMAT", "0"),
                R("FIELDNAME", "ZZ_XL_TEXT", "FIELDTYPE", "0", "LENGTH", "30", "DECIMALPOS", "0", "FORMAT", "0"),
            },
            ["PSXLATITEM"] = new()
            {
                R("FIELDNAME", "ZZ_XL_PAY", "FIELDVALUE", "CASH"), R("FIELDNAME", "ZZ_XL_PAY", "FIELDVALUE", "CHK"),
                R("FIELDNAME", "OBJECTOWNERID", "FIELDVALUE", "PPT"),
            },
            ["PSXLATDEFN"] = new() { R("FIELDNAME", "ZZ_XL_PAY") },
        });
        var type = new FieldDefinitionChanges();
        var files = new Dictionary<string, string>();
        var changed = new HashSet<string>();
        ManagedPlan Plan(string path, string? before, string? after) =>
            type.Plan(new ManagedContext(path, before, after, db, p => files.TryGetValue(p, out var t) ? t : null, changed.Contains));
        void Show(ManagedPlan p, string title)
        {
            Console.WriteLine($"---- {title}: {p.Action} canApply={p.CanApply} nothing={p.NothingToDo} selfCommits={p.SelfCommits}");
            foreach (var x in p.Problems) Console.WriteLine("  problem: " + x);
            foreach (var x in p.Warnings) Console.WriteLine("  note: " + x);
            foreach (var x in p.Operations) Console.WriteLine("  op: " + x);
        }
        string Tv(string value, string longName, string shortName, string date = "1900-01-01", string status = "active") =>
            $"- value: \"{value}\"\n  effective_date: {date}\n  status: {status}\n  long: {longName}\n  short: {shortName}\n";
        string NewField(string name, string length, string translates, string extra = "") =>
            $"field: {name}\ntype: char\nlength: {length}\n{extra}labels:\n- id: {name}\n  long: Pay Method\n  short: Pay\n  default: true\n" +
            (translates.Length > 0 ? "translate_values:\n" + translates : "");

        // ---- create with translate values: one Apply, after the field's save
        var c1 = Plan("fields/ZZ_XL_NEW.yaml", null, NewField("ZZ_XL_NEW", "4", Tv("CASH", "Cash \"quoted\"", "Cash") + Tv("CHK", "Cheque", "Chq")));
        Show(c1, "create with translate values");
        string cp = c1.Program ?? "";
        Check(c1.CanApply, "create with translate values: applyable");
        Check(cp.Contains("import %metadata:TranslateDefn:*;") && cp.Contains("CreateDefn()") && cp.Contains("SaveNewDefn()"), "create: TranslateDefn CreateDefn + SaveNewDefn");
        Check(cp.IndexOf("CreateField(") >= 0 && cp.IndexOf("ArSaveTranslates(&arPass)") > cp.LastIndexOf("CreateField("), "create: translate step after the field's create");
        Check(cp.Contains("\"Cash \"\"quoted\"\"\"") && cp.Contains("Date3(1900, 1, 1)"), "create: names escaped with Str, dates as Date3");
        Check(cp.Contains("PSXLATITEM") && cp.Contains("%DateIn(:3)"), "create: PSXLATITEM read-back per row");
        Check(c1.Operations.Any(o => o.Contains("CASH") && o.Contains("Cheque") == false) && c1.Operations.Any(o => o.Contains("CHK")), "create: an operation per value");
        Check(!c1.SelfCommits, "create: SaveNewDefn doesn't commit by itself");
        Check(!cp.Contains("INSERT") && !cp.Contains("DELETE FROM") && !cp.Contains("UPDATE PS"), "create: no SQL writes");

        var defaults = Plan("fields/ZZ_XL_D.yaml", null, NewField("ZZ_XL_D", "1", "- value: \"Y\"\n  long: Yes\n  short: Yes\n"));
        Show(defaults, "effective_date / status left out");
        Check(defaults.CanApply && (defaults.Program ?? "").Contains("Date3(1900, 1, 1)") && (defaults.Program ?? "").Contains("\"A\""), "effective_date defaults to 1900-01-01, status to active");

        // ---- create: refusals
        Check(Plan("fields/ZZ_XL_L.yaml", null, NewField("ZZ_XL_L", "10", Tv("A", "A", "A"))).Problems.Any(p => p.Contains("4")), "translate values on a char longer than 4: refused");
        Check(Plan("fields/ZZ_XL_S.yaml", null, NewField("ZZ_XL_S", "2", Tv("ABC", "A", "A"))).Problems.Any(p => p.Contains("ABC") && p.Contains("2")), "value longer than the field: refused");
        Check(Plan("fields/ZZ_XL_N.yaml", null, "field: ZZ_XL_N\ntype: number\nlength: 3\nlabels:\n- id: ZZ_XL_N\n  long: N\n  short: N\ntranslate_values:\n" + Tv("1", "One", "One"))
              .Problems.Any(p => p.Contains("char")), "translate values on a number: refused");
        Check(Plan("fields/ZZ_XL_U.yaml", null, NewField("ZZ_XL_U", "4", Tv("A", "A", "A") + Tv("A", "B", "B"))).Problems.Any(p => p.Contains("more than once")), "duplicate value + date: refused");
        Check(Plan("fields/ZZ_XL_U.yaml", null, NewField("ZZ_XL_U", "4", Tv("A", "A", "A") + Tv("A", "B", "B", "2020-01-01"))).CanApply, "same value, another date: fine");
        Check(Plan("fields/ZZ_XL_U.yaml", null, NewField("ZZ_XL_U", "4", Tv("A", new string('x', 31), "A"))).Problems.Any(p => p.Contains("30")), "long name over 30: refused");
        Check(Plan("fields/ZZ_XL_U.yaml", null, NewField("ZZ_XL_U", "4", Tv("A", "A", new string('x', 11)))).Problems.Any(p => p.Contains("10")), "short name over 10: refused");
        Check(Plan("fields/ZZ_XL_U.yaml", null, NewField("ZZ_XL_U", "4", Tv("A", "A", "A", "2020-13-45"))).Problems.Any(p => p.Contains("effective_date")), "bad date: refused");
        Check(Plan("fields/ZZ_XL_U.yaml", null, NewField("ZZ_XL_U", "4", Tv("A", "A", "A", "1900-01-01", "maybe"))).Problems.Count > 0, "bad status: refused");
        Check(Plan("fields/ZZ_XL_U.yaml", null, NewField("ZZ_XL_U", "4", Tv("", "A", "A"))).Problems.Any(p => p.Contains("value")), "empty value: refused");

        // ---- update: add, change names / status, remove
        string Synced(string translates) => NewField("ZZ_XL_PAY", "4", translates, "format: 0\n");
        string before = Synced(Tv("CASH", "Cash", "Cash") + Tv("CHK", "Cheque", "Chq"));
        var u1 = Plan("fields/ZZ_XL_PAY.yaml", before, Synced(Tv("CASH", "Cash payment", "Cash2", "1900-01-01", "inactive") + Tv("EFT", "Electronic", "EFT")));
        Show(u1, "update: change CASH, remove CHK, add EFT");
        string up = u1.Program ?? "";
        Check(u1.CanApply, "update: applyable");
        Check(up.Contains("GetDefnToUpdate(create %metadata:Key(Key:Class_Field, \"ZZ_XL_PAY\"))"), "update: GetDefnToUpdate by field");
        Check(up.Contains("Delete_Fvt(&i)") && up.Contains("Append_Fvt(&d.Count_Fvt)") && up.Contains("\"Cash payment\"") && up.Contains("\"I\""), "update: delete, append, in-place edit");
        Check(up.Contains("UpdateDefn()") && up.Contains("&saved = True;") && up.Contains("saved (the save commits), but"), "update: saved marker after UpdateDefn");
        Check(u1.SelfCommits, "update: UpdateDefn can commit by itself (plan says so)");
        Check(u1.Warnings.Any(w => w.Contains("CHK") && w.Contains("inactive")), "remove: warns that stored data may use it, suggests inactive");
        Check(u1.Operations.Any(o => o.Contains("CHK") && o.StartsWith("Remove")) && u1.Operations.Any(o => o.Contains("EFT") && o.StartsWith("Add")) &&
              u1.Operations.Any(o => o.Contains("CASH") && o.StartsWith("Change")), "update: operations say add / change / remove");
        Check(up.Contains("If Not &go Then"), "update: translate step skipped when an earlier step failed");
        Check(up.Contains("&val = RTrim(&v.FieldValue);") && !up.Contains("If RTrim(&v.FieldValue)"), "update: row key read before any delete (live: a deleted row's object is no longer valid)");

        var u2 = Plan("fields/ZZ_XL_PAY.yaml", before, Synced(""));
        Show(u2, "update: remove all");
        Check(u2.CanApply && (u2.Program ?? "").Contains("UpdateDefn()") && (u2.Program ?? "").Contains("Delete_Fvt"), "remove all: UpdateDefn with no rows left");

        var u3 = Plan("fields/ZZ_XL_NONE.yaml", NewField("ZZ_XL_NONE", "2", "", "format: 0\n"), NewField("ZZ_XL_NONE", "2", Tv("Y", "Yes", "Yes") + Tv("N", "No", "No"), "format: 0\n"));
        Show(u3, "update: first values on an existing field");
        Check(u3.CanApply && (u3.Program ?? "").Contains("SaveNewDefn()") && !u3.SelfCommits, "first values on an existing field: CreateDefn + SaveNewDefn");

        var u4 = Plan("fields/ZZ_XL_PAY.yaml", before, before);
        Check(u4.NothingToDo, "unchanged: nothing to do");
        var u5 = Plan("fields/ZZ_XL_PAY.yaml", before, Synced(Tv("CASH", "Cash", "Cash", "2000-01-01") + Tv("CHK", "Cheque", "Chq")));
        Show(u5, "update: effective date change");
        Check(u5.CanApply && u5.Operations.Any(o => o.Contains("CASH") && o.Contains("2000-01-01")), "a new effective date is a remove + add (App Designer keys rows by value and date)");
        // ---- review round
        Check(u5.Operations.Any(o => o.StartsWith("Move translate value CASH from 1900-01-01 to 2000-01-01")) && !u5.Operations.Any(o => o.StartsWith("Remove")),
              "review 2: a date change is described as a move");
        Check(!u5.Warnings.Any(w => w.Contains("bare code")), "review 2: a moved value (still has a row) gets no stored-data warning");
        var u6 = Plan("fields/ZZ_XL_PAY.yaml", before.Replace("format: 0\n", "format: 6\n"), before.Replace("format: 0\n", ""));
        Check(u6.NothingToDo, "review 4: removing format: from the file isn't a change to 0");
        string old1899 = Synced(Tv("CASH", "Cash", "Cash", "1899-12-31") + Tv("CHK", "Cheque", "Chq"));
        var u7 = Plan("fields/ZZ_XL_PAY.yaml", old1899, Synced(Tv("CASH", "Cash", "Cash", "1899-12-31") + Tv("CHK", "Cheque!", "Chq")));
        Show(u7, "synced row before 1900");
        Check(!u7.Problems.Any(p => p.Contains("Re-sync")), "review 6: a synced row dated before 1900 still reads");
        var u8 = Plan("fields/ZZ_XL_PAY.yaml", before, before.Replace("length: 4", "length: 3"));
        Show(u8, "shrink a field with values");
        Check(u8.Problems.Any(p => p.Contains("CASH") && p.Contains("3")), "review 7: shrinking the field below a value is refused even when translate_values didn't change");
        Check(Plan("fields/ZZ_XL_PW.yaml", null, "field: ZZ_XL_PW\ntype: char\nlength: 16\nformat: 7\nlabels:\n- id: ZZ_XL_PW\n  long: P\n  short: P\n").CanApply,
              "review 1: format 7 (raw binary) is offered for char");
        string Bare(string n, int len) => $"field: {n}\ntype: char\nlength: {len}\nlabels:\n- id: {n}\n  long: X\n  short: X\n";
        bool Upper(string n, int len) => Plan($"fields/{n}.yaml", null, Bare(n, len)).Warnings.Any(w => w.Contains("upper"));
        Check(!Upper("ZZ_XL_RECNAME", 15) && !Upper("ZZ_XL_NAME", 4) && Upper("ZZ_XL_CUST_NAME", 15) && Upper("ZZ_XL_DESCR", 10) && Upper("ZZ_XL_CODE", 20),
              "review 9: free-text guess: a whole _NAME/_DESCR... word with length 10+, or length 20+; not RECNAME-style codes or short fields");

        // ---- format / owner id
        var f1 = Plan("fields/ZZ_XL_TX.yaml", null, "field: ZZ_XL_TX\ntype: char\nlength: 30\nformat: 6\nowner_id: PPT\nlabels:\n- id: ZZ_XL_TX\n  long: Text\n  short: Text\n");
        Show(f1, "create mixed case");
        Check(f1.CanApply && (f1.Program ?? "").Contains("CreateField(\"ZZ_XL_TX\", 0, 30, 0") && (f1.Program ?? "").Contains(", 6, \"PPT\")"), "create: format and owner id passed to CreateField");
        Check(!f1.Warnings.Any(w => w.Contains("format")), "create with format: no format warning");
        var f2 = Plan("fields/ZZ_XL_COMMENT.yaml", null, "field: ZZ_XL_COMMENT\ntype: char\nlength: 100\nlabels:\n- id: ZZ_XL_COMMENT\n  long: Comment\n  short: Comment\n");
        Show(f2, "create free text without format");
        Check(f2.CanApply && f2.Warnings.Any(w => w.Contains("upper") && w.Contains("format: 6")), "free text without format: warns it will be upper case");
        Check((f2.Program ?? "").Contains("CreateField(\"ZZ_XL_COMMENT\", 0, 100, 0") && (f2.Program ?? "").Contains(", 0, \"\")"), "no format: 0 (upper case, App Designer's default)");
        Check(!Plan("fields/ZZ_XL_C2.yaml", null, NewField("ZZ_XL_C2", "2", "")).Warnings.Any(w => w.Contains("upper")), "a short code field: no upper-case warning");
        Check(Plan("fields/ZZ_XL_TX.yaml", null, "field: ZZ_XL_TX\ntype: char\nlength: 30\nformat: 99\nlabels:\n- id: ZZ_XL_TX\n  long: T\n  short: T\n").Problems.Any(p => p.Contains("format")), "format 99: refused");
        Check(Plan("fields/ZZ_XL_TX.yaml", null, "field: ZZ_XL_TX\ntype: date\nformat: 6\nlabels:\n- id: ZZ_XL_TX\n  long: T\n  short: T\n").Problems.Any(p => p.Contains("format")), "mixed case on a date: refused");
        Check(Plan("fields/ZZ_XL_TX.yaml", null, "field: ZZ_XL_TX\ntype: char\nlength: 30\nowner_id: NOPE\nlabels:\n- id: ZZ_XL_TX\n  long: T\n  short: T\n").Problems.Any(p => p.Contains("owner_id")), "unknown owner id: refused");

        string text = "field: ZZ_XL_TEXT\ntype: char\nlength: 30\nformat: 0\nlabels:\n- id: ZZ_XL_TEXT\n  long: Text\n  short: Text\n  default: true\n";
        var f3 = Plan("fields/ZZ_XL_TEXT.yaml", text, text.Replace("format: 0", "format: 6"));
        Show(f3, "update format");
        Check(f3.CanApply && (f3.Program ?? "").Contains("\"Format\"") && (f3.Program ?? "").Contains("ArFieldIs("), "update: format through UpdateField, read back");
        Check(f3.Operations.Any(o => o.Contains("mixed case")), "update: operation names the format");
        var f4 = Plan("fields/ZZ_XL_TEXT.yaml", text, text.Replace("format: 0\n", "format: 0\nowner_id: PPT\n"));
        Check(f4.CanApply && (f4.Program ?? "").Contains("\"ObjectOwnerId\""), "update: owner id applied");
        var f4c = Plan("fields/ZZ_XL_TEXT.yaml", text.Replace("format: 0\n", "format: 0\nowner_id: PPT\n"), text);
        Show(f4c, "clear owner id");
        Check(f4c.CanApply && (f4c.Program ?? "").Contains("ArFieldIs(\"ZZ_XL_TEXT\", -1, \"\", True)") && (f4c.Program ?? "").Contains("OBJECTOWNERID = ' '"),
              "review 5: clearing owner_id is read back (OBJECTOWNERID = ' ')");
        var f5 = Plan("fields/ZZ_XL_TEXT.yaml", text, text.Replace("format: 0\n", "format: 0\nformat_length: 5\n"));
        Check(f5.NothingToDo && f5.Warnings.Any(w => w.Contains("format_length")), "format_length still not applied");

        // ---- page drop-down: pending translate values and translate_table_edit count
        var pdb = FakeDb.Create(new()
        {
            ["PSRECDEFN"] = new() { R("RECNAME", "ZZ_XL_WRK", "RECTYPE", "2") },
            ["PSRECFIELD"] = new()
            {
                R("RECNAME", "ZZ_XL_WRK", "FIELDNAME", "ZZ_XL_PAY", "USEEDIT", "0"),
                R("RECNAME", "ZZ_XL_WRK", "FIELDNAME", "ZZ_XL_STAT", "USEEDIT", "512"),
                R("RECNAME", "ZZ_XL_WRK", "FIELDNAME", "ZZ_XL_YN", "USEEDIT", "8192"),
                R("RECNAME", "ZZ_XL_WRK", "FIELDNAME", "ZZ_XL_OK", "USEEDIT", "512"),
                R("RECNAME", "ZZ_XL_WRK", "FIELDNAME", "ZZ_XL_INACT", "USEEDIT", "512"),
            },
            ["PSRECFIELDDB"] = new(),
            ["PSDBFIELD"] = new()
            {
                R("FIELDNAME", "ZZ_XL_PAY", "LENGTH", "4"), R("FIELDNAME", "ZZ_XL_STAT", "LENGTH", "1"), R("FIELDNAME", "ZZ_XL_YN", "LENGTH", "1"), R("FIELDNAME", "ZZ_XL_OK", "LENGTH", "1"),
                R("FIELDNAME", "ZZ_XL_INACT", "LENGTH", "1"),
            },
            ["PSXLATITEM"] = new() { R("FIELDNAME", "ZZ_XL_OK", "FIELDVALUE", "A", "EFF_STATUS", "A"), R("FIELDNAME", "ZZ_XL_INACT", "FIELDVALUE", "A", "EFF_STATUS", "I") },
            ["PSPNLDEFN"] = new(),
            ["PSCONTDEFN"] = new(),
        });
        var pfiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["records/ZZ_XL_WRK/record.yaml"] = "record: ZZ_XL_WRK\ntype: derived\nfields:\n- name: ZZ_XL_PAY\n  translate_table_edit: true\n- name: ZZ_XL_STAT\n  translate_table_edit: true\n- name: ZZ_XL_YN\n  yes_no_table_edit: true\n- name: ZZ_XL_OK\n  translate_table_edit: true\n- name: ZZ_XL_INACT\n  translate_table_edit: true\n",
            ["fields/ZZ_XL_PAY.yaml"] = NewField("ZZ_XL_PAY", "4", Tv("CASH", "Cash", "Cash")),
        };
        var pchanged = new HashSet<string>(pfiles.Keys, StringComparer.OrdinalIgnoreCase);
        string page = "page: ZZ_XL_PG\ndescription: XL\ncontrols:\n- drop_down: ZZ_XL_WRK.ZZ_XL_PAY\n- drop_down: ZZ_XL_WRK.ZZ_XL_STAT\n- drop_down: ZZ_XL_WRK.ZZ_XL_YN\n- drop_down: ZZ_XL_WRK.ZZ_XL_OK\n- drop_down: ZZ_XL_WRK.ZZ_XL_INACT\n";
        var pp = new PageChanges().Plan(new ManagedContext("pages/ZZ_XL_PG/page.yaml", null, page, pdb, p => pfiles.TryGetValue(p, out var t) ? t : null, pchanged.Contains,
            folder => pfiles.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList()));
        Show(pp, "page drop-downs");
        Check(!pp.Warnings.Any(w => w.Contains("ZZ_XL_PAY")), "drop-down: the agent's record.yaml translate_table_edit and fields file translate_values count");
        Check(pp.Warnings.Any(w => w.Contains("ZZ_XL_STAT") && w.Contains("translate_values")), "drop-down: translate edit with no translate values warns");
        Check(!pp.Warnings.Any(w => w.Contains("ZZ_XL_YN")) && !pp.Warnings.Any(w => w.Contains("ZZ_XL_OK")), "drop-down: Y/N edit, and translate edit with values: no warning");
        Check(pp.Warnings.Any(w => w.Contains("ZZ_XL_INACT") && w.Contains("translate_values")), "review 8: only inactive translate values: the list is empty, warns");
        pchanged.Remove("records/ZZ_XL_WRK/record.yaml");
        var pp2 = new PageChanges().Plan(new ManagedContext("pages/ZZ_XL_PG/page.yaml", null, page, pdb, p => pfiles.TryGetValue(p, out var t) ? t : null, pchanged.Contains,
            folder => pfiles.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList()));
        Check(pp2.Warnings.Any(w => w.Contains("ZZ_XL_PAY") && w.Contains("translate_table_edit")), "drop-down: values but no table edit on the record says translate_table_edit");
        return fails;
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
