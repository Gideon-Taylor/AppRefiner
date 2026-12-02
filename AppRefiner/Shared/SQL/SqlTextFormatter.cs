using SQL.Formatter;
using SQL.Formatter.Core;
using SQL.Formatter.Language;

namespace AppRefiner.Shared.SQL
{
    /// <summary>
    /// PeopleSoft SQL laid out the way AppRefiner's "Format SQL" shows it in an editor (meta-SQL such as
    /// %DateOut and :1 binds understood). Project sync writes SQL this way, so the agent, the review diff
    /// and the database read-back all see one layout.
    /// </summary>
    public static class SqlTextFormatter
    {
        private static readonly FormatConfig Config = FormatConfig.Builder().Indent("  ")
            .Uppercase(true)
            .LinesBetweenQueries(2)
            .MaxColumnLength(80)
            .Build();

        /// <summary>Formatted (lines separated by "\n", no trailing spaces). Throws if the formatter can't read it.</summary>
        public static string Format(string sql) =>
            SqlFormatter.Of(Dialect.StandardSql)
                .Extend(cfg => cfg.PlusSpecialWordChars("%").PlusNamedPlaceholderTypes(new[] { ":" }).PlusOperators(new[] { "%Concat" }))
                .Format(sql, Config);

        /// <summary>Formatted, or the text unchanged when it's blank or the formatter can't read it.</summary>
        public static string TryFormat(string sql)
        {
            if (string.IsNullOrWhiteSpace(sql)) return sql;
            try
            {
                string formatted = Format(sql);
                return string.IsNullOrWhiteSpace(formatted) ? sql : formatted;
            }
            catch (Exception ex)
            {
                Debug.Log($"SQL format failed, kept as is: {ex.Message}");
                return sql;
            }
        }
    }
}
