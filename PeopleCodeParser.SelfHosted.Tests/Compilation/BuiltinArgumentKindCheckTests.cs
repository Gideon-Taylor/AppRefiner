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
    private static string Class(string body, string setter = "") => @"
class ZZTest
   method Run(&p As string);
   method Helper() Returns string;
   property string Amount;
   property string Name get set;
private
   instance string &total;
   instance array of string &arr;
   instance Record &irec;
   instance SQL &isql;
   instance any &iany;
   instance string &nm;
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

get Name
   /+ Returns String +/
   Return &nm;
end-get;

set Name
   /+ &NewValue as String +/
" + setter + @"
   &nm = &NewValue;
end-set;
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
    [InlineData("%This.Name", "property")]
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
    [InlineData("&rec.GetField(Field.OPRDEFNDESC)")]
    [InlineData("-&x")]
    [InlineData("True")]
    [InlineData("%Session")]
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
    public void SQLExec_output_into_instance_property_or_constant_is_a_warning(string arg, string kind)
    {
        // It compiles (only every run fails), so it's a warning: submit_changes refuses errors, and a delivered
        // program with such a call must still be submittable after an unrelated edit.
        var diags = Check(Class($"   SQLExec({Sql}, &p, {arg});"));
        var d = Assert.Single(OutputErrors(diags));
        Assert.Equal(DiagnosticSeverity.Warning, d.Severity);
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

    // ---- review follow-up probes (2026-12-11) ----

    [Fact]
    public void Get_set_property_as_ampersand_name_is_left_to_the_undeclared_variable_error()
    {
        // App Designer: "Variable &Name was not declared." -- not the name-argument error
        var diags = Check(Class("   If All(&Name) Then &x = 1; End-If;"));
        Assert.Empty(NameErrors(diags));
    }

    [Fact]
    public void Setter_body_new_value_is_fine_but_an_instance_variable_is_not()
    {
        Assert.Empty(NameErrors(Check(Class("", "   Local number &y;\n   If All(&NewValue) Then &y = 1; End-If;"))));
        var d = Assert.Single(NameErrors(Check(Class("", "   Local number &y;\n   If All(&nm) Then &y = 1; End-If;"))));
        Assert.Contains("instance variable &nm", d.Message);
    }

    [Fact]
    public void A_local_shadowing_an_instance_variable_resolves_to_the_local()
    {
        // App Designer refuses the redeclaration itself ("Duplicate temporary variable declaration.")
        var (program, _) = ParseTestHelper.Parse(Class("   Local string &total;\n   If All(&total) Then &x = 1; End-If;"));
        var diags = CompileChecker.Check(program, Array.Empty<ParseError>(), resolver: null, new CompileCheckContextInput(null));
        Assert.Empty(NameErrors(diags));
    }

    [Theory]
    [InlineData("SQLExec(" + Sql + ", &p, %This.Name);", "SQLExec", "%This.Name", "property")]
    [InlineData("SQLExec(" + Sql + ", &p, &iany);", "SQLExec", "&iany", "instance variable")]
    [InlineData("If &q.Fetch(%This.Name) Then End-If;", "Fetch", "%This.Name", "property")]
    [InlineData("If &q.Fetch(%This.Amount) Then End-If;", "Fetch", "%This.Amount", "property")]
    [InlineData("If &q.Fetch(&KONST) Then End-If;", "Fetch", "&KONST", "constant")]
    public void Outputs_proven_to_fail_at_run_time(string statement, string fn, string arg, string kind)
    {
        var d = Assert.Single(OutputErrors(Check(Class("   " + statement))));
        Assert.Contains($"{fn} can't return a value into the {kind} {arg}", d.Message);
    }

    [Theory]
    [InlineData("SQLExec(\"%SelectByKey(:1)\", &irec, &irec);")]
    [InlineData("SQLExec(\"%SelectAll(:1) WHERE OPRID = :2\", &irec, &s, &irec);")]
    [InlineData("&q = CreateSQL(\"%SelectAll(:1)\", &irec);\n   If &q.Fetch(&irec) Then End-If;")]
    [InlineData("SQLExec(\"SELECT 'a' FROM PSCLOCK\", &arr);")]
    public void Object_typed_instance_outputs_are_not_flagged(string statement)
    {
        // An instance Record works as an output (probed); arrays fail for locals too, with another message
        Assert.Empty(OutputErrors(Check(Class("   " + statement))));
    }

    [Fact]
    public void SQLExec_binds_run_to_the_highest_placeholder_number()
    {
        // ":1 ... :3" takes three binds (probed: two binds fail with "0 select list items in parameter list")
        const string sql = "\"SELECT 'x' FROM PSCLOCK WHERE 'a' = :1 AND 'c' = :3\"";
        Assert.Empty(OutputErrors(Check(Class($"   SQLExec({sql}, &s, &s, &total, &s);"))));
        var d = Assert.Single(OutputErrors(Check(Class($"   SQLExec({sql}, &s, &s, &s, &total);"))));
        Assert.Contains("parameter 5", d.Message);
    }

    // ---- value types probed one by one (2026-12-11): every one fails at run time as an instance output ----

    [Theory]
    [InlineData("number")]
    [InlineData("integer")]
    [InlineData("float")]
    [InlineData("date")]
    [InlineData("datetime")]
    [InlineData("time")]
    [InlineData("boolean")]
    public void Value_typed_instance_outputs_are_errors(string type)
    {
        string source = Class("   SQLExec(\"SELECT 'x' FROM PSCLOCK\", &v);\n   If &q.Fetch(&v) Then End-If;")
            .Replace("   instance string &nm;", $"   instance string &nm;\n   instance {type} &v;");
        var errors = OutputErrors(Check(source)).ToList();
        Assert.Equal(2, errors.Count);
        Assert.Contains(errors, d => d.Message.Contains("Fetch can't return a value into the instance variable &v")
                                     && d.Message.Contains("SQL.Fetch: parameter 1 is neither a record object nor a name"));
        // SQLExec into an instance boolean fails with another message (a local boolean works)
        string sqlExecMessage = type == "boolean"
            ? "SQLExec: 0 select list items in parameter list"
            : "SqlExec: parameter 2 is neither a record object nor a name";
        Assert.Contains(errors, d => d.Message.Contains("SQLExec can't return a value into the instance variable &v")
                                     && d.Message.Contains(sqlExecMessage)
                                     && d.Message.Contains($"Local {(type == "float" ? "number" : type)} &tmp;")); // the parser reads float as number
    }
}
