using AppRefiner.Commands.BuiltIn;
using AppRefiner.Database;
using AppRefiner.LiveProject;
using AppRefiner.Properties;

namespace AppRefiner.ProjectSync
{
    /// <summary>The connection, project snapshot and folder a sync command works on.</summary>
    public sealed record SyncTarget(IDataManager DataManager, LiveProjectState State, SyncContext Context)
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
                new SyncContext(baseDir, appDesigner.DBName, oprid, toolsRelease, SyncSettings.Filter()));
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

    /// <summary>Project sync's settings in AppRefiner (Project Tools tab).</summary>
    public static class SyncSettings
    {
        /// <summary>The name filter from the Project Tools tab (prefixes, PeopleTools definitions).</summary>
        public static SyncFilter Filter() => new(
            SyncFilter.ParsePrefixes(Settings.Default.ProjectSyncPrefix),
            Settings.Default.ProjectSyncIncludePeopleTools);
    }
}
