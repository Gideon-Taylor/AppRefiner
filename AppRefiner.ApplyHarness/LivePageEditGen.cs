using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync.Handlers;

// Task 8 live programs: planned against a dump of the live tables (pgm/c8-dump.template output), so the plan sees exactly what's stored.
// Usage: rec2 c8 <step> <dump.tsv> <out.pcode>
static class LivePageEditGen
{
    public const string Sec = "page: ZZ_C8_SEC\ntype: secondary\ndescription: C8 secondary\ncontrols:\n- static_text: C8 secondary text\n";
    public const string Pg = """
        page: ZZ_C8_PG
        description: C8 edit page
        controls:
        - group_box: C8 details
          at: [8, 8]
          size: [600, 110]
          controls:
          - edit_box: ZZ_D2_WRK.DESCR100
            at: [20, 36]
            size: [400, 20]
            label: C8 message
          - push_button: ZZ_D2_WRK.SAVE_PB
            at: [20, 72]
            size: [120, 24]
            label: C8 button
        - static_text: C8 static text
          at: [8, 126]
        - edit_box: ZZ_D2_WRK.DESCR100
          at: [8, 146]
          size: [200, 20]
          label: C8 first copy
        - edit_box: ZZ_D2_WRK.DESCR100
          at: [8, 176]
          size: [200, 20]
          label: C8 second copy
        - grid: ZZ_C8_GRID
          record: PSLANGUAGES
          at: [8, 206]
          size: [400, 108]
          label: C8 grid
          columns:
          - edit_box: PSLANGUAGES.LANGUAGE_CD
            size: [60, 15]
            display_control: true
          - edit_box: PSLANGUAGES.ISO_LOCALE
            size: [80, 15]
            display_only: true
            related_to: PSLANGUAGES.LANGUAGE_CD
        - push_button: ZZ_D2_WRK.SAVE_PB
          at: [8, 322]
          label: C8 add row
          action: scroll_action
          scroll_action: insert_row
          scroll: ZZ_C8_GRID
        - push_button: ZZ_D2_WRK.SAVE_PB
          at: [120, 322]
          label: C8 save
          action: toolbar_action
          toolbar_action: save
        - push_button: ZZ_D2_WRK.SAVE_PB
          at: [232, 322]
          label: C8 more
          action: secondary_page
          opens: ZZ_C8_SEC
        - static_text: C8 footer
          at: [8, 356]
        """;

    public const string Source = "PT_REC_GROUP_TABLE";

    public static void Run(string step, string dumpFile, string outFile)
    {
        var tables = Load(dumpFile);
        foreach (var t in new[] { "PSPNLDEFN", "PSPNLFIELD", "PSRECDEFN", "PSRECFIELD", "PSRECFIELDDB", "PSDBFIELD", "PSPNLGROUP", "PSPNLGRPDEFN", "PSPCMPROG", "PSSTYLSHEETDEFN", "PSCONTDEFN" })
            if (!tables.ContainsKey(t)) tables[t] = new();
        var db = FakeDb.Create(tables);
        var type = new PageChanges();
        string Baseline(string page)
        {
            string yaml = new PageSyncHandler().Export(page, db).First(f => f.RelativePath.EndsWith("page.yaml")).Content.Replace("\r\n", "\n");
            File.WriteAllText(Path.ChangeExtension(outFile, ".baseline.yaml"), yaml);
            return yaml;
        }
        string Edit(string text, string from, string to)
        {
            if (!text.Contains(from)) throw new InvalidOperationException($"step {step}: '{from}' isn't in the baseline");
            return text.Replace(from, to);
        }
        (string Page, string? Before, string? After) work = step switch
        {
            "create-sec" => ("ZZ_C8_SEC", null, Sec),
            "create-pg" => ("ZZ_C8_PG", null, Pg),
            "e1-relabel" => ("ZZ_C8_PG", Baseline("ZZ_C8_PG"), Edit(Baseline("ZZ_C8_PG"), "label: C8 button", "label: C8 pressed")),
            "e2-move" => ("ZZ_C8_PG", Baseline("ZZ_C8_PG"), Edit(Baseline("ZZ_C8_PG"), "  - edit_box: ZZ_D2_WRK.DESCR100\n    at: [20, 36]\n    size: [400, 20]\n",
                "  - edit_box: ZZ_D2_WRK.DESCR100\n    at: [24, 40]\n    size: [360, 20]\n")),
            "e3-add" => ("ZZ_C8_PG", Baseline("ZZ_C8_PG"), Edit(Baseline("ZZ_C8_PG"), "- static_text: C8 static text\n  at: [8, 126]\n",
                "- static_text: C8 static text\n  at: [8, 126]\n- static_text: C8 added text\n  at: [300, 126]\n")),
            "e4-delfirst" => ("ZZ_C8_PG", Baseline("ZZ_C8_PG"), Edit(Baseline("ZZ_C8_PG"), "- edit_box: ZZ_D2_WRK.DESCR100\n  at: [8, 146]\n  size: [200, 20]\n  label: C8 first copy\n", "")),
            "e5-rebind" => ("ZZ_C8_PG", Baseline("ZZ_C8_PG"), Edit(Baseline("ZZ_C8_PG"), "- edit_box: ZZ_D2_WRK.DESCR100\n  at: [8, 176]", "- edit_box: CS_CONT_SRCH_WK.EFF_STATUS\n  at: [8, 176]")),
            "e6-actions" => ("ZZ_C8_PG", Baseline("ZZ_C8_PG"), Edit(Edit(Edit(Baseline("ZZ_C8_PG"),
                    "scroll_action: insert_row", "scroll_action: delete_row"),
                    "  label: C8 add row\n", "  label: C8 delete row\n"),
                    "  scroll: ZZ_C8_GRID\n",
                    "  scroll: ZZ_C8_GRID\n- push_button: ZZ_D2_WRK.SAVE_PB\n  at: [8, 322]\n  label: C8 insert row\n  action: scroll_action\n  scroll_action: insert_row\n  scroll: ZZ_C8_GRID\n")
                .Replace("  at: [8, 322]\n  label: C8 delete row", "  at: [344, 322]\n  label: C8 delete row")
                .Replace("- static_text: C8 footer\n  at: [8, 356]\n", "- static_text: C8 footer\n  at: [8, 356]\n- push_button: ZZ_D2_WRK.SAVE_PB\n  at: [120, 356]\n  label: C8 previous\n  action: toolbar_action\n  toolbar_action: previous_in_list\n")),
            "r1-flags" => ("ZZ_C8_PG", Baseline("ZZ_C8_PG"), Edit(Edit(Edit(Edit(Baseline("ZZ_C8_PG"),
                    "    size: [400, 20]\n    label: C8 message\n", "    size: [400, 20]\n    label: C8 message\n    display_only: true\n"),
                    "    display_only: true\n    related_to: PSLANGUAGES.LANGUAGE_CD\n", ""),
                    "description: C8 edit page\n", "description: C8 edit page\nlong_description: C8 long words\n"),
                    "deferred_processing: true\n", "")),
            "r2-rebind-first" => ("ZZ_C8_PG", Baseline("ZZ_C8_PG"), Edit(Baseline("ZZ_C8_PG"), "  - edit_box: PSLANGUAGES.LANGUAGE_CD\n", "  - edit_box: PSLANGUAGES.DIRECTIONALITY\n")),
            "e7-relabel-default" => ("ZZ_C8_PG", Baseline("ZZ_C8_PG"), Edit(Baseline("ZZ_C8_PG"), "    label: Language Code\n", "    label: C8 code\n")),
            "e8-old-baseline" => ("ZZ_C8_PG", Old(Baseline("ZZ_C8_PG")), Edit(Old(Baseline("ZZ_C8_PG")), "- static_text: C8 footer\n", "- static_text: C8 footer\n  at: [8, 400]\n")),
            "c1-copy" => ("ZZ_C8_COPY", null, CopyOf(Baseline(Source))),
            "c2-copy-relabel" => ("ZZ_C8_COPY", Baseline("ZZ_C8_COPY"), RelabelFirst(Baseline("ZZ_C8_COPY"))),
            "d-pg" => ("ZZ_C8_PG", "page: ZZ_C8_PG\n", null),
            "d-copy" => ("ZZ_C8_COPY", "page: ZZ_C8_COPY\n", null),
            "d-sec" => ("ZZ_C8_SEC", "page: ZZ_C8_SEC\n", null),
            "d-p1" => ("ZZ_C8_P1", "page: ZZ_C8_P1\n", null),
            _ => throw new ArgumentException(step),
        };
        if (work.After != null) File.WriteAllText(Path.ChangeExtension(outFile, ".after.yaml"), work.After);
        var p = type.Plan(new ManagedContext(PageSyncHandler.PathFor(work.Page), work.Before, work.After, db, _ => null, _ => false, _ => new List<string>()));
        Console.WriteLine($"c8 {step}: canApply={p.CanApply} nothing={p.NothingToDo}");
        foreach (var x in p.Problems) Console.WriteLine("  problem: " + x);
        foreach (var x in p.Waiting) Console.WriteLine("  waiting: " + x.Message);
        foreach (var x in p.Warnings) Console.WriteLine("  warning: " + x);
        foreach (var x in p.Operations) Console.WriteLine("  op: " + x);
        string res = Path.ChangeExtension(outFile, ".res").Replace('\\', '/');
        File.WriteAllText(outFile, (p.Program ?? "Local string &result = \"NO PROGRAM\";\n") +
            $"\nLocal File &arOut = GetFile(\"{res}\", \"W\", %FilePath_Absolute);\n&arOut.WriteLine(&result);\n&arOut.Close();\n");
    }

    /// <summary>The file as a sync before at / size were written would have it.</summary>
    static string Old(string yaml) => System.Text.RegularExpressions.Regex.Replace(yaml, @"^\s*(at|size): \[[^\]]*\]\n", "", System.Text.RegularExpressions.RegexOptions.Multiline);

    /// <summary>The delivered page's synced file as a new page: renamed, read-only keys dropped.</summary>
    static string CopyOf(string yaml)
    {
        var lines = yaml.Split('\n').ToList();
        var keep = new List<string>();
        bool skipping = false;
        foreach (var line in lines)
        {
            if (line.StartsWith("#")) continue;
            if (line.Length > 0 && !line.StartsWith(" ") && !line.StartsWith("-"))
                skipping = line.StartsWith("owner_id:") || line.StartsWith("used_by:") || line.StartsWith("embedded_in:");
            if (skipping) continue;
            if (line.TrimStart().StartsWith("field_use_code:")) continue;
            keep.Add(line);
        }
        return string.Join("\n", keep).Replace($"page: {Source}", "page: ZZ_C8_COPY")
            .Replace("description: ", "description: C8 copy of ");
    }

    /// <summary>Relabels the first labelled push button or edit box.</summary>
    static string RelabelFirst(string yaml)
    {
        var m = System.Text.RegularExpressions.Regex.Match(yaml, @"(- (edit_box|push_button): [^\n]+\n(?:\s+[a-z_]+: [^\n]*\n)*?\s+label: )([^\n]*)\n");
        if (!m.Success) throw new InvalidOperationException("no label to change");
        return yaml.Remove(m.Groups[3].Index, m.Groups[3].Length).Insert(m.Groups[3].Index, "C8 relabelled");
    }

    static Dictionary<string, List<Dictionary<string, string>>> Load(string file)
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>>(StringComparer.OrdinalIgnoreCase);
        List<Dictionary<string, string>>? rows = null;
        string[]? header = null;
        foreach (var raw in File.ReadAllLines(file))
        {
            if (raw.StartsWith("## "))
            {
                rows = new();
                tables[raw[3..].Trim()] = rows;
                header = null;
                continue;
            }
            if (rows == null) continue;
            var cells = raw.Split('\t');
            if (header == null) { header = cells; continue; }
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < header.Length; i++) d[header[i]] = i < cells.Length ? cells[i].Trim() : "";
            rows.Add(d);
        }
        return tables;
    }
}
