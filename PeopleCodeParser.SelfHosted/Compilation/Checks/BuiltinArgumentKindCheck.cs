using System.Text.RegularExpressions;
using PeopleCodeParser.SelfHosted.Nodes;
using PeopleCodeParser.SelfHosted.Visitors.Models;

namespace PeopleCodeParser.SelfHosted.Compilation.Checks;

/// <summary>
/// Arguments some builtins need to be names, not values. Probed on 8.63 (compile through
/// PeopleCodeProgram.UpdateProgram, run through a rolled-back class on EP92U058):
/// <list type="bullet">
/// <item>All / None / AllOrNone / OnlyOne / OnlyOneOrNone refuse to compile ("Field or temporary
/// variable name required.") with an instance variable, a property (&amp;Prop or %This.Prop), a
/// constant, a literal, an operator expression, a function or method call, or a system variable.
/// Record fields, Local / Global / Component variables, parameters, array elements (even of an
/// instance array) and object properties (&amp;rec.FIELD.Value) all compile.</item>
/// <item>SQLExec outputs and SQL.Fetch arguments compile with anything, but an instance variable or
/// property of a value type (string, any, ...; an instance Record works) or a constant fails every run ("parameter N is neither a record object nor a
/// name."). Binds take anything.</item>
/// </list>
/// Pure AST + scope registry: runs without a database.
/// </summary>
public sealed class BuiltinArgumentKindCheck : CompileCheckBase
{
    private static readonly HashSet<string> NameFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "All", "None", "AllOrNone", "OnlyOne", "OnlyOneOrNone"
    };

    /// <summary>Declared types an output can't be stored into when the variable is an instance variable or property.</summary>
    private static readonly HashSet<string> ValueTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "string", "number", "integer", "float", "date", "datetime", "time", "boolean", "any"
    };

    private const string CompilerMessage = "Field or temporary variable name required.";

    public override CheckRequirement Requirement => CheckRequirement.NotRequired;

    public override void OnNode(AstNode node, CompileCheckContext ctx, IDiagnosticSink sink)
    {
        if (node is not FunctionCallNode call)
            return;

        if (call.Function is IdentifierNode { IdentifierType: IdentifierType.Generic } fn)
        {
            if (NameFunctions.Contains(fn.Name))
            {
                foreach (var arg in call.Arguments)
                    CheckName(fn.Name, arg, ctx, sink);
            }
            else if (fn.Name.Equals("SQLExec", StringComparison.OrdinalIgnoreCase))
            {
                int first = FirstSqlExecOutput(call);
                for (int i = first; i < call.Arguments.Count; i++)
                    CheckOutput("SQLExec", "SqlExec", i + 1, call.Arguments[i], ctx, sink);
            }
            return;
        }

        if (call.Function is MemberAccessNode { MemberName: var member, Target: var target }
            && member.Equals("Fetch", StringComparison.OrdinalIgnoreCase)
            && IsSqlObject(target, ctx))
        {
            for (int i = 0; i < call.Arguments.Count; i++)
                CheckOutput("Fetch", "SQL.Fetch", i + 1, call.Arguments[i], ctx, sink);
        }
    }

    private static void CheckName(string fn, ExpressionNode arg, CompileCheckContext ctx, IDiagnosticSink sink)
    {
        if (Member(arg, ctx) is { } member)
        {
            string text = member.Display;
            string kind = KindName(member.Variable.Kind);
            string fix = member.Variable.Kind == VariableKind.Constant
                ? $"Pass a local variable instead (Local {TypeOf(member.Variable)} &tmp = {text};) or name a record field."
                : $"Copy it to a local variable first (Local {TypeOf(member.Variable)} &tmp = {text};) and pass &tmp, or name a record field.";
            Report(sink, DiagnosticCode.NameArgumentRequired, arg,
                $"{fn}() can't take the {kind} {text}: App Designer refuses it (\"{CompilerMessage}\"). {fix}");
            return;
        }

        string? what = arg switch
        {
            LiteralNode => "a literal",
            BinaryOperationNode or UnaryOperationNode => "an expression",
            FunctionCallNode => "a function or method call result",
            IdentifierNode { IdentifierType: IdentifierType.SystemVariable } sys when !IsThisOrSuper(sys) => $"the system variable {sys.Name}",
            _ => null
        };
        if (what == null)
            return;

        Report(sink, DiagnosticCode.NameArgumentRequired, arg,
            $"{fn}() needs a variable or record field name, not {what}: App Designer refuses it (\"{CompilerMessage}\"). " +
            "Assign the value to a local variable first and pass that.");
    }

    private static void CheckOutput(string fn, string runtimeName, int parameter, ExpressionNode arg, CompileCheckContext ctx, IDiagnosticSink sink)
    {
        if (Member(arg, ctx) is not { } member)
            return;

        // Probed: string, number, integer, float, date, datetime, time, boolean and any instance variables and string
        // properties fail; an instance Record works as an output
        // (arrays fail for locals too, with another message). Other object types weren't probed: left alone.
        if (member.Variable.Kind != VariableKind.Constant && !ValueTypes.Contains(TypeOf(member.Variable)))
            return;

        string text = member.Display;
        string type = TypeOf(member.Variable);
        string fix = member.Variable.Kind == VariableKind.Constant
            ? $"Fetch into a local variable instead (Local {type} &tmp;)."
            : $"Fetch into a local variable (Local {type} &tmp;), then assign {text} = &tmp;.";
        // Probed: SQLExec into an instance boolean fails with another message (a local boolean works); Fetch as the rest
        string runtime = fn == "SQLExec" && member.Variable.Kind == VariableKind.Instance
                         && type.Equals("boolean", StringComparison.OrdinalIgnoreCase)
            ? "for an instance boolean App Designer reports \"SQLExec: 0 select list items in parameter list\""
            : $"\"{runtimeName}: parameter {parameter} is neither a record object nor a name.\"";
        // A warning, not an error: it compiles (only every run fails), and an error would stop submit_changes from
        // taking a delivered program that already has such a call after an unrelated edit.
        Report(sink, DiagnosticCode.InvalidOutputArgument, arg,
            $"{fn} can't return a value into the {KindName(member.Variable.Kind)} {text}: it compiles, but every run fails " +
            $"({runtime}). {fix}", DiagnosticSeverity.Warning);
    }

    /// <summary>The instance variable, property or constant <paramref name="arg"/> names, or null for anything else.</summary>
    private static (VariableInfo Variable, string Display)? Member(ExpressionNode arg, CompileCheckContext ctx)
    {
        VariableInfo? variable = arg switch
        {
            // &Prop for a property with get/set isn't a variable at all: App Designer says "Variable &Prop was not declared."
            IdentifierNode { IdentifierType: IdentifierType.UserVariable } id
                => Resolve(id.Name, ctx) is { Kind: VariableKind.Property, DeclarationNode: PropertyNode { HasGet: true } or PropertyNode { HasSet: true } }
                    ? null
                    : Resolve(id.Name, ctx),
            // %This.Prop: only the class's own property (an inherited one isn't in this program's registry)
            MemberAccessNode { Target: IdentifierNode { IdentifierType: IdentifierType.SystemVariable } t } m
                when t.Name.Equals("%This", StringComparison.OrdinalIgnoreCase)
                => Resolve(m.MemberName, ctx) is { Kind: VariableKind.Property } p ? p : null,
            _ => null
        };
        if (variable?.Kind is not (VariableKind.Instance or VariableKind.Property or VariableKind.Constant))
            return null;
        string display = arg is MemberAccessNode ma ? $"%This.{ma.MemberName}" : ((IdentifierNode)arg).Name;
        return (variable, display);
    }

    /// <summary>
    /// The variable <paramref name="name"/> resolves to from the current scope, innermost first; a
    /// property is registered without its &amp;, so &amp;Prop falls back to Prop (as the scope visitor does).
    /// </summary>
    private static VariableInfo? Resolve(string name, CompileCheckContext ctx)
    {
        var scope = ctx.ScopeData.GetCurrentScope();
        return Find(name) ?? (name.StartsWith('&') ? Find(name[1..]) : null);

        VariableInfo? Find(string n)
        {
            foreach (var s in scope.GetScopeChain())
            {
                var v = ctx.ScopeData.GetVariablesDeclaredInScope(s)
                    .FirstOrDefault(x => x.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
                if (v != null)
                    return v;
            }
            return null;
        }
    }

    /// <summary>
    /// Index of SQLExec's first output argument: past the SQL and its binds when the SQL is a literal
    /// SELECT (binds run to the highest :n placeholder outside quoted strings: probed, ":1 ... :3" takes three). Anything else (not a
    /// literal, not a SELECT) has no output this can place, so it returns past the end.
    /// </summary>
    private static int FirstSqlExecOutput(FunctionCallNode call)
    {
        if (call.Arguments.Count < 2
            || call.Arguments[0] is not LiteralNode { LiteralType: LiteralType.String, Value: string sql })
            return int.MaxValue;

        string text = sql.TrimStart();
        if (!text.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            && !text.StartsWith("%SELECT", StringComparison.OrdinalIgnoreCase))
            return int.MaxValue;

        string unquoted = Regex.Replace(text, "'[^']*'", "''");
        int binds = Regex.Matches(unquoted, @":(\d+)").Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(0).Max();
        return 1 + binds;
    }

    /// <summary>A SQL object: a variable declared SQL, or a CreateSQL / GetSQL call.</summary>
    private static bool IsSqlObject(ExpressionNode target, CompileCheckContext ctx) => target switch
    {
        IdentifierNode { IdentifierType: IdentifierType.UserVariable } id
            => Resolve(id.Name, ctx)?.Type.Trim().Equals("SQL", StringComparison.OrdinalIgnoreCase) == true,
        FunctionCallNode { Function: IdentifierNode f }
            => f.Name.Equals("CreateSQL", StringComparison.OrdinalIgnoreCase) || f.Name.Equals("GetSQL", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private static bool IsThisOrSuper(IdentifierNode id) =>
        id.Name.Equals("%This", StringComparison.OrdinalIgnoreCase) || id.Name.Equals("%Super", StringComparison.OrdinalIgnoreCase);

    private static string KindName(VariableKind kind) => kind switch
    {
        VariableKind.Instance => "instance variable",
        VariableKind.Property => "property",
        _ => "constant"
    };

    private static string TypeOf(VariableInfo variable) =>
        string.IsNullOrWhiteSpace(variable.Type) ? "any" : variable.Type.Trim();

    private static void Report(IDiagnosticSink sink, DiagnosticCode code, AstNode node, string message,
                               DiagnosticSeverity severity = DiagnosticSeverity.Error) =>
        sink.Report(new CompileDiagnostic(code, severity, node.SourceSpan, message));
}
