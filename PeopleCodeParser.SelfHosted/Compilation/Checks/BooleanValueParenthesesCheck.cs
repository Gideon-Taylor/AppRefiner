using PeopleCodeParser.SelfHosted.Lexing;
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
            // An assignment that is a call argument or another assignment's value is how a broken comparison parses
            // (F(&x = 1 And &y > 2) is Assign(&x, 1 And ...)): the argument / parser error already covers it whole
            case AssignmentNode assignment when assignment.Parent is not (FunctionCallNode or AssignmentNode):
                CheckValue(ctx, assignment.Value, "Assignment left hand side of type Boolean is not compatible with right hand side of type <left operand's type>.", sink);
                break;
            case LocalVariableDeclarationWithAssignmentNode declaration:
                CheckValue(ctx, declaration.InitialValue, "Assignment left hand side of type Boolean is not compatible with right hand side of type <left operand's type>.", sink);
                break;
            case ReturnStatementNode { Value: { } value }:
                CheckValue(ctx, value, "Expression type incorrect for function result.", sink);
                break;
            case FunctionCallNode call:
                foreach (var argument in call.Arguments)
                    CheckValue(ctx, argument, "Invalid function parameter type.", sink, isArgument: true);
                break;
            case EvaluateStatementNode evaluate:
                foreach (var when in evaluate.WhenClauses)
                    if (when.Operator == null)
                        CheckValue(ctx, when.Condition, "Operands of comparison must be of same type.", sink);
                break;
        }
    }

    private static void CheckValue(CompileCheckContext ctx, ExpressionNode? value, string compilerMessage, IDiagnosticSink sink, bool isArgument = false)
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

        string? text = ctx.Program.Tokens is { } tokens && value.FirstToken is { } first && value.LastToken is { } last
            ? TokenText.Join(tokens, first, last)
            : null;
        string fix = text != null ? $"write ({text})" : "wrap the whole expression in parentheses";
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
            $"parentheses as a whole: {fix}. App Designer refuses it unwrapped here ({refusal}); only If, While " +
            "and Until conditions take it bare."));
    }

    private static bool IsBooleanOperator(BinaryOperator op) => op is
        BinaryOperator.Equal or BinaryOperator.NotEqual or BinaryOperator.LessThan or BinaryOperator.LessThanOrEqual or
        BinaryOperator.GreaterThan or BinaryOperator.GreaterThanOrEqual or BinaryOperator.And or BinaryOperator.Or;
}
