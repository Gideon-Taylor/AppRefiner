using PeopleCodeParser.SelfHosted.Lexing;
using static PeopleCodeParser.SelfHosted.Tests.ParseTestHelper;

namespace PeopleCodeParser.SelfHosted.Tests;

/// <summary>
/// App Designer accepts a line break directly after a string's opening quote (found in delivered
/// code by the database-wide check). Anywhere else in the string a line break still ends it.
/// </summary>
public class LineBreakAfterQuoteTests
{
    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    public void Line_break_after_opening_quote_is_a_line_feed_in_the_string(string lineBreak)
    {
        var source = $"&x = \"{lineBreak}string value\";";
        var lexer = new PeopleCodeLexer(source);
        var tokens = lexer.TokenizeAll();

        Assert.Empty(lexer.Errors);
        var literal = Assert.Single(tokens, t => t.Type == TokenType.StringLiteral);
        // App Designer: the value starts with Char(10) whatever line break the editor text has.
        Assert.Equal("\nstring value", literal.Value);
        Assert.Equal($"\"{lineBreak}string value\"", literal.Text);
    }

    [Fact]
    public void Response_write_forms_from_app_designer_all_parse()
    {
        var (_, errors) = Parse(
            "Local string &readTest;\r\n" +
            "%Response.Write(\"string value from B:Foo() -> \" | &readTest | \"<br />\");\r\n" +
            "%Response.Write(\"\r\nstring value from B:Foo() -> \" | &readTest | \"<br />\");\r\n" +
            "%Response.Write(\"\r\nstring value from B:Foo() -> \" | &readTest | \"\r\n<br />\");\r\n");

        Assert.Empty(errors);
    }

    [Fact]
    public void Line_break_later_in_the_string_still_ends_it()
    {
        var lexer = new PeopleCodeLexer("&x = \"abc\r\ndef\";");
        lexer.TokenizeAll();

        Assert.Contains(lexer.Errors, e => e.Message.Contains("Unterminated string"));
    }

    [Fact]
    public void Lines_after_the_string_are_numbered_correctly()
    {
        var (program, errors) = Parse("&x = \"\r\nabc\";\r\n&y = 1;");

        Assert.Empty(errors);
        var y = program.FindDescendants<Nodes.AssignmentNode>()
            .Single(a => (a.Target as Nodes.IdentifierNode)?.Name == "&y");
        Assert.Equal(2, y.SourceSpan.Start.Line); // zero-based: third line
    }
}
