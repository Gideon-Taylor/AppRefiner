using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync;

static class HtmlObjectTests
{
    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var tables = new Dictionary<string, List<Dictionary<string, string>>>
        {
            ["PSCONTDEFN"] = new() { R("CONTNAME", "ZZ_H", "CONTTYPE", "4", "ALTCONTNUM", "1"), R("CONTNAME", "ZZ_IMG", "CONTTYPE", "1", "ALTCONTNUM", "1") },
            ["PSPCMNAME"] = new(),
        };
        var db = FakeDb.Create(tables);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IManagedDefinition type = new HtmlObjectChanges();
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

        // ---- Ownership, registration, open target, project item; the HTML editor route is gone (style sheets keep theirs).
        Check(type.Owns("html/ZZ_H.html") && type.Owns("HTML/zz_h.HTML"), "HTML: owns html/*.html");
        Check(!type.Owns("html/sub/ZZ_H.html") && !type.Owns("html/ZZ_H.txt") && !type.Owns("style_sheets/ZZ_S.css") && !type.Owns("html/.html"),
            "HTML: doesn't own other files");
        Check(ManagedDefinitions.For("html/ZZ_H.html") is HtmlObjectChanges, "HTML: registered in ManagedDefinitions.All");
        Check(type.OpenTarget("ZZ_H") == "HTML.ZZ_H", "HTML: OpenTarget HTML.<name> (as the HTML editor target)");
        Check(type.ItemFor("html/ZZ_H.html") is { } item && item.ObjectType == ProjectObjectType.Html && item.Keys.Count == 2 &&
              item.Keys[0].ClassId == 90 && item.Keys[0].Value == "ZZ_H" && item.Keys[1].ClassId == 95 && item.Keys[1].Value == "4",
            "HTML: ItemFor = the HTML project item (HTML 90 + CONTTYPE 95 = 4, as PSPROJECTITEM has it)");
        Check(TextDefinition.FromPath("html/ZZ_H.html", out _) == null, "HTML: EditorTargets no longer routes html/*.html to the HTML editor");
        Check(TextDefinition.FromPath("style_sheets/ZZ_S.css", out _) is { Kind: TextKind.StyleSheet }, "HTML: style sheets still go to their editor");

        // ---- New HTML.
        string html = "<div class=\"x\">\r\n\tcafé € %Bind(:1) &amp; 'q'\r\n</div>\r\n";
        var create = Plan("html/ZZ_NEW.html", null, html);
        Show(create, "new html/ZZ_NEW.html");
        Check(create.CanApply && create.Operations.Contains("Create HTML definition ZZ_NEW") && create.Program!.Contains("CreateDefn()") &&
              create.Program.Contains("SaveNewDefn") && create.Program.Contains("\"ContType\", 4") && create.Program.Contains("\"AltContNum\", 1") &&
              create.Program.Contains("\"ContStrData\""),
            "HTML: new file creates it (ContentDefn CreateDefn, ContType 4, AltContNum 1, ContStrData, SaveNewDefn)");
        Check(create.AddsToProject, "HTML: a new definition is added to the project");
        Check(create.Program!.Contains("\"\"x\"\"") && !create.Program.Contains("\r") && create.Program.Contains("\"\tcafé €") &&
              !create.Program.Contains("Char(9)"),
            "HTML: text escaped (quotes doubled, no raw CR/LF, a tab kept in the literal, non-ASCII kept)");
        Check(create.Program.Contains("Char(13) | Char(10)") && HtmlObjectChanges.StoredForm("a\nb\r\nc") == "a\r\nb\r\nc",
            "HTML: stored with CRLF line endings (App Designer's own), whatever the file has");
        Check(create.Program.IndexOf("PSCONTDEFN", StringComparison.Ordinal) < create.Program.IndexOf("CreateDefn()", StringComparison.Ordinal),
            "HTML: create re-checks the name is free before CreateDefn");
        Check(create.Program.Contains("ContStrData") && create.Program.Contains("isn't what was saved"), "HTML: create reads the stored text back");
        Dump("ht-create.pcode", create.Program);
        var dup = Plan("html/ZZ_H.html", null, html);
        Check(!dup.CanApply && dup.Problems.Any(p => p.Contains("already exists")), "HTML: new file for an existing HTML definition: problem");
        var img = Plan("html/ZZ_IMG.html", null, html);
        Show(img, "new html named like an image");
        Check(!img.CanApply && img.Problems.Any(p => p.Contains("image")), "HTML: name taken by another content type (image): problem");
        Check(!Plan("html/ZZ_'X.html", null, html).CanApply && !Plan("html/ZZ-X.html", null, html).CanApply,
            "HTML: name outside ^[A-Z0-9_]+$ refused");
        var lower = Plan("html/zz_low.html", null, html);
        Check(lower.CanApply && lower.Name == "ZZ_LOW" && lower.Operations.Contains("Create HTML definition ZZ_LOW") && lower.Program!.Contains("\"ZZ_LOW\""),
            "fix 8: a lower-case file name is the upper-case HTML name (as SQL objects)");
        Check(!Plan("html/ZZ_'H.html", "<p>a</p>", "<p>b</p>").CanApply && !Plan("html/ZZ_'H.html", "<p>a</p>", null).CanApply,
            "fix 7: the name pattern holds for update and delete too");
        Check(!Plan("html/ZZ_NEW.html", null, "<p>a\0b</p>").CanApply, "fix 5: a NUL character is refused");
        Check(!Plan("html/ZZ_" + new string('A', 28) + ".html", null, html).CanApply, "HTML: name longer than 30 refused");
        Check(!Plan("html/ZZ_NEW.html", null, " \r\n ").CanApply, "HTML: empty text refused");

        // Long text: split into statements, each line's pieces at most 200 characters; within the hook's program limit.
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < 1500; i++) sb.Append($"<p id=\"p{i}\">Line {i} with some text to make it longer than a few bytes, \"quoted\" too.</p>\r\n");
        string big = sb.ToString();
        var large = Plan("html/ZZ_BIG.html", null, big);
        Check(large.CanApply && large.Program!.Length < HtmlObjectChanges.MaxProgramChars, $"HTML: {big.Length}-character text plans (program {large.Program?.Length} chars)");
        Check(HtmlObjectChanges.MaxProgramChars > 3_000_000 && HtmlObjectChanges.MaxProgramChars < AppRefiner.Database.SqlProxy.SqlProxyProtocol.MaxProgramChars,
            "fix 1: the program limit follows the hook's kMaxProgramChars (4M), with room for its epilogue");
        string thirdMb = string.Concat(Enumerable.Repeat(big, 3));
        Check(Plan("html/ZZ_BIG.html", null, thirdMb).CanApply, $"fix 1: a {thirdMb.Length}-character text (over the old 250,000 limit) plans");
        Check(AppRefiner.Database.SqlProxy.PeopleCodeProxy.ProgramErrorMessage("ExecPeopleCode: bad program text", 400_000).Contains("Rebuild the AppRefiner hook") &&
              AppRefiner.Database.SqlProxy.PeopleCodeProxy.ProgramErrorMessage("ExecPeopleCode: bad program text", 1000) == "ExecPeopleCode: bad program text",
            "fix 1: an old hook's refusal of a long program says to rebuild the hook (a short one keeps the hook's message)");
        Check(large.Program!.Split('\n').All(l => l.Length < 12000), "HTML: no single program line is huge (text built over several statements)");
        Dump("ht-big.pcode", large.Program);
        string huge = string.Concat(Enumerable.Repeat(big, 34));
        var tooBig = Plan("html/ZZ_HUGE.html", null, huge);
        Show(tooBig, "too large");
        Check(!tooBig.CanApply && tooBig.Problems.Any(p => p.Contains("too large")), "HTML: text whose program passes the hook's limit is refused");

        // ---- Edit.
        string synced = "<p>one</p>\r\n<p>two</p>\r\n";
        var update = Plan("html/ZZ_H.html", synced, "<p>one</p>\r\n<p>2</p>\r\n");
        Show(update, "edit html/ZZ_H.html");
        Check(update.CanApply && update.Operations.Contains("Update HTML definition ZZ_H") && update.Program!.Contains("GetDefnToUpdate") &&
              update.Program.Contains("UpdateDefn()") && update.Program.Contains("\"ContStrData\""),
            "HTML: edit updates it (GetDefnToUpdate, ContStrData, UpdateDefn)");
        Check(update.Program.Contains("&owner = &d.ObjectOwnerId") && update.Program.Contains("&descr = &d.Descr") &&
              update.Program.IndexOf("ArHtmlKept(\"ZZ_H\"", StringComparison.Ordinal) > update.Program.IndexOf("UpdateDefn()", StringComparison.Ordinal),
            "fix 2: the update reads OBJECTOWNERID and DESCR back (kept as they were)");
        Check(!update.AddsToProject || update.Action != ManagedAction.Create, "HTML: an edit isn't a project insert");
        Dump("ht-update.pcode", update.Program);
        Check(Plan("html/ZZ_H.html", synced, synced.Replace("\r\n", "\n")).NothingToDo, "HTML: line-ending-only edit is nothing to do");
        var gone = Plan("html/ZZ_GONE.html", synced, "<p>x</p>");
        Check(!gone.CanApply && gone.Problems.Count > 0, "HTML: edit of a definition no longer in the database: problem");
        Check(!Plan("html/ZZ_H.html", synced, "").CanApply, "HTML: emptied file refused (delete the file to delete it)");

        // ---- Delete.
        var delete = Plan("html/ZZ_H.html", synced, null);
        Show(delete, "delete html/ZZ_H.html");
        Check(delete.CanApply && delete.Operations.Contains("Delete HTML definition ZZ_H") && delete.Program!.Contains("DeleteDefn"),
            "HTML: deleted file deletes it (DeleteDefn)");
        Check(delete.Program.IndexOf("PSPCMNAME", StringComparison.Ordinal) >= 0 &&
              delete.Program.IndexOf("PSPCMNAME", StringComparison.Ordinal) < delete.Program.IndexOf("DeleteDefn(", StringComparison.Ordinal),
            "HTML: delete program re-checks references before DeleteDefn");
        Check(delete.Warnings.Count > 0, "HTML: delete warns that uses outside stored PeopleCode aren't checked");
        Dump("ht-delete.pcode", delete.Program);
        Check(Plan("html/ZZ_NONE.html", synced, null).NothingToDo, "HTML: delete of one already gone: nothing to do");
        Check(!Plan("html/ZZ_IMG.html", synced, null).CanApply, "HTML: delete never deletes another content type of that name");

        tables["PSPCMNAME"].Add(R("RECNAME", "HTML", "REFNAME", "ZZ_H", "OBJECTID1", "1", "OBJECTVALUE1", "ZZ_REC", "OBJECTID2", "2", "OBJECTVALUE2", "ZZ_FLD",
            "OBJECTID3", "12", "OBJECTVALUE3", "FieldFormula", "OBJECTID4", "0", "OBJECTVALUE4", " "));
        var referenced = Plan("html/ZZ_H.html", synced, null);
        Show(referenced, "delete while PeopleCode references it");
        Check(!referenced.CanApply && referenced.Problems.Any(p => p.Contains("ZZ_REC") && p.Contains("HTML.ZZ_H")),
            "HTML: delete while PSPCMNAME (RECNAME HTML) references it: problem");
        Check(referenced.Program == null, "HTML: refused delete has no program");
        string pcPath = "records/ZZ_REC/ZZ_FLD.FieldFormula.pcode";
        changed.Add(pcPath);
        files[pcPath] = "Function F() Returns string\n   Return \"x\";\nEnd-Function;\n";
        var dropRef = Plan("html/ZZ_H.html", synced, null);
        Show(dropRef, "delete when the agent's edit drops the reference");
        Check(dropRef.Problems.Count == 0 && dropRef.Waiting.Count == 1 && dropRef.Waiting[0].SatisfiedBy == pcPath,
            "HTML: delete waits on the agent's program file that drops HTML.ZZ_H");
        files[pcPath] = "Function F() Returns string\n   Return GetHTMLText(HTML.ZZ_H);\nEnd-Function;\n";
        Check(!Plan("html/ZZ_H.html", synced, null).CanApply, "HTML: delete refused when the agent's version still uses HTML.ZZ_H");
        changed.Clear(); files.Clear(); tables["PSPCMNAME"].Clear();

        // ---- UpdateDefn commits by itself (live: a rolled-back update kept its text): the update program marks what fails after it.
        Check(!type.SelfCommits && update.SelfCommits && !create.SelfCommits && !delete.SelfCommits,
            "final-fix-2: only the HTML update self-commits (UpdateDefn commits by itself); create and delete don't");
        int updateAt = update.Program!.IndexOf("&d.UpdateDefn()", StringComparison.Ordinal);
        Check(update.Program.Contains("&saved = True") && update.Program.IndexOf(ManagedApplier.SavedMarker, updateAt, StringComparison.Ordinal) > updateAt &&
              update.Program.Contains("If &saved Then"),
            "self-commit: the update program says \"saved (the save commits), but\" for anything failing after UpdateDefn (catch too)");
        Check(!create.Program!.Contains(ManagedApplier.SavedMarker) && !delete.Program!.Contains(ManagedApplier.SavedMarker),
            "self-commit: create and delete don't commit by themselves (live): no marker, their failures roll back");
        tables["PSCONTDEFN"].Add(R("CONTNAME", "ZZ_BOTH", "CONTTYPE", "4", "ALTCONTNUM", "1"));
        tables["PSCONTDEFN"].Add(R("CONTNAME", "ZZ_BOTH", "CONTTYPE", "1", "ALTCONTNUM", "1"));
        var both = Plan("html/ZZ_BOTH.html", "<p>a</p>", null);
        Show(both, "delete a name that's also an image");
        Check(!both.CanApply && both.Problems.Any(p => p.Contains("image")), "mixed name: deleting HTML whose name is also an image is refused");
        Check(Plan("html/ZZ_BOTH.html", "<p>a</p>", "<p>b</p>").CanApply, "mixed name: its HTML can still be edited");

        // ---- fix 5: TextFunction re-assembled in C# gives the text back exactly.
        string q200 = new string('a', 199) + "\"" + new string('b', 250);
        string sur200 = new string('a', 199) + "\U0001F600" + new string('c', 10);
        foreach (var (label, sample) in new[]
        {
            ("quote at the 200th character", q200),
            ("surrogate pair across the 200-character boundary", sur200),
            ("tab, CRLF, bell, no final newline", "a\tb\r\nc\u0007d\r\n\r\nend"),
            ("quotes only", "\"\"\"\""),
            ("long mixed", string.Concat(Enumerable.Repeat("<p class=\"x\">\tcafé 😀 '' \"q\"</p>\r\n", 300)) + "tail"),
        })
        {
            string fn = HtmlObjectChanges.TextFunction(sample);
            string back = Reassemble(fn);
            bool literalsShort = System.Text.RegularExpressions.Regex.Matches(fn, "\"((?:[^\"]|\"\")*)\"").All(m => m.Groups[1].Value.Replace("\"\"", "\"").Length <= 201);
            Check(back == sample && literalsShort, $"fix 5: TextFunction re-assembles exactly ({label})");
        }

        // ---- fix 9: an SQL object or HTML open in App Designer: a warning (saving that window would put the old text back).
        var openHtml = new List<AppRefiner.LiveProject.OpenDefinition>
        {
            new() { Title = "ZZ_H (HTML)", Keys = new List<AppRefiner.LiveProject.LiveProjectKey> { new(90, "ZZ_H"), new(95, "4") } },
        };
        var openSqlByCaption = new List<AppRefiner.LiveProject.OpenDefinition> { new() { Title = "ZZ_X.0 (SQL Definition)" } };
        string? w1 = ReviewPlanner.OpenDefinitionWarning(update, "html/ZZ_H.html", openHtml);
        Check(w1 != null && w1.Contains("open in App Designer"), "fix 9: HTML open in App Designer (keys): warning");
        Check(ReviewPlanner.OpenDefinitionWarning(update, "html/ZZ_H.html", new List<AppRefiner.LiveProject.OpenDefinition> { new() { Title = "ZZ_H (HTML)" } }) != null,
            "fix 9: HTML open in App Designer (caption only): warning");
        Check(ReviewPlanner.OpenDefinitionWarning(update, "html/ZZ_H.html", new List<AppRefiner.LiveProject.OpenDefinition> { new() { Title = "ZZ_H2 (HTML)", Keys = new List<AppRefiner.LiveProject.LiveProjectKey> { new(90, "ZZ_H2") } } }) == null &&
              ReviewPlanner.OpenDefinitionWarning(update, "html/ZZ_H.html", null) == null,
            "fix 9: another HTML open, or open editors unknown: no warning");
        var sqlPlan = new ManagedPlan(new SqlObjectChanges(), "ZZ_X", ManagedAction.Update);
        Check(ReviewPlanner.OpenDefinitionWarning(sqlPlan, "sql/ZZ_X.sql", openSqlByCaption) != null &&
              ReviewPlanner.OpenDefinitionWarning(sqlPlan, "sql/ZZ_X.sql", new List<AppRefiner.LiveProject.OpenDefinition> { new() { Title = "ZZ_X.2 (SQL Definition)" } }) == null,
            "fix 9: a SQL object open in its editor: warning (a view's SQL of the same name isn't it)");
        var menuPlan = new ManagedPlan(new MenuChanges(), "ZZ_H", ManagedAction.Update);
        Check(ReviewPlanner.OpenDefinitionWarning(menuPlan, "menus/ZZ_H/menu.yaml", openHtml) == null, "fix 9: other kinds aren't checked here");

        // ---- Review integration: a delete settles no other html file; saved text compares line endings aside.
        var other = new ManagedPlan(type, "ZZ_H", ManagedAction.Delete);
        Check(!ManagedApplier.SettlesWithDelete(other, "html/ZZ_H.html", "html/ZZ_H2.html"), "HTML: a delete settles no other html file");
        Check(SaveResync.SameSavedText("html/ZZ_H.html", "<p>a</p>\n<p>b</p>\n", "<p>a</p>\r\n<p>b</p>\r\n"), "HTML: read-back compares line endings aside");
        Check(!SaveResync.SameSavedText("html/ZZ_H.html", "<p>a</p>", "<p>b</p>"), "HTML: a different text still differs");
        return fails;
    }

    /// <summary>Evaluates the generated ArHtmlText function: &amp;t = &amp;t | piece | ...; pieces are "literals", &amp;nl and Char(n).</summary>
    static string Reassemble(string fn)
    {
        var sb = new System.Text.StringBuilder();
        foreach (string line in fn.Split('\n'))
        {
            if (!line.StartsWith("   &t = &t | ")) continue;
            string rest = line["   &t = &t | ".Length..^1];
            int i = 0;
            while (i < rest.Length)
            {
                if (rest[i] == '"')
                {
                    int j = i + 1;
                    var lit = new System.Text.StringBuilder();
                    while (true)
                    {
                        if (rest[j] == '"' && j + 1 < rest.Length && rest[j + 1] == '"') { lit.Append('"'); j += 2; continue; }
                        if (rest[j] == '"') break;
                        lit.Append(rest[j]); j++;
                    }
                    sb.Append(lit); i = j + 1;
                }
                else if (rest[i..].StartsWith("&nl")) { sb.Append("\r\n"); i += 3; }
                else if (rest[i..].StartsWith("Char(")) { int close = rest.IndexOf(')', i); sb.Append((char)int.Parse(rest[(i + 5)..close])); i = close + 1; }
                else if (rest[i..].StartsWith(" | ")) i += 3;
                else throw new FormatException($"unexpected at {i}: {rest[i..Math.Min(rest.Length, i + 20)]}");
            }
        }
        return sb.ToString();
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
