using AppRefiner.Database;
using AppRefiner.Dialogs;

namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Command to connect to database for advanced functionality
    /// </summary>
    public class DatabaseConnectCommand : BaseCommand
    {
        public override string CommandName => "Database: Connect to DB";

        public override string CommandDescription => "Connect to database for advanced functionality";

        public override bool RequiresActiveEditor => false;

        // A connection that has dropped can be replaced without disconnecting first
        public override bool IsEnabled(CommandContext context) =>
            context.ActiveAppDesigner != null && context.ActiveAppDesigner.DataManager is not { IsConnected: true };

        public override void Execute(CommandContext context)
        {
            if (context.ActiveAppDesigner != null)
            {
                var mainHandle = context.ActiveAppDesigner.MainWindowHandle;
                var handleWrapper = new WindowWrapper(mainHandle);
                DBConnectDialog dialog = new(mainHandle, context.ActiveAppDesigner.DBName, context.ActiveAppDesigner);
                dialog.StartPosition = FormStartPosition.CenterParent;

                if (dialog.ShowDialog(handleWrapper) == DialogResult.OK)
                {
                    IDataManager? manager = dialog.DataManager;
                    if (manager != null)
                    {
                        // Centralized path stamps connection metadata + refreshes the grid
                        var mainForm = context.MainForm as MainForm;
                        mainForm?.ApplyDatabaseConnection(
                            context.ActiveAppDesigner, manager, dialog.ConnectionDescription, dialog.ToolsVersion, dialog.SettingsKey);
                    }
                }
            }
            else
            {
                Debug.Log("Database Connect command: no Application Designer session detected; dialog not shown.");
            }
        }
    }
}
