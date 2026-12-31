using System.Text;

namespace AppRefiner.Database.SqlProxy
{
    /// <summary>
    /// Asks a database a few questions whose outcome is known, two of them wrong on purpose, and says whether each came back
    /// as what it is: rows, no rows, or a failure. A failure that looks like "no rows" makes a sync leave definitions out
    /// without a word. Only reads.
    /// </summary>
    public static class SqlProxyFailureCheck
    {
        private enum Outcome { Rows, NoRows, Failure }

        private static readonly (string What, string Sql, string[] Binds, Outcome Expected)[] Questions =
        {
            ("A row that is there", "SELECT TOOLSREL FROM %Table(PSSTATUS)", Array.Empty<string>(), Outcome.Rows),
            ("A record that isn't there", "SELECT RECNAME, VERSION FROM %Table(PSRECDEFN) WHERE RECNAME = :1", new[] { "ZZ_NO_SUCH_REC" }, Outcome.NoRows),
            ("A column that doesn't exist", "SELECT ZZ_NO_SUCH_COLUMN FROM %Table(PSSTATUS)", Array.Empty<string>(), Outcome.Failure),
            ("A division by zero in the first row", "SELECT 1/0 AS N FROM %Table(PSSTATUS)", Array.Empty<string>(), Outcome.Failure),
            ("A division by zero in a later row", "SELECT FIELDNAME, 100/(FIELDNUM - 5) AS N FROM %Table(PSRECFIELD) WHERE RECNAME = :1", new[] { "PSRECDEFN" }, Outcome.Failure),
            ("The first question again", "SELECT TOOLSREL FROM %Table(PSSTATUS)", Array.Empty<string>(), Outcome.Rows),
        };

        public static (bool Ok, string Report) Run(SqlProxyDbConnection connection)
        {
            var text = new StringBuilder();
            int wrong = 0;
            foreach (var (what, sql, binds, expected) in Questions)
            {
                Outcome outcome;
                string detail;
                try
                {
                    int rows = connection.ExecuteQuery(sql, binds.Select(SqlProxyBind.String).ToList(), 100).Rows.Count;
                    outcome = rows > 0 ? Outcome.Rows : Outcome.NoRows;
                    detail = $"{rows} row(s)";
                }
                catch (Exception ex)
                {
                    outcome = Outcome.Failure;
                    detail = ex.Message;
                }
                bool right = outcome == expected;
                if (!right) wrong++;
                text.Append($"{(right ? "OK   " : "WRONG")}  {what}: {Name(outcome)}{(right ? "" : $", should be {Name(expected)}")} ({detail})\r\n");
            }
            return (wrong == 0, (wrong == 0 ? "All as they should be.\r\n\r\n" : $"{wrong} of {Questions.Length} WRONG.\r\n\r\n") + text);
        }

        private static string Name(Outcome outcome) => outcome switch { Outcome.Rows => "rows", Outcome.NoRows => "no rows", _ => "a failure" };
    }
}
