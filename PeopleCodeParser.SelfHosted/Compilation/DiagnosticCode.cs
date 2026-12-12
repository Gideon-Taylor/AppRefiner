namespace PeopleCodeParser.SelfHosted.Compilation;

/// <summary>
/// Stable, machine-readable identity for each compile diagnostic. Doubles as the
/// quick-fix routing key on the AppRefiner side and the MCP payload key later.
/// Do not renumber or repurpose existing members.
/// </summary>
public enum DiagnosticCode
{
    // Explicit values are load-bearing: these codes are a stable wire/routing contract
    // (quick-fix map keys, future MCP payload keys). Assigning them pins each member so a
    // future mid-list insertion cannot silently renumber the rest. Append new members with
    // the next unused value; never renumber or repurpose existing ones.
    SyntaxError = 0,
    TypeError = 1,
    TypeWarning = 2,
    MissingSemicolon = 3,
    RedeclaredVariable = 4,
    UndefinedVariable = 5,
    ClassNameMismatch = 6,
    InvalidAppClass = 7,
    UnimportedClass = 8,
    AmbiguousClassReference = 9,
    InvalidMemberAccess = 10,
    MissingConstructor = 11,
    MissingMethodImplementation = 12,
    UnimplementedAbstractMember = 13,
    UndeclaredFunction = 14,
    NotAllPathsReturn = 15,
    InvalidBreakContinue = 16,
    MissingReturnValue = 17,
    UnexpectedReturnValue = 18,
    DuplicateMember = 19,
    MissingPropertyAccessor = 20,
    AssignmentToConstant = 21,
    ThisOutsideClass = 22,
    MissingSuperCall = 23,
    InaccessibleMember = 24,
    /// <summary>
    /// Bare or qualified buffer field is not defined on the referenced record
    /// (e.g. ACCTLOCK in record PeopleCode whose default record has no such field).
    /// </summary>
    UnknownRecordField = 25,
    /// <summary>
    /// Assignment to a read-only property of a component interface or one of its items.
    /// </summary>
    ReadOnlyCompIntfcProperty = 26,
    /// <summary>
    /// Call to a standard method (Cancel, Create, Find, Get, Save) the CI doesn't enable.
    /// </summary>
    DisabledCompIntfcMethod = 27,
    /// <summary>
    /// CompIntfc.X names a component interface the database doesn't have.
    /// </summary>
    UnknownComponentInterface = 28,
    /// <summary>
    /// Non-class program uses a &amp;variable it never declares; PeopleCode auto-declares it.
    /// Warning only, and reported only when
    /// <see cref="CompileCheckContextInput.ReportAutoDeclaredVariables"/> is set.
    /// </summary>
    AutoDeclaredVariable = 29,
    /// <summary>
    /// All/None/AllOrNone/OnlyOne/OnlyOneOrNone given something other than a field or variable
    /// name (an instance variable, property, constant, literal, expression or call result). App
    /// Designer refuses it: "Field or temporary variable name required."
    /// </summary>
    NameArgumentRequired = 30,
    /// <summary>
    /// SQLExec / SQL.Fetch output into an instance variable, property or constant. It compiles,
    /// but every run fails: "parameter N is neither a record object nor a name." A warning (it compiles).
    /// </summary>
    InvalidOutputArgument = 31,
    /// <summary>
    /// A comparison, And, Or or Not used as a value (assigned, declared, passed as an argument, returned,
    /// an Evaluate When) without parentheses around the whole expression. App Designer refuses it;
    /// conditions (If, While, Until) take them bare.
    /// </summary>
    UnparenthesizedBooleanValue = 32,
}
