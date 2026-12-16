using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;

/// <summary>Task 10: the guide's "Building a classic component" recipe and the schemas the agent reads.</summary>
static class GuideTests
{
    private static readonly string RepoSchemas = HarnessPaths.Schemas;

    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var asm = typeof(ManagedDefinitions).Assembly;
        var guideType = typeof(AppRefiner.ProjectSync.SyncYaml).Assembly.GetType("AppRefiner.ProjectSync.SyncGuide")!;
        string guide = (string)guideType.GetProperty("Text", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!;

        // ---- The section is there.
        const string Heading = "## Building a classic component";
        int start = guide.IndexOf(Heading, StringComparison.Ordinal);
        Check(start >= 0, "guide has a \"Building a classic component\" section");
        if (start < 0) return fails;
        int end = guide.IndexOf("\n## ", start + Heading.Length, StringComparison.Ordinal);
        string section = end < 0 ? guide[start..] : guide[start..end];
        Check(section.Contains("`layout_page`") && section.Contains("`preview_page`"), "section points at the layout tools (layout_page, preview_page)");
        Check(section.Contains("portal_folder") && section.Contains("contentReferenceDirectory"),
            "final DEMO-1: the content reference step says how to find a folder (find_definitions portal_folder, contentReferenceDirectory)");
        Check(guide.Contains("`portal_folder`"), "final DEMO-1: the find_definitions tool line names the portal_folder kind");

        // ---- Submit gating: the guide and the MCP descriptions name the tools and fields the agent meets.
        foreach (string word in new[] { "report_progress", "developerFix", "returnedFiles" })
            Check(guide.Contains("`" + word + "`"), $"guide mentions {word}");
        Check(guide.Contains("only files you submit can be applied", StringComparison.OrdinalIgnoreCase)
              && guide.Contains("takes it back until you submit it again"), "guide says only submitted files are applied, and that changing one takes it back");
        string mcp = File.ReadAllText(HarnessPaths.McpConnectorTools);
        string Description(string tool)
        {
            int at = mcp.IndexOf($"[McpServerTool(Name = ConnectorProtocol.{tool}", StringComparison.Ordinal);
            int close = at < 0 ? -1 : mcp.IndexOf("CancellationToken cancellation", at, StringComparison.Ordinal);
            return close < 0 ? "" : mcp[at..close];
        }
        Check(Description("SubmitChanges").Contains("developerFix") && Description("SubmitChanges").Contains("string? developerFix"),
            "MCP submit_changes describes developerFix and takes it");
        Check(Description("ReportProgress").Contains("string note"), "MCP has a report_progress tool");
        Check(mcp.Contains("returnedFiles") && Description("SubmitChanges").Contains("returnedFiles"), "MCP descriptions mention returnedFiles");

        // ---- Final fix I-4: tools that rewrite a file take a submitted one back; list_tickets and returnedFiles.
        string OneLine(string s) => Regex.Replace(s, "\\s+", " ");
        string flat = OneLine(guide);
        Check(flat.Contains("`format_sql` and `layout_page` rewrite your file: one you had submitted isn't submitted any more (the result says so), so submit it again"),
            "final I-4: the guide says format_sql and layout_page take a submitted file back");
        foreach (string tool in new[] { "FormatSql", "LayoutPage" })
            Check(OneLine(Description(tool).Replace("\" +", "").Replace("\"", "")).Contains("a file you had submitted isn't submitted any more: the result says so (submitAgain), and you submit it again"),
                $"final I-4: MCP {tool} says a rewritten submitted file must be submitted again");
        Check(flat.Contains("nor a sent-back file in `returnedFiles`") && flat.Contains("`list_tickets` shows them all again"),
            "final I-4 (T4 wording): the guide says list_tickets counts as told for returnedFiles, and lists them again");
        Check(OneLine(Description("SubmitChanges").Replace("\" +", "").Replace("\"", "")).Contains("only submitted files can be applied", StringComparison.OrdinalIgnoreCase),
            "final I-4 (T4 wording): MCP submit_changes says only submitted files can be applied");

        // ---- UX-2: report_progress isn't optional; Changing things says to call it before editing, and again on moving on.
        string reportProgress = OneLine(Description("ReportProgress").Replace("\" +", "").Replace("\"", ""));
        Check(reportProgress.Contains("Call this before you start editing a set of files, and again when you move to others: a short note " +
                                      "(at most 200 characters) the developer sees in review as 'Agent working: <note>' until you submit them."),
            $"UX-2: MCP report_progress says to call it before editing and again on moving on ({reportProgress})");
        Check(!reportProgress.Contains("optional", StringComparison.OrdinalIgnoreCase), "UX-2: MCP report_progress isn't called optional");
        int changing = guide.IndexOf("## Changing things", StringComparison.Ordinal);
        int changingEnd = changing < 0 ? -1 : guide.IndexOf("\n## ", changing + 5, StringComparison.Ordinal);
        string changingSection = changing < 0 ? "" : changingEnd < 0 ? guide[changing..] : guide[changing..changingEnd];
        var bullets = OneLine(changingSection).Split(" - ").Skip(1).ToList();
        int progressBullet = bullets.FindIndex(b => b.StartsWith("Before you edit files, call `report_progress` with them and a few words on what you're doing; call it again when you move to other files."));
        Check(progressBullet >= 0 && progressBullet <= 2, $"UX-2: Changing things says, near the top, to call report_progress before editing (bullet {progressBullet})");
        Check(!Regex.IsMatch(flat, "`report_progress`[^.]*optional"), "UX-2: the guide doesn't call report_progress optional");

        // ---- Every path the recipe names is applied by the kind it belongs to.
        var samples = new Dictionary<string, string>
        {
            ["<REC>"] = "ZZ_WRK", ["<FIELD>"] = "ZZ_BTN", ["<PAGE>"] = "ZZ_PG", ["<COMP>"] = "ZZ_CMP", ["<MARKET>"] = "GBL",
            ["<MENU>"] = "ZZ_MNU", ["<CLASSID>"] = "ZZ_PL", ["<ROLE>"] = "ZZ_ROLE", ["<PORTAL>"] = "EMPLOYEE",
            ["<FOLDER>"] = "ZZ_FOLDER", ["<CREF>"] = "ZZ_CREF",
        };
        var expected = new (string Prefix, string Kind)[]
        {
            ("fields/", "field"), ("records/", "record"), ("pages/", "page"), ("components/", "component"), ("menus/", "menu"),
            ("permission_lists/", "permission list"), ("roles/", "role"), ("portal_registry/", "content reference"),
        };
        var paths = Regex.Matches(section, "`([a-z_]+/[^`\\s]*\\.(?:yaml|pcode))`").Select(m => m.Groups[1].Value).Distinct().ToList();
        Console.WriteLine("  recipe paths: " + string.Join(", ", paths));
        var kindsNamed = new HashSet<string>();
        bool pcodeNamed = false;
        string root = Path.Combine(Path.GetTempPath(), "guide-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var programs = new ProgramPaths(root);
        foreach (string raw in paths)
        {
            string path = raw.Replace("/.../", "/");
            foreach (var (k, v) in samples) path = path.Replace(k, v);
            if (path.Contains('<') || path.Contains("..."))
            {
                Check(false, $"recipe path {raw}: placeholder the test doesn't know ({path})");
                continue;
            }
            if (path.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase))
            {
                var program = programs.Find(path, out bool isRef);
                bool ok = program != null && !isRef && program.Root == PSCLASSID.RECORD && PeopleCodeChanges.Supports(program)
                          && program.Value(PSCLASSID.METHOD) == "FieldChange";
                Check(ok, $"recipe path {raw} is record field FieldChange PeopleCode as ProgramPaths reads it ({program?.Display ?? "null"})");
                pcodeNamed |= ok;
                continue;
            }
            var want = path.EndsWith("/_folder.yaml", StringComparison.Ordinal) ? (Prefix: "portal_registry/", Kind: "portal folder")
                : expected.FirstOrDefault(e => path.StartsWith(e.Prefix, StringComparison.Ordinal));
            var type = ManagedDefinitions.For(path);
            Check(want.Kind != null && type != null && type.Kind == want.Kind,
                $"recipe path {raw} ({path}) is applied by the {want.Kind ?? "?"} kind (got {type?.Kind ?? "nothing"})");
            if (type != null) kindsNamed.Add(type.Kind);
        }
        Directory.Delete(root, true);
        foreach (string kind in new[] { "field", "record", "page", "component", "menu", "permission list", "content reference" })
            Check(kindsNamed.Contains(kind), $"recipe names a {kind} file");
        Check(pcodeNamed, "recipe names the button's FieldChange program file");

        // ---- Schemas: every schema still parses, shipped and on disk.
        var schemasType = typeof(AppRefiner.ProjectSync.SyncYaml).Assembly.GetType("AppRefiner.ProjectSync.SyncSchemas")!;
        var all = ((IEnumerable<(string FileName, string Text)>)schemasType.GetProperty("All", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!).ToList();
        Check(all.Count >= 29, $"{all.Count} schemas embedded");
        foreach (var (file, text) in all)
        {
            bool ok;
            try { using var _ = JsonDocument.Parse(text); ok = true; } catch (JsonException) { ok = false; }
            if (!ok) Check(false, $"embedded {file} parses as JSON");
        }
        Check(true, "every embedded schema parsed (failures listed above)");
        foreach (string name in new[] { "page", "component", "menu", "portal_content_reference", "permission_list" })
        {
            string file = Path.Combine(RepoSchemas, name + ".schema.json");
            bool ok;
            try { using var _ = JsonDocument.Parse(File.ReadAllText(file)); ok = true; } catch (JsonException) { ok = false; }
            Check(ok, $"{name}.schema.json parses as JSON");
        }

        // ---- The recipe's keys are keys the schemas allow (a minimal file of each kind validates).
        var check = schemasType.GetMethod("Check", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        IReadOnlyList<string> Validate(string yaml, string schema) => (IReadOnlyList<string>)check.Invoke(null, new object[] { yaml, schema })!;
        var minimal = new (string Schema, string Yaml)[]
        {
            ("record", "record: ZZ_WRK\ntype: derived\ndescription: Work record\nfields:\n  - name: ZZ_BTN\n"),
            ("page", "page: ZZ_PG\ndescription: Demo page\ncontrols:\n  - group_box: Details\n    at: [8, 8]\n    size: [400, 80]\n    controls:\n      - edit_box: ZZ_WRK.ZZ_TEXT\n        label: Text\n      - push_button: ZZ_WRK.ZZ_BTN\n        label: Go\n        action: peoplecode\n  - grid: ZZ_GRID\n    record: ZZ_ROWS\n    columns:\n      - edit_box: ZZ_ROWS.ZZ_TEXT\n        size: [100, 15]\n"),
            ("component", "component: ZZ_CMP\nmarket: GBL\ndescription: Demo\nsearch_record: INSTALLATION\nactions: [update_display]\npages:\n  - page: ZZ_PG\n    label: Demo\n"),
            ("menu", "menu: ZZ_MNU\nlabel: Demo\nbars:\n  - bar: USE\n    items:\n      - item: ZZ_CMP\n        label: Demo\n        component: ZZ_CMP\n        market: GBL\n"),
            ("permission_list", "permission_list: ZZ_PL\ndescription: Demo\ntimeout_minutes: 0\npages:\n  - menu: ZZ_MNU\n    bar: USE\n    component: ZZ_CMP\n    page: ZZ_PG\n    actions: [update_display]\n    authorized_actions: 2\n"),
            ("portal_content_reference", "content_reference: ZZ_CREF\nportal: EMPLOYEE\nlabel: Demo\ntarget:\n  type: component\n  menu: ZZ_MNU\n  component: ZZ_CMP\n  market: GBL\nsecurity:\n  permission_lists: [ZZ_PL]\n"),
        };
        foreach (var (schema, yaml) in minimal)
        {
            var errors = Validate(yaml, schema);
            Check(errors.Count == 0, $"a minimal {schema} file as the recipe describes validates{(errors.Count > 0 ? ": " + string.Join("; ", errors) : "")}");
        }
        return fails;
    }
}
