using AppRefiner.Database;
using AppRefiner.LiveProject;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.References;
using AppRefiner.Properties;

namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Debug-only: writes the open project's supported definitions to
    /// &lt;sync dir&gt;/&lt;DBNAME&gt;/&lt;OPRID&gt;/&lt;project&gt;/ (see <see cref="ProjectSyncEngine"/>).
    /// May become a setting-driven live sync instead of a command.
    /// </summary>
    public class DebugSyncProjectCommand : BaseCommand
    {
        private const string Title = "Sync Project to Folder";

        public override string CommandName => "Debug: Sync Project to Folder";

        public override string CommandDescription => "Write the open project's PeopleCode, SQL, HTML, records, fields, roles, permission lists, App Engine, Integration Broker and process definitions to the project sync directory";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            DebugProjectUi.Run(appDesigner, Title, () => Task.FromResult<string?>(Sync(appDesigner)));
        }

        private static string? Sync(AppDesignerProcess appDesigner)
        {
            var target = SyncTarget.Resolve(appDesigner, out string? problem);
            if (target == null) return problem;

            var report = new ProjectSyncEngine().Sync(target.State, target.DataManager, target.Context);
            Debug.Log($"ProjectSync: {report.DefinitionsSynced} definitions to {report.Root} in {report.Elapsed.TotalMilliseconds:F0} ms");
            return report.ToText();
        }
    }

    /// <summary>The connection, project snapshot and folder a sync command works on.</summary>
    internal sealed record SyncTarget(IDataManager DataManager, LiveProjectState State, SyncContext Context)
    {
        public string Root => SyncPaths.ProjectRoot(Context.BaseDirectory, Context.DbName, Context.Oprid, State.Name);

        /// <summary>
        /// Null with <paramref name="problem"/> set to show the user, or null with no problem if
        /// the user cancelled choosing a sync directory.
        /// </summary>
        public static SyncTarget? Resolve(AppDesignerProcess appDesigner, out string? problem)
        {
            problem = null;
            var dataManager = appDesigner.DataManager;
            if (dataManager == null || !dataManager.IsConnected)
            {
                problem = "No database connection for this App Designer. Connect first.";
                return null;
            }

            string? baseDir = ProjectSyncDirectory.EnsureDirectory(appDesigner);
            if (baseDir == null) return null; // cancelled

            if (string.IsNullOrWhiteSpace(appDesigner.DBName))
            {
                problem = "Couldn't tell which database this App Designer is signed in to (title bar not read yet).";
                return null;
            }

            string? oprid = appDesigner.GetOprid(out string? opridFailure);
            if (oprid == null)
            {
                problem = $"Couldn't read the signed-in OPRID: {opridFailure}";
                return null;
            }

            LiveProjectState? state = appDesigner.GetLiveProjectState(out string? stateFailure);
            if (state == null)
            {
                problem = $"Couldn't read the project: {stateFailure}";
                return null;
            }
            if (state.Status != LiveProjectStatus.Ok)
            {
                problem = $"Couldn't read the project: {state.Status}{(state.Error.Length > 0 ? $" - {state.Error}" : "")}";
                return null;
            }

            string toolsRelease;
            try
            {
                toolsRelease = dataManager.GetToolsVersion();
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectSync: tools version unavailable: {ex.Message}");
                toolsRelease = string.Empty;
            }

            return new SyncTarget(dataManager, state,
                new SyncContext(baseDir, appDesigner.DBName, oprid, toolsRelease, SyncFilter.FromSettings()));
        }
    }

    /// <summary>
    /// Debug-only: finds what the synced project's code refers to (app classes, function
    /// libraries, SQL, HTML, records, fields, roles, permission lists, App Engine), shows the dependency tree,
    /// and on approval writes it under <c>.refs/</c> (see <see cref="ReferenceLoader"/>).
    /// </summary>
    public class DebugLoadReferencesCommand : BaseCommand
    {
        private const string Title = "Load Project References";

        public override string CommandName => "Debug: Load Project References";

        public override string CommandDescription => "Find the definitions the synced project's code uses and copy them into its references folder";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            DebugProjectUi.Run(appDesigner, Title, () => Task.FromResult(Load(appDesigner)));
        }

        private static string? Load(AppDesignerProcess appDesigner)
        {
            var target = SyncTarget.Resolve(appDesigner, out string? problem);
            if (target == null) return problem;

            var loader = new ReferenceLoader(target.DataManager, target.Context.Filter);
            var plan = loader.Discover(target.Root, target.State);
            Debug.Log($"ProjectSync references: {plan.Nodes.Count} references, {plan.ToLoad.Count()} to load, in {plan.Elapsed.TotalMilliseconds:F0} ms");

            if (!plan.ToLoad.Any())
                return "Nothing to load.\r\n\r\n" + plan.Summary();

            if (!DebugProjectUi.Confirm(appDesigner, Title, plan.Summary(), "Load"))
                return null;

            var report = loader.Apply(plan);
            return report.ToText() + $"\r\nIndex: {ReferenceLoader.ReferencesIndexFile}";
        }
    }

    /// <summary>
    /// The project sync folder (setting <c>ProjectSyncDirectory</c>, set on the Project Tools tab).
    /// A sync that needs it before it's set asks for it once.
    /// </summary>
    internal static class ProjectSyncDirectory
    {
        /// <summary>The configured directory, prompting for one if none is set. Null if cancelled.</summary>
        internal static string? EnsureDirectory(AppDesignerProcess appDesigner)
        {
            string current = Settings.Default.ProjectSyncDirectory;
            return string.IsNullOrWhiteSpace(current) ? Prompt(appDesigner) : current;
        }

        private static string? Prompt(AppDesignerProcess appDesigner)
        {
            string? value = DebugProjectUi.Prompt(appDesigner, "Project Sync Folder",
                "Folder for project sync and code assist sessions (projects go in <DBNAME>\\<OPRID>\\<project> under it; change it later on AppRefiner's Project Tools tab):",
                Settings.Default.ProjectSyncDirectory);
            if (value == null) return null;

            string path = value.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(path))
                throw new InvalidOperationException($"'{path}' isn't a full path (e.g. C:\\ProjectSync).");
            Settings.Default.ProjectSyncDirectory = path;
            Settings.Default.Save();
            return path;
        }
    }
}
