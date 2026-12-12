using PeopleCodeParser.SelfHosted.Compilation;
using PeopleCodeParser.SelfHosted.Lexing;
using Xunit;

namespace PeopleCodeParser.SelfHosted.Tests.Compilation;

/// <summary>
/// A comparison, And, Or or Not used as a value (assigned, declared, passed, returned, an Evaluate When) needs
/// parentheses around the whole expression; If / While / Until conditions take it bare. Probed on 8.63 with
/// PeopleCodeProgram.UpdateProgram (no save); see .superpowers/sdd/2026-12-11-classic-ui-managed/compile-args-report.md.
/// A top-level <c>=</c> in an assignment, initializer or Return parses as an assignment: the parser reports those
/// (its message now quotes the parenthesized fix); the compile check reports the rest.
/// </summary>
public class BooleanValueParenthesesCheckTests
{
    private const string Header = @"Function F(&p As boolean) Returns boolean
   Return &p;
End-Function;

Function F2(&n As number) Returns number
   Return &n;
End-Function;

Local string &a = ""Y"";
Local number &x = 1;
Local number &y = 2;
Local boolean &b;
Local array of boolean &ab = CreateArrayRept(True, 0);
Local array of any &aa;
Local Record &rec = CreateRecord(Record.PSOPRDEFN);
";


    private static IReadOnlyList<CompileDiagnostic> CheckAll(string source)
    {
        var (program, errors) = ParseTestHelper.Parse(source);
        return CompileChecker.Check(program, errors, resolver: null, new CompileCheckContextInput(null));
    }

    private static bool IsComplaint(CompileDiagnostic d) =>
        d.Code == DiagnosticCode.UnparenthesizedBooleanValue
        || (d.Code == DiagnosticCode.SyntaxError && d.Message.Contains("must be wrapped as a whole"));

    /// <summary>Lines (0-based) with a parentheses complaint, from the check or the parser.</summary>
    private static List<int> ComplaintLines(IReadOnlyList<CompileDiagnostic> diags) =>
        diags.Where(IsComplaint).Select(d => d.Span.Start.Line).Distinct().OrderBy(l => l).ToList();

    private static int HeaderLines => Header.Split('\n').Length - 1;

    /// <summary>Statements after the header; returns the statement lines (0-based within <paramref name="statements"/>) complained about.</summary>
    private static List<int> Complaints(string statements, out IReadOnlyList<CompileDiagnostic> diags)
    {
        diags = CheckAll(Header + statements + "\n");
        return ComplaintLines(diags).Select(l => l - HeaderLines).ToList();
    }

    private static void AssertClean(string statements)
    {
        var (program, errors) = ParseTestHelper.Parse(Header + statements + "\n");
        Assert.Empty(errors);
        var diags = CompileChecker.Check(program, errors, resolver: null, new CompileCheckContextInput(null));
        Assert.DoesNotContain(diags, IsComplaint);
    }

    [Theory]
    [InlineData("<>")]
    [InlineData("<")]
    [InlineData(">")]
    [InlineData("<=")]
    [InlineData(">=")]
    public void Comparison_as_a_value_is_an_error_in_every_value_position(string op)
    {
        var lines = Complaints($@"Local boolean &b2 = &a {op} ""Y"";
&b = &a {op} ""Y"";
&b = F(&a {op} ""Y"");
&ab.Push(&a {op} ""Y"");
&rec.OPRID.Visible = &a {op} ""Y"";
&aa = CreateArray(&a {op} ""Y"");
If F(&a {op} ""Y"") Then
   &x = 3;
End-If;
", out var diags);
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6 }, lines);
        var flags = diags.Where(d => d.Code == DiagnosticCode.UnparenthesizedBooleanValue).ToList();
        Assert.Equal(7, flags.Count);
        Assert.All(flags, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
        Assert.All(flags, d => Assert.Contains($"write (&a {op} \"Y\")", d.Message));
    }

    [Fact]
    public void Equals_as_a_value_is_reported_by_the_parser_or_the_check_with_the_fix()
    {
        var lines = Complaints(@"Local boolean &b2 = &a = ""Y"";
&b = &a = ""Y"";
&b = F(&a = ""Y"");
&ab.Push(&a = ""Y"");
&rec.OPRID.Visible = &a = ""Y"";
&aa = CreateArray(&a = ""Y"");
", out var diags);
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5 }, lines);
        Assert.All(diags.Where(IsComplaint), d => Assert.Contains("(&a = \"Y\")", d.Message));
    }

    [Theory]
    [InlineData("=")]
    [InlineData(">=")]
    public void Comparison_returned_is_an_error(string op)
    {
        var diags = CheckAll($"Function G(&a As string) Returns boolean\n   Return &a {op} \"Y\";\nEnd-Function;\n");
        var d = Assert.Single(diags, IsComplaint);
        Assert.Contains($"(&a {op} \"Y\")", d.Message);
    }

    [Fact]
    public void And_Or_Not_as_values_need_parentheses_too()
    {
        var lines = Complaints(@"&b = &x = 1 And &y = 2;
&b = &x = 1 Or &y = 2;
&b = (&x = 1) And (&y = 2);
&b = True And &b;
&b = Not &b;
&b = Not (&x = 1);
&b = F(Not &b);
&b = F((&x = 1) And (&y = 2));
", out _);
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6, 7 }, lines);
    }

    [Fact]
    public void Boolean_operators_on_plain_variables_need_parentheses_as_values()
    {
        var lines = Complaints(@"Local boolean &tracked = True;
Local number &qty = 1;
Local boolean &available;
&available = Not (&tracked And (&qty <= 0));
&b = &b And &tracked;
&b = &b Or &tracked;
Local boolean &b3 = Not &b;
Local boolean &b4 = &b And True;
&b = F(&b And &b);
&ab.Push(Not &b);
&rec.OPRID.Visible = Not &b;
&rec.OPRID.Visible = &b And &b;
", out var diags);
        Assert.Equal(new[] { 3, 4, 5, 6, 7, 8, 9, 10, 11 }, lines);
        Assert.Contains(diags, d => d.Message.Contains("write (Not (&tracked And (&qty <= 0)))"));
    }

    [Fact]
    public void Returned_boolean_operators_need_parentheses()
    {
        var diags = CheckAll("Function G(&q As boolean) Returns boolean\n   Return Not &q;\nEnd-Function;\n" +
                             "Function H(&q As boolean) Returns boolean\n   Return &q And &q;\nEnd-Function;\n");
        Assert.Equal(2, diags.Count(IsComplaint));
    }

    [Fact]
    public void Evaluate_when_with_a_bare_comparison_or_boolean_operator_is_an_error()
    {
        var lines = Complaints(@"Evaluate True
When &a <> ""Y""
   &x = 3;
When Not &b
   &x = 4;
When &b And &b
   &x = 5;
End-Evaluate;
", out _);
        Assert.Equal(new[] { 1, 3, 5 }, lines);
    }

    [Fact]
    public void Method_argument_and_property_assignment_in_a_class()
    {
        var diags = CheckAll(@"class ZZTest
   method Run();
   method M(&p As boolean);
   property boolean Flag;
end-class;

method Run
   Local string &a = ""Y"";
   Local boolean &b;
   %This.M(&a <> ""Y"");
   %This.M(Not &b);
   %This.Flag = &a = ""Y"";
   &Flag = &b And &b;
   %This.M((&a = ""Y""));
   %This.Flag = (Not &b);
end-method;

method M
   /+ &p as Boolean +/
end-method;
");
        Assert.Equal(4, ComplaintLines(diags).Count);
    }

    [Fact]
    public void Parenthesized_values_and_conditions_are_not_flagged()
    {
        AssertClean(@"Local boolean &b2 = (&a = ""Y"");
&b = (&a <> ""Y"");
&b = F((&a = ""Y""));
&ab.Push((&a = ""Y""));
&b = ((&x = 1) And (&y = 2));
&b = (&x = 1 And &y = 2);
&b = (Not (&x = 1));
&b = (Not &b);
&b = F((&x = 1 And &y = 2));
&b = ((&a = ""Y""));
Local string &s = ""x"" | &a;
&x = &x + 1 * 2;
&x = -&y;
If &a = ""Y"" Then
   &x = 3;
End-If;
If &x = 1 And &y = 2 Then
   &x = 3;
End-If;
If Not &x = 1 Then
   &x = 3;
End-If;
If F((&a <> ""Y"")) Then
   &x = 3;
End-If;
While &a = ""Y""
   &a = ""N"";
End-While;
While Not &b
   &b = True;
End-While;
Repeat
   &a = ""N"";
Until &a = ""Y"" Or &b;
Evaluate True
When (&a = ""Y"")
   &x = 3;
End-Evaluate;
Evaluate &x
When = 1
When > 2
   &x = 3;
End-Evaluate;
For &x = 1 To &y
   &a = ""N"";
End-For;
Local boolean &tracked = True;
Local number &qty = 1;
Local boolean &available = (Not (&tracked And (&qty <= 0)));
");
    }

    [Fact]
    public void Returned_parenthesized_values_are_not_flagged()
    {
        var diags = CheckAll("Function G(&a As string) Returns boolean\n   Return (&a = \"Y\" And True);\nEnd-Function;\n");
        Assert.DoesNotContain(diags, IsComplaint);
        Assert.DoesNotContain(diags, d => d.Code == DiagnosticCode.SyntaxError);
    }

    // ---- review round (2026-12-11) ----

    [Theory]
    [InlineData("&b = F(&x = 1 And &y > 2);")]
    [InlineData("&b = &x = 1 And &y > 2;")]
    [InlineData("Local boolean &b2 = &x = 1 And &y > 2;")]
    public void Broken_and_chain_gives_one_complaint_with_the_whole_expression(string statement)
    {
        Complaints(statement, out var diags);
        var d = Assert.Single(diags, IsComplaint);
        Assert.Contains("(&x = 1 And &y > 2)", d.Message);
    }

    [Fact]
    public void Broken_and_chain_returned_gives_one_complaint()
    {
        var diags = CheckAll("Function G(&x As number, &y As number) Returns boolean\n   Return &x = 1 And &y > 2;\nEnd-Function;\n");
        var d = Assert.Single(diags, IsComplaint);
        Assert.Contains("(&x = 1 And &y > 2)", d.Message);
    }

    [Fact]
    public void Fix_text_comes_from_the_source()
    {
        Complaints("&b = &rec.Name <> Record.PSOPRDEFN;\n&b = F(-&x < F2(&y - 1));", out var diags);
        var flags = diags.Where(d => d.Code == DiagnosticCode.UnparenthesizedBooleanValue).ToList();
        Assert.Equal(2, flags.Count);
        Assert.Contains(flags, d => d.Message.Contains("write (&rec.Name <> Record.PSOPRDEFN)"));
        Assert.Contains(flags, d => d.Message.Contains("write (-&x < F2(&y - 1))"));
        Assert.All(flags, d => Assert.DoesNotContain("...", d.Message));
    }

    [Fact]
    public void Two_line_expression_with_a_comment_gives_one_sensible_message()
    {
        Complaints("&b = &x > 1 /* big */\n   And &y < 2;", out var diags);
        var d = Assert.Single(diags, IsComplaint);
        Assert.Contains("write (&x > 1 And &y < 2)", d.Message);
    }

    [Theory]
    [InlineData("&a Not = &b", "&a Not = &b")]
    [InlineData("F ( - 1 , &x )", "F(-1, &x)")]
    [InlineData("&x - 1", "&x - 1")]
    [InlineData("create PKG : Sub : Cls ( ) . Run ( &a [ 1 ] )", "create PKG:Sub:Cls().Run(&a[1])")]
    [InlineData("Not ( &b And /* c */ &c )", "Not (&b And &c)")]
    public void Token_text_spacing(string source, string expected)
    {
        var tokens = new PeopleCodeLexer(source).TokenizeAll()
            .Where(t => !t.Type.IsTrivia() && t.Type != TokenType.EndOfFile).ToList();
        Assert.Equal(expected, TokenText.Join(tokens, tokens[0], tokens[^1]));
    }

    [Fact]
    public void Evaluate_when_with_Or_is_an_error_and_an_operator_form_or_a_wrapped_one_is_not()
    {
        Assert.Equal(new[] { 1 }, Complaints("Evaluate True\nWhen &b Or &b\n   &x = 3;\nEnd-Evaluate;", out _));
        Assert.Equal(new[] { 1 }, Complaints("Evaluate &x\nWhen &y = 2\n   &x = 3;\nEnd-Evaluate;", out _));
        AssertClean("Evaluate &a\nWhen = \"A\"\n   &x = 3;\nEnd-Evaluate;\nEvaluate True\nWhen (&b Or &b)\n   &x = 3;\nEnd-Evaluate;");
    }

    [Fact]
    public void More_conditions_and_plain_values_are_not_flagged()
    {
        AssertClean(@"Local SQL &sql = CreateSQL(""SELECT OPRID FROM PSOPRDEFN"");
If (&x = 1) And (&y = 2) Then
   &x = 3;
End-If;
If (&x = 1 And &y = 2) Then
   &x = 3;
End-If;
If Not &b Then
   &x = 3;
End-If;
If &b And Not F(&b) Then
   &x = 3;
End-If;
While Not &sql.Fetch(&a)
   &x = 3;
End-While;
&b = All(&a);
&b = &rec.IsChanged;
&b = F(&b);
&x = Len(""x"" | &a);
&b = (&a Not = ""Y"");
");
    }

    // ---- re-review (2026-12-11) ----

    [Fact]
    public void Parser_wrap_error_only_swallows_the_complaint_inside_its_own_span()
    {
        var lines = Complaints("&b = &x = 1; &b = &a <> \"Y\";", out var diags);
        Assert.Equal(2, diags.Count(IsComplaint));
        Assert.Contains(diags, d => d.Code == DiagnosticCode.UnparenthesizedBooleanValue && d.Message.Contains("(&a <> \"Y\")"));
    }

    [Fact]
    public void Broken_chain_over_two_lines_gives_one_complaint()
    {
        Complaints("&b = &x = 1\n   And &y > 2;", out var diags);
        var d = Assert.Single(diags, IsComplaint);
        Assert.Contains("(&x = 1 And &y > 2)", d.Message);
    }

    [Fact]
    public void Wrapped_Not_equal_parses_as_a_value_and_an_argument()
    {
        AssertClean("&b = (&a Not = \"Y\");\n&b = F((&a Not = \"Y\"));");
    }

    [Fact]
    public void Program_tokens_are_a_snapshot()
    {
        var (program, _) = ParseTestHelper.Parse("Local number &x = 1;");
        Assert.NotNull(program.Tokens);
        Assert.IsNotType<List<Token>>(program.Tokens);
    }

    [Fact]
    public void Bare_Not_equal_in_an_argument_is_a_syntax_error_with_the_wrap_hint()
    {
        var diags = CheckAll(Header + "&b = F(&a Not = \"Y\");\n");
        Assert.Contains(diags, d => d.Code == DiagnosticCode.SyntaxError && d.Message.Contains("'Not =' comparison used as a value must be wrapped"));
    }
}
