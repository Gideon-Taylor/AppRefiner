using AppRefiner.Database;
using AppRefiner.Database.SqlProxy;

namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>Whether a query that fails in App Designer is reported as failed (<see cref="SqlProxyFailureCheck"/>).</summary>
    public class DebugSqlFailureCommand : BaseCommand
    {
        private const string Title = "SQL Proxy - Test Failing Queries";

        public override string CommandName => "Debug: SQL Proxy - Test Failing Queries";

        public override string CommandDescription => "Send a few queries, some wrong on purpose, and check that each failure is reported as one. Only reads; App Designer may show SQL errors";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;
            DebugProjectUi.Run(appDesigner, Title, () =>
            {
                if (appDesigner.DataManager is not SqlProxyDataManager { IsConnected: true, Connection: SqlProxyDbConnection connection })
                    return Task.FromResult<string?>("Connect through the SQL proxy first.");
                string report = SqlProxyFailureCheck.Run(connection).Report;
                Debug.Log($"{Title}: {report}");
                return Task.FromResult<string?>($"Database {appDesigner.DBName}, PeopleTools {appDesigner.ToolsVersion ?? "unknown"}\r\n\r\n{report}");
            });
        }
    }
}
