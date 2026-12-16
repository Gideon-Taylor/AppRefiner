namespace AppRefiner.Plugins
{
    /// <summary>
    /// A feature that lives outside AppRefiner's own code: found by <see cref="PluginHost"/> in AppRefiner's assembly and
    /// in the plugin directory's DLLs, created once, and told about what happens in App Designer. Its commands, stylers,
    /// linters and the rest are discovered as before (<see cref="PluginManager"/>); this is for what those can't do: its
    /// own settings, and reacting to saves and App Designer instances coming and going.
    /// <para>Events arrive on the UI thread and must return quickly: start longer work on a background task.</para>
    /// </summary>
    public interface IAppRefinerPlugin
    {
        /// <summary>The plugin's name, as its settings and log lines show it. Also names its settings file: keep it stable.</summary>
        string Name { get; }

        /// <summary>Called once, before any event, with what AppRefiner offers plugins.</summary>
        void Initialize(IPluginHost host) { }

        /// <summary>
        /// True when the plugin has settings (<see cref="CreateSettingsPanel"/>): the plugin manager offers Configure... for it.
        /// </summary>
        bool HasSettings => false;

        /// <summary>
        /// The plugin's settings, or null for none. AppRefiner shows it in a settings window titled <see cref="Name"/>,
        /// opened from the plugin manager; the control reads and saves the values itself (<see cref="IPluginHost.SettingsFor"/>).
        /// Called each time the window opens; the control is disposed when it closes.
        /// </summary>
        Control? CreateSettingsPanel() => null;

        /// <summary>App Designer saved the definition in <see cref="DefinitionSaved.Editor"/>.</summary>
        void OnDefinitionSaved(DefinitionSaved saved) { }

        /// <summary>An App Designer instance AppRefiner was tracking exited.</summary>
        void OnAppDesignerExited(uint processId) { }
    }

    /// <summary>A save App Designer made: the editor (its caption is current) and the instance it belongs to (null if not known).</summary>
    public sealed record DefinitionSaved(ScintillaEditor Editor, string Caption, AppDesignerProcess? AppDesigner);

    /// <summary>What AppRefiner offers its plugins.</summary>
    public interface IPluginHost
    {
        /// <summary>AppRefiner's main window, for owning dialogs that aren't about one App Designer.</summary>
        IntPtr MainWindowHandle { get; }

        /// <summary>The settings store of the plugin named <paramref name="pluginName"/>.</summary>
        PluginSettings SettingsFor(string pluginName);
    }
}
