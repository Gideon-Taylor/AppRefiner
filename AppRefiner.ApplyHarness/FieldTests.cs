using AppRefiner.CodeAssist.Managed;

static class FieldTests
{
    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var db = FakeDb.Create(new()
        {
            ["PSDBFIELD"] = new()
            {
                R("FIELDNAME", "ZZ_OLD", "FIELDTYPE", "0", "LENGTH", "10", "DECIMALPOS", "0"),
                R("FIELDNAME", "ZZ_AMT", "FIELDTYPE", "3", "LENGTH", "11", "DECIMALPOS", "2"),
                R("FIELDNAME", "ZZ_USED", "FIELDTYPE", "0", "LENGTH", "5", "DECIMALPOS", "0"),
            },
            ["PSRECFIELD"] = new() { R("RECNAME", "ZZ_REC1", "FIELDNAME", "ZZ_USED"), R("RECNAME", "ZZ_REC2", "FIELDNAME", "ZZ_USED") },
        });
        var type = new FieldDefinitionChanges();
        var files = new Dictionary<string, string>();
        var changed = new HashSet<string>();
        ManagedPlan Plan(string path, string? before, string? after) =>
            type.Plan(new ManagedContext(path, before, after, db, p => files.TryGetValue(p, out var t) ? t : null, changed.Contains));
        void Show(ManagedPlan p, string title)
        {
            Console.WriteLine($"---- {title}: {p.Action} canApply={p.CanApply} nothing={p.NothingToDo}");
            foreach (var x in p.Problems) Console.WriteLine("  problem: " + x);
            foreach (var x in p.Waiting) Console.WriteLine($"  waiting: {x.Message} (by {x.SatisfiedBy})");
            foreach (var x in p.Warnings) Console.WriteLine("  note: " + x);
            foreach (var x in p.Operations) Console.WriteLine("  op: " + x);
            if (p.AfterApply != null) Console.WriteLine("  after: " + p.AfterApply);
        }

        string create = "field: ZZ_NEW\ntype: char\nlength: 12\ndescription: A new field\nlabels:\n- id: ZZ_NEW\n  long: New Field\n  short: New\n  default: true\n- id: ZZ_NEW_ALT\n  long: Alternate\n  short: Alt\n";
        var p1 = Plan("fields/ZZ_NEW.yaml", null, create);
        Show(p1, "create char");
        Check(p1.CanApply && p1.Program!.Contains("CreateField(\"ZZ_NEW\", 0, 12, 0"), "create char");

        var p2 = Plan("fields/ZZ_N2.yaml", null, "field: ZZ_N2\ntype: signed_number\nlength: 11\ndecimals: 2\nlabels:\n- id: ZZ_N2\n  long: Amount\n  short: Amt\n");
        Show(p2, "create signed 7.2");
        Check(p2.CanApply && p2.Program!.Contains("CreateField(\"ZZ_N2\", 3, 11, 2"), "signed number keeps stored length 11");

        var p3 = Plan("fields/ZZ_N3.yaml", null, "field: ZZ_N3\ntype: long\nlabels: []\n");
        Check(p3.Problems.Any(x => x.Contains("label")), "create without label refused");
        Check(Plan("fields/ZZ_OLD.yaml", null, create.Replace("ZZ_NEW", "ZZ_OLD")).Problems.Any(x => x.Contains("already exists")), "create of existing refused");

        string old = "field: ZZ_OLD\ntype: char\nlength: 10\nformat: 0\ndescription: Old\nlabels:\n- id: ZZ_OLD\n  long: Old\n  short: Old\n  default: true\n- id: ZZ_GONE\n  long: Gone\n  short: Gone\n";
        string upd = "field: ZZ_OLD\ntype: char\nlength: 20\nformat: 0\ndescription: Old, longer\nlabels:\n- id: ZZ_OLD\n  long: Old Field\n  short: Old\n- id: ZZ_NEWLBL\n  long: Brand new\n  short: New\n  default: true\n";
        var p4 = Plan("fields/ZZ_OLD.yaml", old, upd);
        Show(p4, "update");
        Check(p4.CanApply && p4.Program!.Contains("DeleteFieldLabel(\"ZZ_OLD\", \"ZZ_GONE\")") && p4.Program.Contains("UpsertFieldLabel(\"ZZ_OLD\", \"ZZ_NEWLBL\", \"Brand new\", \"New\", True)"), "update size, labels, default");

        Check(Plan("fields/ZZ_OLD.yaml", old, old.Replace("type: char", "type: date")).Problems.Any(x => x.StartsWith("type")), "type change refused");
        Check(Plan("fields/ZZ_OLD.yaml", old, old + "translate_values:\n- value: A\n  effective_date: 1900-01-01\n  status: active\n  long: Active\n  short: Act\n").Problems.Any(x => x.Contains("translate_values") && x.Contains("length 10")), "translate values on a length-10 field refused (4 or less)");
        var p5 = Plan("fields/ZZ_OLD.yaml", old, old.Replace("format: 0", "format: 3"));
        Check(p5.CanApply && p5.Program!.Contains("\"Format\"") && p5.Operations.Any(o => o.Contains("format to 3")), "format only: applied (UpdateField Format)");
        Check(Plan("fields/ZZ_OLD.yaml", old, old.Replace("  default: true\n", "").Replace("- id: ZZ_OLD\n  long: Old\n  short: Old\n", "")).Problems.Any(x => x.Contains("default")), "removing the default label needs another default");

        var p6 = Plan("fields/ZZ_USED.yaml", "field: ZZ_USED\ntype: char\nlength: 5\nlabels:\n- id: ZZ_USED\n  long: U\n  short: U\n", null);
        Show(p6, "delete used, no record changes");
        Check(p6.Problems.Any(x => x.Contains("ZZ_REC1")), "delete of used field refused");
        files["records/ZZ_REC1/record.yaml"] = "record: ZZ_REC1\ntype: table\nfields:\n- name: OPRID\n";
        files["records/ZZ_REC2/record.yaml"] = "record: ZZ_REC2\ntype: table\nfields:\n- name: OPRID\n";
        changed.Add("records/ZZ_REC1/record.yaml"); changed.Add("records/ZZ_REC2/record.yaml");
        var p7 = Plan("fields/ZZ_USED.yaml", "field: ZZ_USED\ntype: char\nlength: 5\nlabels:\n- id: ZZ_USED\n  long: U\n  short: U\n", null);
        Show(p7, "delete used, records dropping it");
        Check(p7.Waiting.Count == 2 && p7.Problems.Count == 0, "delete waits for the record changes");
        var p8 = Plan("fields/ZZ_OLD.yaml", old, null);
        Check(p8.CanApply && p8.Program!.Contains("DeleteField(\"ZZ_OLD\")"), "unused field deletes");

        // a record needing a new field says which file would create it
        var rec = new RecordDefinitionChanges().Plan(new ManagedContext("records/ZZ_R/record.yaml", null,
            "record: ZZ_R\ntype: table\nfields:\n- name: ZZ_BRAND_NEW\n  key: true\n", db, _ => null));
        Check(rec.Waiting.Count == 1 && rec.Waiting[0].SatisfiedBy == "fields/ZZ_BRAND_NEW.yaml", "record waits on fields/ZZ_BRAND_NEW.yaml");
        return fails;
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
