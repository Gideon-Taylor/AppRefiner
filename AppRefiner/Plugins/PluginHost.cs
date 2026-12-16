using System.Collections.Concurrent;
using System.Reflection;

namespace AppRefiner.Plugins
{
    /// <summary>
    /// Creates the <see cref="IAppRefinerPlugin"/>s (AppRefiner's own and those in the plugin DLLs <see cref="PluginManager"/>
    /// loaded) and passes App Designer's events to them. A plugin that throws is logged; the others still hear the event.
    /// </summary>
    public sealed class PluginHost : IPluginHost
    {
        private readonly List<IAppRefinerPlugin> plugins = new();
        private readonly ConcurrentDictionary<string, PluginSettings> settings = new(StringComparer.OrdinalIgnoreCase);
        private readonly Func<IntPtr> mainWindow;

        public PluginHost(Func<IntPtr> mainWindow)
        {
            this.mainWindow = mainWindow;
        }

        public IntPtr MainWindowHandle => mainWindow();

        public IReadOnlyList<IAppRefinerPlugin> Plugins => plugins;

        public PluginSettings SettingsFor(string pluginName) => settings.GetOrAdd(pluginName, PluginSettings.ForPlugin);

        /// <summary>Creates and initializes every plugin not created yet. Call after <see cref="PluginManager.LoadPlugins"/>.</summary>
        public void Load()
        {
            var types = PluginManager.DiscoverPluginTypes()
                .Concat(SafeTypes(Assembly.GetExecutingAssembly()).Where(IsPlugin))
                .Distinct();
            foreach (var type in types)
            {
                if (plugins.Any(p => p.GetType() == type)) continue;
                try
                {
                    var plugin = (IAppRefinerPlugin)Activator.CreateInstance(type)!;
                    plugin.Initialize(this);
                    plugins.Add(plugin);
                    Debug.Log($"Plugins: loaded {plugin.Name} ({type.Assembly.GetName().Name})");
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, $"Plugins: creating {type.FullName} failed");
                }
            }
        }

        internal static bool IsPlugin(Type t) =>
            typeof(IAppRefinerPlugin).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface && t.GetConstructor(Type.EmptyTypes) != null;

        private static IEnumerable<Type> SafeTypes(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { return ex.Types.OfType<Type>(); }
        }

        /// <summary>Each plugin's settings panel, with its name, for those that have one.</summary>
        public IEnumerable<(string Name, Control Panel)> SettingsPanels()
        {
            foreach (var plugin in plugins)
            {
                Control? panel = null;
                try { panel = plugin.CreateSettingsPanel(); }
                catch (Exception ex) { Debug.LogException(ex, $"Plugins: {plugin.Name}'s settings panel failed"); }
                if (panel != null) yield return (plugin.Name, panel);
            }
        }

        public void DefinitionSaved(DefinitionSaved saved) => Raise(p => p.OnDefinitionSaved(saved), "OnDefinitionSaved");

        public void AppDesignerExited(uint processId) => Raise(p => p.OnAppDesignerExited(processId), "OnAppDesignerExited");

        private void Raise(Action<IAppRefinerPlugin> handler, string what)
        {
            foreach (var plugin in plugins)
            {
                try { handler(plugin); }
                catch (Exception ex) { Debug.LogException(ex, $"Plugins: {plugin.Name}.{what} failed"); }
            }
        }
    }
}
