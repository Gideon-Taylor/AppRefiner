namespace AppRefiner.Database.Models
{
    /// <summary>
    /// Where <see cref="IDataManager.SearchDefinitions"/> looks for one kind of definition: the table, the key columns
    /// returned (in order), the column a name pattern matches, the description column, an optional fixed predicate, and
    /// an optional scope column: a kind with one is searched within one bound scope value (e.g. a portal's PORTAL_NAME).
    /// Every value is a fixed literal from <see cref="IDataManager.DefinitionSearchSource"/>, never user input.
    /// </summary>
    public sealed record DefinitionSearchSpec(string Table, string[] NameColumns, string MatchColumn, string? DescrColumn, string? Filter,
        string? ScopeColumn = null);

    /// <summary>
    /// One definition <see cref="IDataManager.SearchDefinitions"/> found: its key values in the order of
    /// <see cref="DefinitionSearchSpec.NameColumns"/> (trimmed; a date as YYYY-MM-DD) and its description (trimmed, "" when none).
    /// </summary>
    public sealed record DefinitionSearchRow(IReadOnlyList<string> Names, string Description);
}
