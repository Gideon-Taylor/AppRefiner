using PeopleCodeParser.SelfHosted.Nodes;
using PeopleCodeParser.SelfHosted.Visitors;
using PeopleCodeTypeInfo.Contracts;
using PeopleCodeTypeInfo.Inference;

namespace PeopleCodeParser.SelfHosted.Compilation;

/// <summary>
/// Small input DTO carried into <see cref="CompileChecker.Check"/> and forwarded to the
/// per-run <see cref="CompileCheckContext"/>. Kept separate from the context so callers
/// don't construct the driver-coupled context themselves.
/// </summary>
/// <param name="ExpectedClassName">
/// Final path segment of the class being compiled (used by ClassNameMismatchCheck).
/// </param>
/// <param name="SelfMetadata">
/// Optional live in-editor metadata for the class being compiled. When supplied, checks
/// that resolve members on the current ("self") class use it in preference to the
/// DB-backed resolver, so members added but not yet saved are recognized. Must carry the
/// FULL qualified class path so it matches the QualifiedName inference stamps onto %This.
/// </param>
/// <param name="DefaultRecordName">
/// Record definition for record-field PeopleCode (bare buffer field context). Null outside
/// that context.
/// </param>
/// <param name="ReportAutoDeclaredVariables">
/// Report undeclared &amp;variables in non-class programs as
/// <see cref="DiagnosticCode.AutoDeclaredVariable"/> warnings. Off for the editor, where the
/// optional UndefinedVariables styler covers that case; on for code assist checks.
/// </param>
public readonly record struct CompileCheckContextInput(
    string? ExpectedClassName,
    TypeMetadata? SelfMetadata = null,
    string? DefaultRecordName = null,
    bool ReportAutoDeclaredVariables = false);

/// <summary>
/// Public entry point for the compile checker pipeline. Collects parser errors, runs the
/// type checker (when a resolver is supplied), runs the single-traversal check driver,
/// then returns one sorted, deduplicated diagnostic list.
/// </summary>
public static class CompileChecker
{
    /// <summary>The part of the parser's "comparison in a value slot" errors that marks them (see PeopleCodeParser).</summary>
    internal const string ParserWrapMessage = "must be wrapped as a whole";

    // Grows across phases. Order here is not significant; results are sorted at the end.
    // Constructed per Check() call: several checks are stateful (they accumulate per-run
    // data, resetting on the ProgramNode), and shared static instances raced when
    // Check() ran concurrently (e.g. xUnit test classes in parallel).
    private static ICompileCheck[] CreateChecks() => new ICompileCheck[]
    {
        new Checks.ClassNameMismatchCheck(),
        new Checks.UndefinedVariableCheck(),
        new Checks.RedeclaredVariableCheck(),
        new Checks.MissingSemicolonCheck(),
        new Checks.InvalidAppClassCheck(),
        new Checks.UnimportedClassCheck(),
        new Checks.AmbiguousClassReferenceCheck(),
        new Checks.InvalidMemberAccessCheck(),
        new Checks.UnknownRecordFieldCheck(),
        new Checks.ComponentInterfaceCheck(),
        new Checks.UndeclaredFunctionCheck(),
        new Checks.MissingMethodImplementationCheck(),
        new Checks.MissingConstructorCheck(),
        new Checks.MissingSuperCallCheck(),
        new Checks.InvalidBreakContinueCheck(),
        new Checks.NotAllPathsReturnCheck(),
        new Checks.MissingReturnValueCheck(),
        new Checks.UnexpectedReturnValueCheck(),
        new Checks.DuplicateMemberCheck(),
        new Checks.MissingPropertyAccessorCheck(),
        new Checks.AssignmentToConstantCheck(),
        new Checks.ThisOutsideClassCheck(),
        new Checks.BuiltinArgumentKindCheck(),
        new Checks.BooleanValueParenthesesCheck(),
        // NOTE: unimplemented abstract members are intentionally NOT a compile check.
        // They are an advisory code smell (they do not stop compilation) and are surfaced
        // separately by AppRefiner's UnimplementedAbstractMembers styler, so they never trip
        // the unified "Compiler errors" indicator.
    };

    public static IReadOnlyList<CompileDiagnostic> Check(
        ProgramNode program,
        IReadOnlyList<ParseError> parserErrors,
        ITypeMetadataResolver? resolver,
        CompileCheckContextInput context,
        ICollection<(string Source, Exception Error)>? failures = null)
    {
        var sink = new ListDiagnosticSink();

        // NullTypeMetadataResolver is the stand-in used when no DB is connected — every
        // GetTypeMetadata returns null. Treating it as "no resolver" prevents
        // existence checks (InvalidAppClass, etc.) from flagging every app class path.
        if (resolver is NullTypeMetadataResolver)
            resolver = null;

        // 1. Parse-level diagnostics.
        foreach (var err in parserErrors)
            sink.Report(new CompileDiagnostic(
                DiagnosticCode.SyntaxError, DiagnosticSeverity.Error, err.Location, err.Message));

        // 2. Type errors/warnings (requires inference already run + a resolver).
        if (resolver != null)
        {
            // Isolate the whole type-check step. A single fault in TypeCheckerVisitor (or
            // while collecting its results) must not abort Check(): the parse-level
            // diagnostics already in the sink and the driver's AST checks (phase 3) must
            // both survive. This mirrors the driver's per-check isolation. The library has
            // no Debug facility, so the exception is intentionally swallowed.
            try
            {
                TypeCheckerVisitor.Run(program, resolver, resolver.Cache);
                foreach (var te in program.GetAllTypeErrors())
                    sink.Report(new CompileDiagnostic(
                        DiagnosticCode.TypeError, DiagnosticSeverity.Error, te.Node.SourceSpan, te.Message));
                foreach (var tw in program.GetAllTypeWarnings())
                    sink.Report(new CompileDiagnostic(
                        DiagnosticCode.TypeWarning, DiagnosticSeverity.Warning, tw.Node.SourceSpan, tw.Message));
            }
            catch (Exception ex)
            {
                failures?.Add(("TypeChecker", ex));
                // Type-checker fault: keep already-collected diagnostics; fall through to
                // the driver so AST/semantic checks still run.
            }
        }

        // 3. Single dispatch traversal for AST/semantic checks.
        var active = CreateChecks()
            .Where(c => c.Requirement != CheckRequirement.Required || resolver != null)
            .ToList();
        if (active.Count > 0)
        {
            var driver = new CompileCheckDriver(active, sink);
            driver.Context = new CompileCheckContext(
                program, resolver, context.ExpectedClassName, driver,
                context.SelfMetadata, context.DefaultRecordName,
                context.ReportAutoDeclaredVariables);
            driver.Run(program);
            if (failures != null)
                foreach (var (check, exception) in driver.Failures)
                    failures.Add((check.GetType().Name, exception));
        }

        // A comparison the parser already told to wrap (a top-level '=' in a value slot) needs no second, partial
        // complaint from BooleanValueParenthesesCheck about what the parser made of the rest of it: drop a
        // code-32 diagnostic whose span lies inside such a parser error's span.
        var wrapSpans = sink.Diagnostics
            .Where(d => d.Code == DiagnosticCode.SyntaxError && d.Message.Contains(ParserWrapMessage, StringComparison.Ordinal))
            .Select(d => d.Span)
            .ToList();
        if (wrapSpans.Count > 0)
            sink.Diagnostics.RemoveAll(d => d.Code == DiagnosticCode.UnparenthesizedBooleanValue
                && wrapSpans.Any(w => w.Start.ByteIndex <= d.Span.Start.ByteIndex && d.Span.End.ByteIndex <= w.End.ByteIndex));

        // 4. Sort by start offset, then stable by code; dedupe exact repeats.
        return sink.Diagnostics
            .OrderBy(d => d.Span.Start.ByteIndex)
            .ThenBy(d => d.Code)
            .Distinct()
            .ToList();
    }

    private sealed class ListDiagnosticSink : IDiagnosticSink
    {
        public readonly List<CompileDiagnostic> Diagnostics = new();
        public void Report(CompileDiagnostic diagnostic) => Diagnostics.Add(diagnostic);
    }
}
