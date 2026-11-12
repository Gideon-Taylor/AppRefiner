namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Offers the unsaved project changes kept by project recovery for this App Designer's
    /// database and user, including ones from sessions closed normally (which aren't offered
    /// automatically), e.g. after answering "No" to the save prompt by mistake.
    /// </summary>
    public class RecoverProjectChangesCommand : BaseCommand
    {
        public override string CommandName => "Project: Recover Unsaved Changes...";

        public override string CommandDescription =>
            "Review and restore unsaved project changes kept from earlier App Designer sessions";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) =>
            context.ActiveAppDesigner != null && context.MainForm != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            var mainForm = context.MainForm;
            if (appDesigner == null || mainForm == null) return;
            // The recovery service keeps its per-process state on the UI thread.
            mainForm.BeginInvoke(() => mainForm.ProjectRecovery.RecoverOnRequest(appDesigner));
        }
    }
}
