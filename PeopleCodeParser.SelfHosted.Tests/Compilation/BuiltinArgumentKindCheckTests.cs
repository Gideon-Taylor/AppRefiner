using PeopleCodeParser.SelfHosted.Compilation;
using Xunit;

namespace PeopleCodeParser.SelfHosted.Tests.Compilation;

/// <summary>
/// All/None/AllOrNone/OnlyOne/OnlyOneOrNone name arguments and SQLExec/Fetch outputs. The cases are
/// the compile matrix probed on 8.63 (PeopleCodeProgram.UpdateProgram, EP92U058) and the SQLExec/Fetch
/// run-time probe; see .superpowers/sdd/2026-12-11-classic-ui-managed/compile-args-report.md.
/// </summary>
public class BuiltinArgumentKindCheckTests
{
    private static IReadOnlyList<CompileDiagnostic> Check(string source, string? defaultRecord = null)
    {
        var (program, errors) = ParseTestHelper.Parse(source);
        Assert.Empty(errors);
        return CompileChecker.Check(program, errors, resolver: null, new CompileCheckContextInput(null, DefaultRecordName: defaultRecord));
    }

    /// <summary>A class whose Run method body is <paramref name="body"/>.</summary>
    private static string Class(string body) => @"
class ZZTest
   method Run(&p As string);
   method Helper() Returns string;
   property string Amount;
private
   instance string &total;
   instance array of string &arr;
   instance Record &irec;
   instance SQL &isql;
   Constant &KONST = ""a"";
end-class;

Global string &g;
Component string &c;

method Run
   /+ &p as String +/
   Local string &s;
   Local number &x;
   Local array of string &la = CreateArray(""a"");
   Local Record &rec = CreateRecord(Record.PSOPRDEFN);
   Local SQL &q;
" + body + @"
end-method;

method Helper
   /+ Returns String +/
   Return ""h"";
end-method;
";

    private static IEnumerable<CompileDiagnostic> NameErrors(IReadOnlyList<CompileDiagnostic> diags) =>
        diags.Where(d => d.Code == DiagnosticCode.NameArgumentRequired);

    private static IEnumerable<CompileDiagnostic> OutputErrors(IReadOnlyList<CompileDiagnostic> diags) =>
        diags.Where(d => d.Code == DiagnosticCode.InvalidOutputArgument);

    public static TheoryData<string> NameFunctions => new() { "All", "None", "AllOrNone", "OnlyOne", "OnlyOneOrNone" };

    [Theory]
    [MemberData(nameof(NameFunctions))]
    public void Instance_variable_is_an_error_in_every_name_function(string fn)
    {
        var diags = Check(Class($"   If {fn}(&total, &s) Then &x = 1; End-If;"));
        var d = Assert.Single(NameErrors(diags));
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Contains($"{fn}() can't take the instance variable &total", d.Message);
        Assert.Contains("Local string &", d.Message); // names the fix with the variable's type
        Assert.Contains("record field", d.Message);
    }

    [Theory]
    [InlineData("&Amount", "property")]
    [InlineData("%This.Amount", "property")]
    [InlineData("&KONST", "constant")]
    public void Property_and_constant_are_errors(string arg, string kind)
    {
        var diags = Check(Class($"   If All({arg}) Then &x = 1; End-If;"));
        var d = Assert.Single(NameErrors(diags));
        Assert.Contains($"All() can't take the {kind}", d.Message);
        Assert.Contains(arg, d.Message);
    }

    [Theory]
    [InlineData("\"abc\"")]
    [InlineData("&s | \"a\"")]
    [InlineData("Upper(&s)")]
    [InlineData("%This.Helper()")]
    [InlineData("%Date")]
    public void Values_that_are_not_names_are_errors(string arg)
    {
        var diags = Check(Class($"   If None({arg}) Then &x = 1; End-If;"));
        var d = Assert.Single(NameErrors(diags));
        Assert.Contains("None() needs a variable or record field name", d.Message);
    }

    [Theory]
    [InlineData("PSOPRDEFN.OPRDEFNDESC")]
    [InlineData("&s")]
    [InlineData("&g")]
    [InlineData("&c")]
    [InlineData("&p")]
    [InlineData("&la[1]")]
    [InlineData("&arr[1]")]
    [InlineData("&rec.OPRDEFNDESC.Value")]
    [InlineData("&irec.OPRDEFNDESC.Value")]
    [InlineData("&rec.GetField(Field.OPRDEFNDESC).Value")]
    [InlineData("&la.Len")]
    [InlineData("&rec")]
    [InlineData("(&s)")]
    public void Names_that_compile_are_not_flagged(string arg)
    {
        var diags = Check(Class($"   If All({arg}) Then &x = 1; End-If;"));
        Assert.Empty(NameErrors(diags));
    }

    [Fact]
    public void Record_program_constant_and_literal_are_errors_but_fields_and_variables_are_not()
    {
        var diags = Check(@"
Constant &KONST = ""a"";
Global string &g;
Local string &s;
Local number &x;
If All(OPRDEFNDESC, PSOPRDEFN.OPRDEFNDESC, &s, &g) Then &x = 1; End-If;
If All(&KONST) Then &x = 1; End-If;
If All(""abc"") Then &x = 1; End-If;
", "PSOPRDEFN");
        var errors = NameErrors(diags).ToList();
        Assert.Equal(2, errors.Count);
        Assert.Contains(errors, d => d.Message.Contains("constant &KONST"));
        Assert.Contains(errors, d => d.Message.Contains("needs a variable or record field name"));
    }

    [Fact]
    public void Function_parameter_in_a_record_program_is_fine()
    {
        var diags = Check(@"
Function F(&p As string)
   Local number &x;
   If All(&p) Then &x = 1; End-If;
End-Function;
");
        Assert.Empty(NameErrors(diags));
    }

    // ---- SQLExec / Fetch outputs (run-time failure "parameter N is neither a record object nor a name") ----

    private const string Sql = "\"SELECT OPRDEFNDESC FROM PSOPRDEFN WHERE OPRID = :1\"";

    [Theory]
    [InlineData("&total", "instance variable")]
    [InlineData("&Amount", "property")]
    [InlineData("%This.Amount", "property")]
    [InlineData("&KONST", "constant")]
    public void SQLExec_output_into_instance_property_or_constant_is_an_error(string arg, string kind)
    {
        var diags = Check(Class($"   SQLExec({Sql}, &p, {arg});"));
        var d = Assert.Single(OutputErrors(diags));
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Contains($"SQLExec can't return a value into the {kind} {arg}", d.Message);
        Assert.Contains("parameter 3 is neither a record object nor a name", d.Message);
        Assert.Contains("Local string &", d.Message);
    }

    [Theory]
    [InlineData("&s")]
    [InlineData("&g")]
    [InlineData("&c")]
    [InlineData("&p")]
    [InlineData("&arr[1]")]
    [InlineData("&irec.OPRDEFNDESC.Value")]
    [InlineData("PSOPRDEFN.OPRDEFNDESC")]
    public void SQLExec_outputs_that_work_are_not_flagged(string arg)
    {
        var diags = Check(Class($"   SQLExec({Sql}, &p, {arg});"));
        Assert.Empty(OutputErrors(diags));
    }

    [Fact]
    public void SQLExec_bind_from_an_instance_variable_is_fine()
    {
        var diags = Check(Class($"   SQLExec({Sql}, &total, &s);"));
        Assert.Empty(OutputErrors(diags));
    }

    [Fact]
    public void SQLExec_with_a_repeated_bind_counts_it_once()
    {
        var diags = Check(Class("   SQLExec(\"SELECT 'x' FROM PSCLOCK WHERE :1 = :1 AND ':2' = 'a'\", &total, &s);\n" +
                                "   SQLExec(\"SELECT 'x' FROM PSCLOCK WHERE :1 = :1\", &s, &total);"));
        var d = Assert.Single(OutputErrors(diags));
        Assert.Contains("parameter 3", d.Message);
    }

    [Fact]
    public void SQLExec_that_is_not_a_select_or_not_a_literal_is_not_flagged()
    {
        var diags = Check(Class("   SQLExec(\"UPDATE PSCLOCK SET LASTREFRESHDTTM = %CurrentDateTimeIn WHERE :1 = 'a'\", &total);\n" +
                                "   SQLExec(&s, &total);\n" +
                                "   SQLExec(SQL.ZZ_SOME_SQL, &p, &total);"));
        Assert.Empty(OutputErrors(diags));
    }

    [Theory]
    [InlineData("&total", "instance variable")]
    [InlineData("&Amount", "property")]
    public void Fetch_into_instance_or_property_is_an_error(string arg, string kind)
    {
        var diags = Check(Class($"   &q = CreateSQL(\"SELECT OPRDEFNDESC FROM PSOPRDEFN\");\n   While &q.Fetch({arg})\n   End-While;"));
        var d = Assert.Single(OutputErrors(diags));
        Assert.Contains($"Fetch can't return a value into the {kind} {arg}", d.Message);
        Assert.Contains("parameter 1 is neither a record object nor a name", d.Message);
    }

    [Fact]
    public void Fetch_on_an_instance_SQL_or_a_CreateSQL_call_is_checked_too()
    {
        var diags = Check(Class("   If &isql.Fetch(&s, &total) Then End-If;\n" +
                                "   If CreateSQL(\"SELECT 'a' FROM PSCLOCK\").Fetch(&total) Then End-If;"));
        var errors = OutputErrors(diags).ToList();
        Assert.Equal(2, errors.Count);
        Assert.Contains(errors, d => d.Message.Contains("parameter 2"));
    }

    [Fact]
    public void Fetch_into_locals_or_on_another_object_is_not_flagged()
    {
        var diags = Check(Class("   &q = CreateSQL(\"SELECT OPRDEFNDESC FROM PSOPRDEFN\");\n" +
                                "   While &q.Fetch(&s)\n   End-While;\n" +
                                "   If &rec.Fetch(&total) Then End-If;"));
        Assert.Empty(OutputErrors(diags));
    }
}
