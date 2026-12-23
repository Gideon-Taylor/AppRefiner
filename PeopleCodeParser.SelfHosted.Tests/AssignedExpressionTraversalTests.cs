using PeopleCodeParser.SelfHosted.Nodes;
using PeopleCodeParser.SelfHosted.Tests.Compilation;
using PeopleCodeParser.SelfHosted.Visitors;
using PeopleCodeParser.SelfHosted.Visitors.Models;
using PeopleCodeTypeInfo.Inference;
using PeopleCodeTypeInfo.Types;
using Xunit;
using static PeopleCodeParser.SelfHosted.Tests.ParseTestHelper;

namespace PeopleCodeParser.SelfHosted.Tests;

/// <summary>
/// The value of a plain assignment is walked by the scoped visitor itself, not by the base
/// traversal. Constructor arguments and interpolated expressions there must be visited in full,
/// and once, exactly as in a <c>Local</c> declaration's initial value.
/// </summary>
public class AssignedExpressionTraversalTests
{
    private const string Prelude = "Local PKG:Factory &f = create PKG:Factory();\nLocal PKG:Svc &s;\n";

    private static TypeMetadata Extract(string source, string qualifiedName)
    {
        var (program, errors) = Parse(source);
        Assert.Empty(errors);
        return TypeMetadataBuilder.ExtractMetadata(program, qualifiedName);
    }

    private static ProgramNode TypeCheck(string source)
    {
        var resolver = new FakeTypeMetadataResolver();
        resolver.AddClass("PKG:Config", Extract("class Config\nend-class;\n", "PKG:Config"));
        resolver.AddClass("PKG:Other", Extract("class Other\nend-class;\n", "PKG:Other"));
        resolver.AddClass("PKG:Factory", Extract(
            "class Factory\n" +
            "   method Get() Returns PKG:Config;\n" +
            "   method GetOther() Returns PKG:Other;\n" +
            "   method Copy(&cfg As PKG:Config) Returns PKG:Config;\n" +
            "end-class;\n", "PKG:Factory"));
        resolver.AddClass("PKG:Svc", Extract(
            "class Svc\n" +
            "   method Svc(&cfg As PKG:Config);\n" +
            "end-class;\n", "PKG:Svc"));

        var (program, parseErrors) = Parse(source);
        Assert.Empty(parseErrors);

        TypeInferenceVisitor.Run(program, TypeMetadataBuilder.ExtractMetadata(program), resolver);
        TypeCheckerVisitor.Run(program, resolver, resolver.Cache);
        return program;
    }

    /// <summary>Counts the visits a subclass of the scoped visitor receives.</summary>
    private sealed class VisitCounter : ScopedAstVisitor<object>
    {
        public List<string> Visited { get; } = new();

        public override void VisitIdentifier(IdentifierNode node)
        {
            Visited.Add(node.Name);
            base.VisitIdentifier(node);
        }

        public override void VisitAppClassType(AppClassTypeNode node)
        {
            Visited.Add(node.TypeName);
            base.VisitAppClassType(node);
        }

        public override void VisitStringFragment(StringFragment node)
        {
            Visited.Add(node.Text);
            base.VisitStringFragment(node);
        }
    }

    private static VisitCounter Visit(string source)
    {
        var (program, errors) = Parse(source);
        Assert.Empty(errors);
        var counter = new VisitCounter();
        program.Accept(counter);
        return counter;
    }

    [Theory]
    [InlineData("&s = create PKG:Svc(&f.Get());")]
    [InlineData("Local PKG:Svc &s2 = create PKG:Svc(&f.Get());")]
    public void Constructor_argument_call_is_typed(string statement)
    {
        var program = TypeCheck(Prelude + statement);

        var argument = program.FindDescendants<ObjectCreationNode>().Last().Arguments.Single();
        Assert.Equal("PKG:Config", Assert.IsType<AppClassTypeInfo>(argument.GetInferredType()).QualifiedName);
        Assert.Empty(program.GetAllTypeErrors());
    }

    [Theory]
    [InlineData("&s = create PKG:Svc(&f.GetOther());")]
    [InlineData("Local PKG:Svc &s2 = create PKG:Svc(&f.GetOther());")]
    public void Constructor_argument_call_of_the_wrong_type_errors_once(string statement)
    {
        var error = Assert.Single(TypeCheck(Prelude + statement).GetAllTypeErrors());

        Assert.Contains("Argument 1", error.Message);
    }

    [Theory]
    [InlineData("&s = create PKG:Svc(&f.Copy(&f.GetOther()));")]
    [InlineData("Local PKG:Svc &s2 = create PKG:Svc(&f.Copy(&f.GetOther()));")]
    public void Call_nested_in_a_constructor_argument_is_checked_once(string statement)
    {
        var error = Assert.Single(TypeCheck(Prelude + statement).GetAllTypeErrors());

        Assert.Contains("Argument 1", error.Message);
    }

    [Fact]
    public void Interpolated_call_is_typed()
    {
        var program = TypeCheck(Prelude + "Local string &t;\n&t = $\"a{&f.Get()}b\";");

        var interpolation = program.FindDescendants<Interpolation>().Single();
        Assert.Equal("PKG:Config",
            Assert.IsType<AppClassTypeInfo>(interpolation.Expression!.GetInferredType()).QualifiedName);
    }

    [Theory]
    [InlineData("&o = create PKG:Svc(&v);")]
    [InlineData("&o = create PKG:Svc(Foo(&v));")]
    [InlineData("&o = create PKG:Svc(1 + &v);")]
    [InlineData("&o = create PKG:Svc(create PKG:Other(&v));")]
    [InlineData("&o = Foo(create PKG:Svc(&v));")]
    [InlineData("&o = create PKG:Svc(&v).Run();")]
    [InlineData("&o = $\"a{&v}b\";")]
    [InlineData("&o = $\"a{Foo(&v)}b\";")]
    public void Variable_is_read_once(string assignment)
    {
        var visitor = Visit("Local any &v;\n" + assignment);

        var variable = visitor.GetAllVariables().Single(v => v.Name == "&v");
        Assert.Single(variable.References, r => r.ReferenceType == ReferenceType.Read);
        Assert.Single(visitor.Visited, name => name == "&v");
    }

    [Fact]
    public void Created_class_is_visited_once()
    {
        var visitor = Visit("&o = create PKG:Svc(create PKG:Other(&v));");

        Assert.Single(visitor.Visited, name => name == "PKG:Svc");
        Assert.Single(visitor.Visited, name => name == "PKG:Other");
    }

    [Fact]
    public void Interpolated_string_fragments_are_visited_once()
    {
        var visitor = Visit("&o = $\"before{&v}after\";");

        Assert.Single(visitor.Visited, name => name == "before");
        Assert.Single(visitor.Visited, name => name == "after");
    }
}
