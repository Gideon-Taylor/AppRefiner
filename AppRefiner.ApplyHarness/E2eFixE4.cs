using AppRefiner.CodeAssist;

static partial class E2eFixTests
{
    static void E4()
    {
        string agentPage = "page: ZZ_E2E_PG\ndescription: Greeting\ncontrols:\n- edit_box: ZZ_E2E_WRK.ZZ_E2E_GREETING\n  at: [8, 8]\n- push_button: ZZ_E2E_WRK.ZZ_E2E_GREET_BTN\n  label: \"Say Hello\"\n";
        string readPage = "page: ZZ_E2E_PG\ndescription: Greeting\ntype: standard\ncontrols:\n- edit_box: ZZ_E2E_WRK.ZZ_E2E_GREETING\n  at:\n  - 8\n  - 8\n  size: [100, 20]\n  use_edit: true\n- push_button: ZZ_E2E_WRK.ZZ_E2E_GREET_BTN\n  label: Say Hello\n  action: peoplecode\n  size: [93, 22]\n";
        var filled = YamlDefaults.FilledIn(agentPage, readPage);
        Check(filled != null && filled.SequenceEqual(new[] { "type", "controls[0].size", "controls[0].use_edit", "controls[1].action", "controls[1].size" }),
            $"E4: only defaults added (inside the controls list too): filled in {(filled == null ? "null" : string.Join(", ", filled))}");

        Check(YamlDefaults.FilledIn(agentPage, readPage.Replace("label: Say Hello", "label: Say Hi")) == null, "E4: a changed agent value is a difference");
        Check(YamlDefaults.FilledIn(agentPage, readPage.Replace("description: Greeting\n", "")) == null, "E4: a removed agent key is a difference");
        Check(YamlDefaults.FilledIn(agentPage, readPage.Replace("  - 8\n  - 8\n", "  - 8\n  - 9\n")) == null, "E4: a changed list value is a difference");
        string dropped = "page: ZZ_E2E_PG\ndescription: Greeting\ncontrols:\n- edit_box: ZZ_E2E_WRK.ZZ_E2E_GREETING\n  at: [8, 8]\n";
        Check(YamlDefaults.FilledIn(agentPage, dropped) == null, "E4: a removed list item is a difference");
        Check(YamlDefaults.FilledIn(dropped, readPage) == null, "E4: an added list item is a difference");
        string swapped = "page: ZZ_E2E_PG\ndescription: Greeting\ncontrols:\n- push_button: ZZ_E2E_WRK.ZZ_E2E_GREET_BTN\n  label: Say Hello\n- edit_box: ZZ_E2E_WRK.ZZ_E2E_GREETING\n  at: [8, 8]\n";
        Check(YamlDefaults.FilledIn(agentPage, swapped) == null, "E4: reordered list items are a difference (matched by position)");
        Check(YamlDefaults.FilledIn("a: 1\n", "a: 1\n")?.Count == 0, "E4: same structure, formatting only: nothing filled");
        Check(YamlDefaults.FilledIn("a: \"01\"\nb: yes\n", "a: 1\nb: true\n") == null, "E4: scalars compare as text (no number/bool coercion)");
        Check(YamlDefaults.FilledIn("a: 1\nb:\n", "a: 1\n")?.Count == 0, "E4: an empty agent key the read-back leaves out isn't a difference");
        // Review fix 5: only a plain empty value (`key:`) counts as left out; an explicit "" is a value.
        Check(YamlDefaults.FilledIn("label: \"\"\n", "label: Greeting\n") == null, "E4: label: \"\" -> Greeting is a difference");
        Check(YamlDefaults.FilledIn("label: ''\n", "a: 1\n") == null, "E4: an explicit '' the read-back drops is a difference");
        Check(YamlDefaults.FilledIn("label:\n", "label: Greeting\n") is { Count: 1 } lf && lf[0] == "label", "E4: a plain empty key filled in is a default");
        // Review fix 4: with a baseline, a key the agent removed that comes back (already in the baseline) isn't a default.
        string baseRole = "role: ZZ_R\ndescription: Old\nrole_type: U\npermission_lists:\n- ALLPAGES\n";
        Check(YamlDefaults.FilledIn("role: ZZ_R\npermission_lists:\n- ALLPAGES\n", "role: ZZ_R\ndescription: Old\nrole_type: U\npermission_lists:\n- ALLPAGES\n", baseRole) == null,
            "E4: an edit: keys the agent removed that came back (in the baseline) are a difference");
        Check(YamlDefaults.FilledIn("role: ZZ_R\ndescription: New\nrole_type: U\npermission_lists:\n- ALLPAGES\n",
              "role: ZZ_R\ndescription: New\nrole_type: U\nworkflow: N\npermission_lists:\n- ALLPAGES\n", baseRole) is { Count: 1 } wf && wf[0] == "workflow",
            "E4: an edit: a key neither the agent nor the baseline had is a default");
        Check(YamlDefaults.FilledIn("a: [1\n", "a: 1\n") == null, "E4: unparseable YAML is a difference");
        Check(YamlDefaults.FilledIn("role: ZZ_R\npermission_lists:\n- ALLPAGES\n", "role: ZZ_R\nrole_type: U\npermission_lists:\n- ALLPAGES\n")
              is { Count: 1 } r && r[0] == "role_type", "E4: role_type filled in");

        // Classify: a YAML file whose read-back only adds defaults is the agent's version saved, with the defaults listed.
        string root = Path.Combine(Path.GetTempPath(), "e4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "pages", "ZZ_E2E_PG"));
        try
        {
            string path = "pages/ZZ_E2E_PG/page.yaml";
            File.WriteAllText(Path.Combine(root, path), agentPage);
            var same = SaveResync.ClassifyFile(root, path, null, System.Text.Encoding.UTF8.GetBytes(readPage));
            Check(same.Kind == ResyncKind.AgentVersionSaved && same.FilledIn is { Count: 5 },
                $"E4: defaults-only read-back classifies as the agent's version saved ({same.Kind}, {string.Join(", ", same.FilledIn ?? new List<string>())})");
            Check(SaveResync.FilledInNote(same) is string note && note.Contains("filled in: type, controls[0].size, controls[0].use_edit, controls[1].action, controls[1].size"),
                $"E4: the note lists the defaults ({SaveResync.FilledInNote(same)})");
            var diff = SaveResync.ClassifyFile(root, path, null, System.Text.Encoding.UTF8.GetBytes(readPage.Replace("Say Hello", "Say Hi")));
            Check(diff.Kind == ResyncKind.SavedDifferently && diff.FilledIn == null, "E4: a changed value still classifies as saved differently");
            Check(SaveResync.Classify(root, path, null, System.Text.Encoding.UTF8.GetBytes(readPage)) == ResyncKind.AgentVersionSaved, "E4: Classify agrees");
            // Review fix 4 through ClassifyFile: an edit whose baseline had a key the agent removed, back in the read-back.
            string basePage = readPage.Replace("description: Greeting\n", "description: Greeting\nhelp_id: 7\n");
            string backPage = basePage;
            var removedBack = SaveResync.ClassifyFile(root, path, System.Text.Encoding.UTF8.GetBytes(basePage + "# old\n"), System.Text.Encoding.UTF8.GetBytes(backPage));
            Check(removedBack.Kind == ResyncKind.SavedDifferently, $"E4: ClassifyFile with a baseline: a removed key that came back is saved differently ({removedBack.Kind})");

            // Non-YAML files: unchanged (text compare only).
            Directory.CreateDirectory(Path.Combine(root, "sql"));
            File.WriteAllText(Path.Combine(root, "sql/ZZ_X.txt"), "a: 1\n");
            Check(SaveResync.Classify(root, "sql/ZZ_X.txt", null, System.Text.Encoding.UTF8.GetBytes("a: 1\nb: 2\n")) == ResyncKind.SavedDifferently,
                "E4: a non-YAML file with an added line is still saved differently");
        }
        finally { Directory.Delete(root, true); }
    }
}
