namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Command to disconnect from the current database
    /// </summary>
    public class DatabaseDisconnectCommand : BaseCommand
    {
        public override string CommandName => "Database: Disconnect DB";

        public override string CommandDescription => "Disconnect from current database";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner?.DataManager != null;

        public override void Execute(CommandContext context)
        {
            if (context.ActiveAppDesigner != null)
            {
                context.MainForm?.DisconnectDatabase(context.ActiveAppDesigner);
            }
        }
    }
}
