namespace AppRefiner
{
    internal static class Program
    {
        /// <summary>
        ///  The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            DebugUi.Install();
            Database.OracleDbConnection.TnsAdmin = () => Properties.Settings.Default.TNS_ADMIN;
            // One file a run. Not %TEMP%: a remote desktop server can clear that at sign-out.
            Database.SqlProxy.SqlProxyReturnCodes.Start(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AppRefiner", "sql-codes", $"codes-{DateTime.Now:yyyyMMdd-HHmmss}.txt"),
                $"AppRefiner {typeof(Program).Assembly.GetName().Version}, started {DateTime.Now:yyyy-MM-dd HH:mm}");
            // To customize application configuration such as set high DPI settings or default font,
            // see https://aka.ms/applicationconfiguration.
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            ApplicationConfiguration.Initialize();

            if (!Properties.Settings.Default.SettingsUpgraded)
            {
                Properties.Settings.Default.Upgrade();
                Properties.Settings.Default.SettingsUpgraded = true;
                Properties.Settings.Default.Save();
            }

            // Check if this is first run of new version AND user wants to see What's New
            bool shouldShowWhatsNew = false;
            var assembly = System.Reflection.Assembly.GetExecutingAssembly();
            var currentVersion = assembly.GetName().Version?.ToString();

            // Only proceed if we have a valid version and user hasn't disabled the dialog
             if (currentVersion != null && Properties.Settings.Default.ShowWhatsNewDialog)
            {
                var lastSeenVersion = Properties.Settings.Default.LastSeenVersion;

                if (string.IsNullOrEmpty(lastSeenVersion) || lastSeenVersion != currentVersion)
                {
                    shouldShowWhatsNew = true;
                    Properties.Settings.Default.LastSeenVersion = currentVersion;
                    Properties.Settings.Default.Save();
                }
            }

            Application.Run(new MainForm(shouldShowWhatsNew));
        }
    }
}