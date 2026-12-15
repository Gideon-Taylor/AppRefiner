using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;
using AppRefiner.Metadata;
using System.Text;

// Writes the live program for deleting single page and component PeopleCode programs (ProgramDeletion), run by hand
// through pcrun-auto against EP92U058 with a rollback. For each key shape it saves two programs, deletes one with the
// exact function Apply uses, then checks the deleted one is gone and its sibling stayed. Results go to pcdel.res.
//
//   PD_LIVE_DIR   folder to write pcdel.pcode (and where the run writes pcdel.res)
//   PD_PAGE       an existing test page                  (default ZZ_C7_PG)
//   PD_COMPONENT  an existing test component, COMP.MARKET (default ZZ_C6_GAP.GBL)
//   PD_RECORD     a record on that component             (default INSTALLATION)
//   PD_FIELD      a field of that record                 (default DESCR)
static class LivePcDelGen
{
    public static void Run(string dir)
    {
        string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;
        string pageName = Env("PD_PAGE", "ZZ_C7_PG");
        string[] cm = Env("PD_COMPONENT", "ZZ_C6_GAP.GBL").Split('.');
        string comp = cm[0], market = cm.Length > 1 ? cm[1] : "GBL";
        string rec = Env("PD_RECORD", "INSTALLATION"), fld = Env("PD_FIELD", "DESCR");

        ProgramKeys Page(string ev) => new(new[] { (PSCLASSID.PAGE, pageName), (PSCLASSID.METHOD, ev) });
        ProgramKeys Comp(string ev) => new(new[] { (PSCLASSID.COMPONENT, comp), (PSCLASSID.MARKET, market), (PSCLASSID.METHOD, ev) });
        ProgramKeys CompRec(string ev) => new(new[] { (PSCLASSID.COMPONENT, comp), (PSCLASSID.MARKET, market), (PSCLASSID.RECORD, rec), (PSCLASSID.METHOD, ev) });
        ProgramKeys CompField(string ev) => new(new[] { (PSCLASSID.COMPONENT, comp), (PSCLASSID.MARKET, market), (PSCLASSID.RECORD, rec), (PSCLASSID.FIELD, fld), (PSCLASSID.METHOD, ev) });

        // (deleted, kept): a page has one event, so its delete keeps nothing; the others keep a sibling of the same shape.
        var cases = new List<(ProgramKeys Deleted, ProgramKeys? Kept)>
        {
            (Page("Activate"), null),
            (Comp("PostBuild"), Comp("PreBuild")),
            (CompRec("RowInit"), CompRec("RowInsert")),
            (CompField("FieldChange"), CompField("FieldDefault")),
        };

        var functions = new StringBuilder();
        var script = new MetadataTemplates.ScriptBuilder();
        int n = 0;
        foreach (var (deleted, kept) in cases)
        {
            foreach (var keys in kept == null ? new[] { deleted } : new[] { deleted, kept })
            {
                n++;
                functions.Append(PeopleCodeSave.SaveFunction($"ArSave{n}", keys, keys.Display, $"/* AppRefiner pcdel live test {keys.Display} */\nLocal string &x;\n", expectNew: true)).Append('\n');
                script.Step("save " + keys.Display, $"ArSave{n}()");
            }
        }
        int d = 0;
        foreach (var (deleted, kept) in cases)
        {
            d++;
            // The plan's own program would also do this; the function is the same one Apply runs.
            if (!ProgramDeletion.Supports(deleted)) throw new InvalidOperationException(deleted.Display + " isn't supported");
            functions.Append(ProgramDeletion.DeleteFunction($"ArDel{d}", deleted, deleted.Display, missingIsOk: false)).Append('\n');
            script.Step("delete " + deleted.Display, $"ArDel{d}()");
            functions.Append(CheckFunction($"ArCheck{d}", deleted, kept)).Append('\n');
            script.Step("check " + deleted.Display, $"ArCheck{d}()");
        }

        string res = (dir + "/pcdel.res").Replace('\\', '/');
        string tail = $"\nLocal File &arOut = GetFile({MetadataTemplates.Str(res)}, \"W\", %FilePath_Absolute);\n&arOut.WriteLine(&result);\n" +
                      "Local SQL &arQ;\nLocal string &a1, &a2, &a3, &a4, &a5;\n" +
                      $"&arQ = CreateSQL(\"SELECT OBJECTVALUE1, OBJECTVALUE2, OBJECTVALUE3, OBJECTVALUE4, OBJECTVALUE5 FROM PSPCMPROG WHERE PROGSEQ = 0 AND ((OBJECTID1 = 9 AND OBJECTVALUE1 = :1) OR (OBJECTID1 = 10 AND OBJECTVALUE1 = :2 AND OBJECTVALUE2 = :3)) ORDER BY 1, 2, 3, 4, 5\", {MetadataTemplates.Str(pageName)}, {MetadataTemplates.Str(comp)}, {MetadataTemplates.Str(market)});\n" +
                      "While &arQ.Fetch(&a1, &a2, &a3, &a4, &a5)\n   &arOut.WriteLine(\"PROG \" | &a1 | \".\" | &a2 | \".\" | &a3 | \".\" | &a4 | \".\" | &a5);\nEnd-While;\n&arQ.Close();\n&arOut.Close();\n";
        string program = MetadataTemplates.BuildProgram(new[] { "PeopleCodeProgram" }, Array.Empty<string>(), functions + "\n" + script.Build()) + tail;
        File.WriteAllText(Path.Combine(dir, "pcdel.pcode"), program, new UTF8Encoding(false));
        Console.WriteLine($"wrote {Path.Combine(dir, "pcdel.pcode")} for page {pageName}, component {comp}.{market}, record {rec}, field {fld}");
    }

    // OK when the deleted program has no PSPCMPROG rows left and the kept sibling still has its rows.
    static string CheckFunction(string name, ProgramKeys deleted, ProgramKeys? kept)
    {
        string Count(ProgramKeys keys, string into)
        {
            var where = new StringBuilder();
            var binds = new List<string>();
            for (int i = 0; i < keys.Pairs.Count; i++)
            {
                if (i > 0) where.Append(" AND ");
                where.Append($"OBJECTID{i + 1} = {(int)keys.Pairs[i].Id} AND OBJECTVALUE{i + 1} = :{i + 1}");
                binds.Add(MetadataTemplates.Str(keys.Pairs[i].Value));
            }
            if (keys.Pairs.Count < 7) where.Append($" AND OBJECTID{keys.Pairs.Count + 1} = 0");
            return $"SQLExec(\"SELECT COUNT(*) FROM PSPCMPROG WHERE {where}\", {string.Join(", ", binds)}, {into});";
        }
        var sb = new StringBuilder();
        sb.Append($"Function {name}() Returns string\n   Local integer &gone, &left;\n");
        sb.Append($"   {Count(deleted, "&gone")}\n");
        sb.Append($"   If &gone > 0 Then\n      Return \"ERR: {deleted.Display} still has \" | &gone | \" rows\";\n   End-If;\n");
        if (kept != null)
        {
            sb.Append($"   {Count(kept, "&left")}\n");
            sb.Append($"   If &left = 0 Then\n      Return \"ERR: {kept.Display} went too\";\n   End-If;\n");
            sb.Append($"   Return \"OK: {deleted.Display} gone, {kept.Display} kept\";\n");
        }
        else
            sb.Append($"   Return \"OK: {deleted.Display} gone\";\n");
        sb.Append("End-Function;\n");
        return sb.ToString();
    }
}
