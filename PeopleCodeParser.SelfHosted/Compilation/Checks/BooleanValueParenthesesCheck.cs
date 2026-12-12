using System.Globalization;
using PeopleCodeParser.SelfHosted.Nodes;

namespace PeopleCodeParser.SelfHosted.Compilation.Checks;

/// <summary>
/// A comparison (=, &lt;&gt;, &lt;, &gt;, &lt;=, &gt;=), And, Or or Not used as a VALUE must be wrapped in
/// parentheses as a whole. Probed on 8.63 (PeopleCodeProgram.UpdateProgram, no save, EP92U058): App Designer
/// refuses <c>&amp;b = &amp;a &lt;&gt; "Y";</c>, <c>Local boolean &amp;b = Not &amp;c;</c>,
/// <c>F(&amp;x = 1)</c>, <c>&amp;o.M(&amp;b And &amp;c)</c>, <c>Return &amp;q And &amp;q;</c>,
/// <c>&amp;rec.F.Visible = Not &amp;b;</c> and a bare comparison, And or Not after <c>When</c>, and
/// compiles them in parentheses (<c>(Not (&amp;t And (&amp;q &lt;= 0)))</c>). Conditions (If, While, Until)
/// take them bare. Function and method arguments count as values even inside a condition.
/// A top-level <c>=</c> in an assignment, initializer or Return already parses as an assignment and the
/// parser reports it; this check covers the rest. Pure AST: runs without a database.
/// </summary>
public sealed class BooleanValueParenthesesCheck : CompileCheckBase
{
    public override CheckRequirement Requirement => CheckRequirement.NotRequired;

    public override void OnNode(AstNode node, CompileCheckContext ctx, IDiagnosticSink sink)
    {
        switch (node)
        {
            case AssignmentNode assignment:
                CheckValue(assignment.Value, "Assignment left hand side of type Boolean is not compatible with right hand side of type ...", sink);
                break;
            case LocalVariableDeclarationWithAssignmentNode declaration:
                CheckValue(declaration.InitialValue, "Assignment left hand side of type Boolean is not compatible with right hand side of type ...", sink);
                break;
            case ReturnStatementNode { Value: { } value }:
                CheckValue(value, "Expression type incorrect for function result.", sink);
                break;
            case FunctionCallNode call:
                foreach (var argument in call.Arguments)
                    CheckValue(argument, "Invalid function parameter type.", sink, isArgument: true);
                break;
            case EvaluateStatementNode evaluate:
                foreach (var when in evaluate.WhenClauses)
                    if (when.Operator == null)
                        CheckValue(when.Condition, "Operands of comparison must be of same type.", sink);
                break;
        }
    }

    private static void CheckValue(ExpressionNode? value, string compilerMessage, IDiagnosticSink sink, bool isArgument = false)
    {
        if (value == null)
            return;

        bool flagged = value switch
        {
            BinaryOperationNode b => IsBooleanOperator(b.Operator),
            UnaryOperationNode { Operator: UnaryOperator.Not } => true,
            // F(&a = "Y") parses as an assignment argument (no parse error there): it's the same comparison
            AssignmentNode { Operator: AssignmentOperator.Assign } => isArgument,
            _ => false
        };
        if (!flagged)
            return;

        string text = Render(value);
        bool logical = value is UnaryOperationNode or BinaryOperationNode { Operator: BinaryOperator.And or BinaryOperator.Or };
        // The probed messages: Not is always "expecting expression"; And/Or stop the value early (a syntax error,
        // or "Wrong number of parameters." in an argument); a comparison keeps only its left operand (compilerMessage)
        string refusal = value is UnaryOperationNode
            ? "\"Syntax error: expecting expression.\""
            : logical
                ? (isArgument ? "\"Wrong number of parameters.\" or a syntax error" : "a syntax error such as \"expecting statement.\"")
                : $"\"{compilerMessage}\" or a syntax error";
        sink.Report(new CompileDiagnostic(
            DiagnosticCode.UnparenthesizedBooleanValue,
            DiagnosticSeverity.Error,
            value.SourceSpan,
            $"{(logical ? "A boolean expression (And, Or, Not)" : "A comparison")} used as a value must be wrapped in " +
            $"parentheses as a whole: write ({text}). App Designer refuses it unwrapped here ({refusal}); only If, While " +
            "and Until conditions take it bare."));
    }

    private static bool IsBooleanOperator(BinaryOperator op) => op is
        BinaryOperator.Equal or BinaryOperator.NotEqual or BinaryOperator.LessThan or BinaryOperator.LessThanOrEqual or
        BinaryOperator.GreaterThan or BinaryOperator.GreaterThanOrEqual or BinaryOperator.And or BinaryOperator.Or;

    /// <summary>PeopleCode text for the message (the check has no source text, only the tree).</summary>
    internal static string Render(ExpressionNode node) => node switch
    {
        BinaryOperationNode b => $"{Render(b.Left)} {(b.Operator is BinaryOperator.And ? "And" : b.Operator is BinaryOperator.Or ? "Or" : b.Operator.GetSymbol())} {Render(b.Right)}",
        UnaryOperationNode { Operator: UnaryOperator.Not } u => $"Not {Render(u.Operand)}",
        UnaryOperationNode { Operator: UnaryOperator.Negate } u => $"-{Render(u.Operand)}",
        AssignmentNode a => $"{Render(a.Target)} = {Render(a.Value)}",
        ParenthesizedExpressionNode p => $"({Render(p.Expression)})",
        IdentifierNode id => id.Name,
        LiteralNode { LiteralType: LiteralType.String, Value: string s } => "\"" + s.Replace("\"", "\"\"") + "\"",
        LiteralNode { LiteralType: LiteralType.Boolean, Value: bool v } => v ? "True" : "False",
        LiteralNode { Value: IFormattable f } => f.ToString(null, CultureInfo.InvariantCulture),
        LiteralNode l => l.ToString(),
        MemberAccessNode m => $"{Render(m.Target)}.{m.MemberName}",
        FunctionCallNode c => $"{Render(c.Function)}({string.Join(", ", c.Arguments.Select(Render))})",
        ArrayAccessNode a => $"{Render(a.Array)}[{string.Join(", ", a.Indices.Select(Render))}]",
        _ => "..."
    };
}
