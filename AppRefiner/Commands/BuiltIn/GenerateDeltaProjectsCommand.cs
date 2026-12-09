using AppRefiner.Dialogs;
using AppRefiner.LiveProject;

namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Opens <see cref="DeltaProjectsWindow"/>: builds BASE and DEL projects from two full projects.
    /// Needs a database connection and App Designer on an empty, unsaved project.
    /// </summary>
    public class GenerateDeltaProjectsCommand : BaseCommand
    {
        private const string Title = "Generate Delta Projects";

        public override string CommandName => "Project: Generate Delta Projects";

        public override string CommandDescription =>
            "Compare two full projects and build a BASE project (new and changed items) and a DEL project (items that are gone, as deletes)";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            var mainForm = context.MainForm;
            if (appDesigner == null || mainForm == null) return;

            Task.Delay(100).ContinueWith(_ =>
            {
                try
                {
                    if (appDesigner.DataManager is not { IsConnected: true })
                    {
                        DebugProjectUi.ShowText(appDesigner, Title, "Connect AppRefiner to this App Designer's database first.");
                        return;
                    }
                    if (!DeltaProjects.IsBlankSlate(appDesigner, out string problem))
                    {
                        DebugProjectUi.ShowText(appDesigner, Title,
                            "Generate Delta Projects builds new projects in App Designer, so it starts from an empty, unsaved project.\r\n\r\n" +
                            problem + " Then run it again.");
                        return;
                    }
                    var mainHandle = System.Diagnostics.Process.GetProcessById((int)appDesigner.ProcessId).MainWindowHandle;
                    mainForm.Invoke(() => new DeltaProjectsWindow(appDesigner, mainHandle).Show(new WindowWrapper(mainHandle)));
                }
                catch (Exception ex)
                {
                    Debug.Log($"{Title}: {ex}");
                    DebugProjectUi.ShowText(appDesigner, Title, $"Couldn't start: {ex.Message}");
                }
            });
        }
    }
}
