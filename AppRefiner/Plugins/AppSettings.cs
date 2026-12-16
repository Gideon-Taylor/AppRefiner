namespace AppRefiner.Plugins
{
    /// <summary>The AppRefiner settings plugins may read (the settings themselves stay internal to the app).</summary>
    public static class AppSettings
    {
        /// <summary>The "Format SQL" setting: SQL editors are formatted when they open.</summary>
        public static bool FormatSql => Properties.Settings.Default.betterSQL;
    }
}
