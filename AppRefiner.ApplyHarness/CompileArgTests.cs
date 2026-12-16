using System.Reflection;
using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using PeopleCodeParser.SelfHosted.Compilation;

/// <summary>
/// check_files / submit_changes (CodeChecker.CheckProgram, no database) report All()-family name arguments and
/// SQLExec / Fetch outputs that App Designer refuses or that fail every run; the guide tells the agent.
/// </summary>
static class CompileArgTests
{
    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

        string root = Path.Combine(Path.GetTempPath(), "compile-args-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var programs = new ProgramPaths(root);
        var cls = programs.Find("app_packages/ZZ_PKG/ZZTest.pcode", out _)!;
        var rec = programs.Find("records/PSOPRDEFN/OPRDEFNDESC.FieldChange.pcode", out _)!;

        const string bad = @"class ZZTest
   method Run();
   property string Amount;
private
   instance number &total;
end-class;

method Run
   Local number &n;
   If All(&total) Then
      &n = 1;
   End-If;
   SQLExec(""SELECT COUNT(*) FROM PSOPRDEFN WHERE OPRID = :1"", %OperatorId, &total);
end-method;
";
        var diags = CodeChecker.CheckProgram(cls, bad, null);
        foreach (var d in diags) Console.WriteLine($"  {d.Severity} {d.Code}: {d.Message}");
        Check(diags.Any(d => d.Severity == DiagnosticSeverity.Error && d.Code == DiagnosticCode.NameArgumentRequired
                             && d.Message.StartsWith("All() can't take the instance variable &total")
                             && d.Message.Contains("Local number &tmp = &total;")),
            "check_files: All(&total) is an error naming the fix (Local number &tmp = &total;)");
        Check(diags.Any(d => d.Severity == DiagnosticSeverity.Error && d.Code == DiagnosticCode.InvalidOutputArgument
                             && d.Message.Contains("SQLExec can't return a value into the instance variable &total")
                             && d.Message.Contains("parameter 3 is neither a record object nor a name")),
            "check_files: SQLExec output into &total is an error (fails at run time) with the run-time message");
        Check(new FileCheck("app_packages/ZZ_PKG/ZZTest.pcode", cls, diags).Passes == false, "the file doesn't pass (submit_changes refuses it: All(&total))");
        string onlyOutput = bad.Replace("   If All(&total) Then\n      &n = 1;\n   End-If;\n", "");
        var outDiags = CodeChecker.CheckProgram(cls, onlyOutput, null);
        Check(!outDiags.Any(d => d.Code == DiagnosticCode.NameArgumentRequired) && outDiags.Any(d => d.Code == DiagnosticCode.InvalidOutputArgument)
              && new FileCheck("app_packages/ZZ_PKG/ZZTest.pcode", cls, outDiags).Passes == false,
            "final-fix-2: a file whose only finding is SQLExec into &total still fails (submit_changes refuses it)");

        const string good = @"class ZZTest
   method Run();
private
   instance number &total;
end-class;

method Run
   Local number &n, &t;
   &t = &total;
   If All(&t) Then
      &n = 1;
   End-If;
   SQLExec(""SELECT COUNT(*) FROM PSOPRDEFN WHERE OPRID = :1"", &total, &t);
   &total = &t;
end-method;
";
        var ok = CodeChecker.CheckProgram(cls, good, null);
        Check(!ok.Any(d => d.Code is DiagnosticCode.NameArgumentRequired or DiagnosticCode.InvalidOutputArgument),
            "the fixed version (copy to a local; instance variable as a bind) has neither error");

        var recDiags = CodeChecker.CheckProgram(rec, "Local number &n;\nIf All(OPRDEFNDESC, PSOPRDEFN.OPRID) Then\n   &n = 1;\nEnd-If;\n", null);
        Check(!recDiags.Any(d => d.Code == DiagnosticCode.NameArgumentRequired), "record program: bare field and REC.FIELD are fine");

        var asm = typeof(ManagedDefinitions).Assembly;
        var guideType = typeof(AppRefiner.ProjectSync.SyncYaml).Assembly.GetType("AppRefiner.ProjectSync.SyncGuide")!;
        string guide = (string)guideType.GetProperty("Text", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!;
        Check(guide.Contains("`All()`") && guide.Contains("`SQLExec`") && guide.Contains("instance variable"),
            "guide: one PeopleCode line on All()/None() names and SQLExec/Fetch outputs");

        var boolDiags = CodeChecker.CheckProgram(rec,
            "Local boolean &tracked = True;\nLocal number &qty = 1;\nLocal boolean &available;\n" +
            "&available = Not (&tracked And (&qty <= 0));\n&available = (Not (&tracked And (&qty <= 0)));\n" +
            "If Not &tracked Then\n   &qty = 2;\nEnd-If;\n", null);
        foreach (var d in boolDiags) Console.WriteLine($"  {d.Severity} {d.Code}: {d.Message}");
        Check(boolDiags.Count(d => d.Code == DiagnosticCode.UnparenthesizedBooleanValue) == 1
              && boolDiags.Any(d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("write (Not (&tracked And (&qty <= 0)))")),
            "check_files: Not (...) as a value is an error naming the wrapped fix; the wrapped one and the If condition aren't");
        Check(guide.Contains("parentheses") && guide.Contains("(Not "), "guide: one PeopleCode line on wrapping comparisons / And / Or / Not used as values");

        try { Directory.Delete(root, true); } catch { }
        return fails;
    }
}
