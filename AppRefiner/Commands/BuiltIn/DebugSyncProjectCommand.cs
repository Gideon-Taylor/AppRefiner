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

            string? baseDir = DebugSetProjectSyncDirectoryCommand.EnsureDirectory(appDesigner);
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
    /// and on approval writes it under <c>references/</c> (see <see cref="ReferenceLoader"/>).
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

    /// <summary>Debug-only: sets the base directory project sync writes under.</summary>
    public class DebugSetProjectSyncDirectoryCommand : BaseCommand
    {
        public override string CommandName => "Debug: Set Project Sync Directory";

        public override string CommandDescription => "Choose the base folder that project sync writes <DBNAME>/<OPRID>/<project> folders under";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            DebugProjectUi.Run(appDesigner, "Project Sync Directory", () =>
            {
                string? chosen = Prompt(appDesigner);
                return Task.FromResult<string?>(chosen == null ? null : $"Project sync directory set to:\r\n{chosen}");
            });
        }

        /// <summary>The configured directory, prompting for one if none is set. Null if cancelled.</summary>
        internal static string? EnsureDirectory(AppDesignerProcess appDesigner)
        {
            string current = Settings.Default.ProjectSyncDirectory;
            return string.IsNullOrWhiteSpace(current) ? Prompt(appDesigner) : current;
        }

        private static string? Prompt(AppDesignerProcess appDesigner)
        {
            string? value = DebugProjectUi.Prompt(appDesigner, "Project Sync Directory",
                "Base folder for project sync (projects go in <DBNAME>\\<OPRID>\\<project> under it):",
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

    /// <summary>Sets the name prefix(es) project sync and load references are limited to.</summary>
    public class DebugSetProjectSyncPrefixCommand : BaseCommand
    {
        private const string Title = "Project Sync Prefix";

        public override string CommandName => "Debug: Set Project Sync Prefix";

        public override string CommandDescription => "Limit project sync and load references to definitions whose names start with a prefix (e.g. IS_)";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            DebugProjectUi.Run(appDesigner, Title, () =>
            {
                // Not DebugProjectUi.Prompt: an empty value is an answer here (clear the prefix), not a cancel.
                var mainHandle = System.Diagnostics.Process.GetProcessById((int)appDesigner.ProcessId).MainWindowHandle;
                using var dialog = new Dialogs.TextPromptDialog(Title,
                    "Only sync and load definitions starting with (comma-separated; record PeopleCode also matches FUNCLIB_/WEBLIB_ + prefix). Empty = no prefix:",
                    Settings.Default.ProjectSyncPrefix, mainHandle);
                if (dialog.ShowDialog(new WindowWrapper(mainHandle)) != DialogResult.OK)
                    return Task.FromResult<string?>(null);

                var prefixes = SyncFilter.ParsePrefixes(dialog.Value).Select(p => p.ToUpperInvariant()).ToList();
                Settings.Default.ProjectSyncPrefix = string.Join(",", prefixes);
                Settings.Default.Save();
                return Task.FromResult<string?>($"Project sync filter: {SyncFilter.FromSettings().Describe()}");
            });
        }
    }

    /// <summary>Toggles whether project sync and load references include PeopleTools (PPLTOOLS) definitions.</summary>
    public class DebugToggleProjectSyncPeopleToolsCommand : BaseCommand
    {
        public override string CommandName => "Debug: Toggle Project Sync PeopleTools Definitions";

        public override string CommandDescription => "Include or skip definitions last updated by PPLTOOLS when syncing the project and loading references (skipped by default)";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            Settings.Default.ProjectSyncIncludePeopleTools = !Settings.Default.ProjectSyncIncludePeopleTools;
            Settings.Default.Save();
            DebugProjectUi.Run(appDesigner, "Project Sync PeopleTools Definitions",
                () => Task.FromResult<string?>($"Project sync filter: {SyncFilter.FromSettings().Describe()}"));
        }
    }
}
