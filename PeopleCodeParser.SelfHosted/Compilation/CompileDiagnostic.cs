namespace PeopleCodeParser.SelfHosted.Compilation;

/// <summary>
/// The two tiers every compile check reports in. Code assist rejects an agent's change on
/// any Error and never on a Warning, so the split is a contract, not a display hint.
/// </summary>
public enum DiagnosticSeverity
{
    /// <summary>
    /// App Designer would refuse to compile it, or it compiles but is clearly wrong
    /// (e.g. calling a method the component interface doesn't enable). Saved, working
    /// code should never produce one; if it does, the check is misclassified or buggy.
    /// </summary>
    Error,

    /// <summary>
    /// A code smell: compiles and runs, but probably isn't what the author meant
    /// (e.g. not all paths return a value, auto-declared variables).
    /// </summary>
    Warning,
}

/// <summary>
/// One compile finding. FixContext is an opaque payload the check attaches for the
/// UI layer's quick-fix mapping; the library never interprets it.
/// <see cref="IsSecondary"/> marks related "path locus" findings (e.g. NotAllPathsReturn
/// incomplete branch) so the UI can style them differently from the primary signature hit.
/// </summary>
public sealed record CompileDiagnostic(
    DiagnosticCode Code,
    DiagnosticSeverity Severity,
    SourceSpan Span,
    string Message,
    object? FixContext = null,
    bool IsSecondary = false);
