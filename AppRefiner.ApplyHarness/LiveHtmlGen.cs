using AppRefiner.CodeAssist.Managed;
using System.Text;

// Writes the live test programs for ZZ_HT_A (run by hand through pcrun-auto against EP92U058), plus the expected
// UTF-16LE bytes of each saved text (<file>.expected.hex) to compare with what PSCONTENT holds.
static class LiveHtmlGen
{
    public static void Run(string dir)
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>> { ["PSCONTDEFN"] = new(), ["PSPCMNAME"] = new() };
        var db = FakeDb.Create(tables);
        var type = new HtmlObjectChanges();
        ManagedPlan Plan(string path, string? before, string? after) =>
            type.Plan(new ManagedContext(path, before, after, db, _ => null, _ => false, _ => Array.Empty<string>()));
        void Write(string file, ManagedPlan p, string? text)
        {
            Console.WriteLine($"live {file}: canApply={p.CanApply} ops={string.Join(" | ", p.Operations)} problems={string.Join(" | ", p.Problems)} len={p.Program?.Length}");
            string res = (dir + "/" + file.Replace(".pcode", ".res")).Replace('\\', '/');
            string tail = $"\nLocal File &arOut = GetFile(\"{res}\", \"W\", %FilePath_Absolute);\n&arOut.WriteLine(&result);\n" +
                          "Local SQL &arQ;\nLocal string &a1, &a2, &a3, &a4, &a5, &a6, &a7, &a8;\n" +
                          "&arQ = CreateSQL(\"SELECT CONTNAME, CONTTYPE, ALTCONTNUM, '[' || CONTFMT || ']', COMPALG, CONTSTYLE, '[' || DESCR || '] [' || URL || '] [' || OBJECTOWNERID || '] ' || AUXFLAGMASK, VERSION || ' ' || LASTUPDOPRID FROM PSCONTDEFN WHERE CONTNAME IN ('ZZ_HT_A', 'PTRC_PAGELET') ORDER BY CONTNAME\");\n" +
                          "While &arQ.Fetch(&a1, &a2, &a3, &a4, &a5, &a6, &a7, &a8)\n   &arOut.WriteLine(\"DEFN \" | &a1 | \" type=\" | &a2 | \" alt=\" | &a3 | \" fmt=\" | &a4 | \" comp=\" | &a5 | \" style=\" | &a6 | \" \" | &a7 | \" v=\" | &a8);\nEnd-While;\n&arQ.Close();\n" +
                          "&arQ = CreateSQL(\"SELECT CONTNAME, ALTCONTNUM, CONTTYPE, SEQNUM, DBMS_LOB.GETLENGTH(CONTDATA), RAWTOHEX(DBMS_LOB.SUBSTR(CONTDATA, 16, 1)), RAWTOHEX(DBMS_LOB.SUBSTR(CONTDATA, 8, DBMS_LOB.GETLENGTH(CONTDATA) - 7)), ' ' FROM PSCONTENT WHERE CONTNAME = 'ZZ_HT_A' ORDER BY SEQNUM\");\n" +
                          "While &arQ.Fetch(&a1, &a2, &a3, &a4, &a5, &a6, &a7, &a8)\n   &arOut.WriteLine(\"CONTENT \" | &a1 | \" alt=\" | &a2 | \" type=\" | &a3 | \" seq=\" | &a4 | \" bytes=\" | &a5 | \" head=\" | &a6 | \" tail=\" | &a7);\nEnd-While;\n&arQ.Close();\n" +
                          // The first 1000 bytes in full, to compare byte for byte with the expected file.
                          "&arQ = CreateSQL(\"SELECT RAWTOHEX(DBMS_LOB.SUBSTR(CONTDATA, 1000, 1)) FROM PSCONTENT WHERE CONTNAME = 'ZZ_HT_A' AND SEQNUM = 0\");\n" +
                          "While &arQ.Fetch(&a1)\n   &arOut.WriteLine(\"HEX0 \" | &a1);\nEnd-While;\n&arQ.Close();\n" +
                          "&arQ = CreateSQL(\"SELECT COUNT(*) FROM PSCONTDEFNLANG WHERE CONTNAME = 'ZZ_HT_A'\");\nWhile &arQ.Fetch(&a1)\n   &arOut.WriteLine(\"LANGROWS \" | &a1);\nEnd-While;\n&arQ.Close();\n" +
                          "&arOut.Close();\n";
            File.WriteAllText(Path.Combine(dir, file), (p.Program ?? "") + tail, new UTF8Encoding(false));
            if (text != null)
            {
                byte[] bytes = Encoding.Unicode.GetBytes(HtmlObjectChanges.StoredForm(text) + "\0");
                File.WriteAllText(Path.Combine(dir, file.Replace(".pcode", ".expected.hex")), Convert.ToHexString(bytes));
            }
        }
        // 1. Create: a few KB with non-ASCII (é, €, a CJK character and an emoji surrogate pair), %Bind, quotes, a tab, CRLF and a bare LF.
        var a = new StringBuilder();
        a.Append("<!-- ZZ_HT_A: AppRefiner live test -->\r\n<div class=\"zz\" title='single'>\r\n\tcafé € 日本 \U0001F600 %Bind(:1) %Bind(:2)\n");
        for (int i = 0; i < 60; i++) a.Append($"  <p data-i=\"{i}\">Row {i}: \"double\" and 'single' quotes, &amp; %Bind(:{i % 9 + 1})</p>\r\n");
        a.Append("</div>\r\n");
        string v1 = a.ToString();
        Write("ht-l1-create.pcode", Plan("html/ZZ_HT_A.html", null, v1), v1);
        tables["PSCONTDEFN"].Add(new(StringComparer.OrdinalIgnoreCase) { ["CONTNAME"] = "ZZ_HT_A", ["CONTTYPE"] = "4", ["ALTCONTNUM"] = "1" });
        // 2. Update to about 100 KB (several 32000-byte chunks).
        var b = new StringBuilder("<!-- ZZ_HT_A large -->\r\n");
        for (int i = 0; b.Length < 50_000; i++) b.Append($"<li id=\"n{i}\">Item {i} — ünïcödé “quotes” %Bind(:{i % 5 + 1})</li>\r\n");
        string v2 = b.ToString();
        Write("ht-l2-update-large.pcode", Plan("html/ZZ_HT_A.html", v1, v2), v2);
        // 3. Update back to a small text: the chunks past the first must go.
        string v3 = "<p>small again: é</p>\r\n";
        Write("ht-l3-update-small.pcode", Plan("html/ZZ_HT_A.html", v2, v3), v3);
        // 4. Delete.
        Write("ht-l4-delete.pcode", Plan("html/ZZ_HT_A.html", v3, null), null);
        // Negative control: the create program with the read-back compared against a different text (run with --hostrollback).
        string ctl = Plan("html/ZZ_HT_A.html", v3, v3 + "x").Program!.Replace("ArHtmlLines(&d2.ContStrData) <> ArHtmlLines(&text)", "ArHtmlLines(&d2.ContStrData) <> ArHtmlLines(&text | \"Z\")");
        File.WriteAllText(Path.Combine(dir, "ht-ctl-mismatch.pcode"), ctl.Replace("&result = \"OK: all", "&result = \"OK: all") +
            $"\nLocal File &arOut = GetFile(\"{(dir + "/ht-ctl-mismatch.res").Replace('\\', '/')}\", \"W\", %FilePath_Absolute);\n&arOut.WriteLine(&result);\n&arOut.Close();\n", new UTF8Encoding(false));
    }
}
