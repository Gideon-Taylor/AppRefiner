using AppRefiner.Dialogs;

namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Command to run all linters on the entire project and generate a report
    /// </summary>
    public class LintProjectCommand : BaseCommand
    {
        public override string CommandName => "Project: Lint Project";

        public override string CommandDescription => "Run all linters on the entire project and generate a report";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner?.DataManager != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner?.DataManager != null && context.LinterManager != null)
            {
                var mainHandle = appDesigner.MainWindowHandle;

                context.MainForm?.Invoke(() =>
                {
                    using var lintDialog = new LintProjectProgressDialog(context.LinterManager, appDesigner, mainHandle);
                    lintDialog.ShowDialog(new WindowWrapper(mainHandle));
                });
            }
        }
    }
}
