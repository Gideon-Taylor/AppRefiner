using AppRefiner.Commands;
using AppRefiner.LanguageExtensions;
using AppRefiner.Linters;
using AppRefiner.Stylers;
using AppRefiner.TooltipProviders;
using System.Reflection;

namespace AppRefiner.Plugins
{
    /// <summary>
    /// Manages the loading and discovery of plugins for AppRefiner
    /// </summary>
    public class PluginManager
    {
        private static readonly List<Assembly> LoadedPluginAssemblies = new();

        /// <summary>The Plugins folder beside AppRefiner.exe, where AppRefiner's own plugins are installed.</summary>
        public static string DefaultPluginDirectory =>
            Path.Combine(Path.GetDirectoryName(Application.ExecutablePath) ?? string.Empty, "Plugins");

        /// <summary>
        /// Loads the plugin assemblies in the Plugins folder beside AppRefiner.exe, when it exists, and then those
        /// in <paramref name="pluginDirectory"/> when it is a different folder.
        /// </summary>
        /// <param name="pluginDirectory">The plugin directory the user set (relative to AppRefiner.exe or absolute)</param>
        /// <returns>Number of plugin assemblies loaded</returns>
        public static int LoadPlugins(string pluginDirectory)
        {
            // Clear previously loaded plugin assemblies
            LoadedPluginAssemblies.Clear();

            var directories = new List<string>();
            foreach (var dir in new[] { DefaultPluginDirectory, pluginDirectory })
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                var full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!directories.Contains(full, StringComparer.OrdinalIgnoreCase)) directories.Add(full);
            }

            var dllFiles = directories.SelectMany(d => Directory.GetFiles(d, "*.dll", SearchOption.TopDirectoryOnly));

            foreach (var dllFile in dllFiles)
            {
                // The same plugin in both folders: the first one wins (loading a second copy would duplicate its types)
                var name = Path.GetFileNameWithoutExtension(dllFile);
                if (LoadedPluginAssemblies.Any(a => string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    Debug.Log($"Plugins: skipped {dllFile}; {name} is already loaded from another folder.");
                    continue;
                }

                try
                {
                    // Load the assembly
                    var assembly = Assembly.LoadFrom(dllFile);
                    LoadedPluginAssemblies.Add(assembly);
                }
                catch (Exception ex)
                {
                    // Log the error but continue with other plugins
                    Debug.Log($"Failed to load plugin: {dllFile}. Error: {ex.Message}");
                }
            }

            return LoadedPluginAssemblies.Count;
        }

        /// <summary>The <see cref="IAppRefinerPlugin"/> types in the loaded plugin assemblies (<see cref="PluginHost"/> creates them).</summary>
        public static IEnumerable<Type> DiscoverPluginTypes()
        {
            var pluginTypes = new List<Type>();
            foreach (var assembly in LoadedPluginAssemblies)
            {
                try
                {
                    pluginTypes.AddRange(assembly.GetTypes().Where(PluginHost.IsPlugin));
                }
                catch (Exception ex)
                {
                    Debug.Log($"Error discovering plugin types in assembly {assembly.FullName}: {ex.Message}");
                }
            }
            return pluginTypes;
        }

        /// <summary>
        /// Discovers all linter types from loaded plugin assemblies
        /// </summary>
        /// <returns>Collection of linter types from plugins</returns>
        public static IEnumerable<Type> DiscoverLinterTypes()
        {
            var linterTypes = new List<Type>();

            foreach (var assembly in LoadedPluginAssemblies)
            {
                try
                {
                    // Find all non-abstract types that inherit from BaseLintRule
                    var types = assembly.GetTypes()
                        .Where(t => typeof(BaseLintRule).IsAssignableFrom(t) && !t.IsAbstract);

                    linterTypes.AddRange(types);
                }
                catch (Exception ex)
                {
                    // Log the error but continue with other assemblies
                    Debug.Log($"Error discovering linter types in assembly {assembly.FullName}: {ex.Message}");
                }
            }

            return linterTypes;
        }

        /// <summary>
        /// Discovers all styler types from loaded plugin assemblies
        /// </summary>
        /// <returns>Collection of styler types from plugins</returns>
        public static IEnumerable<Type> DiscoverStylerTypes()
        {
            var stylerTypes = new List<Type>();

            foreach (var assembly in LoadedPluginAssemblies)
            {
                try
                {
                    // Find all non-abstract types that inherit from ScopedStyler (which implements IStyler)
                    var types = assembly.GetTypes()
                        .Where(t => typeof(BaseStyler).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface);

                    stylerTypes.AddRange(types);
                }
                catch (Exception ex)
                {
                    // Log the error but continue with other assemblies
                    Debug.Log($"Error discovering styler types in assembly {assembly.FullName}: {ex.Message}");
                }
            }

            return stylerTypes;
        }

        /// <summary>
        /// Discovers all refactor types from loaded plugin assemblies
        /// </summary>
        /// <returns>Collection of refactor types from plugins</returns>
        public static IEnumerable<Type> DiscoverRefactorTypes()
        {
            var refactorTypes = new List<Type>();

            foreach (var assembly in LoadedPluginAssemblies)
            {
                try
                {
                    // Find all non-abstract types that inherit from ScopedRefactor
                    var types = assembly.GetTypes()
                        .Where(t => typeof(Refactors.BaseRefactor).IsAssignableFrom(t) &&
                               !t.IsAbstract);

                    refactorTypes.AddRange(types);
                }
                catch (Exception ex)
                {
                    // Log the error but continue with other assemblies
                    Debug.Log($"Error discovering refactor types in assembly {assembly.FullName}: {ex.Message}");
                }
            }

            return refactorTypes;
        }

        /// <summary>
        /// Discovers all tooltip provider types from loaded plugin assemblies
        /// </summary>
        /// <returns>Collection of tooltip provider types from plugins</returns>
        public static IEnumerable<Type> DiscoverTooltipProviderTypes()
        {
            var tooltipProviderTypes = new List<Type>();

            foreach (var assembly in LoadedPluginAssemblies)
            {
                try
                {
                    // Find all non-abstract types that implement BaseTooltipProvider
                    var types = assembly.GetTypes()
                        .Where(t => typeof(BaseTooltipProvider).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface);

                    tooltipProviderTypes.AddRange(types);
                }
                catch (Exception ex)
                {
                    // Log the error but continue with other assemblies
                    Debug.Log($"Error discovering tooltip provider types in assembly {assembly.FullName}: {ex.Message}");
                }
            }

            return tooltipProviderTypes;
        }

        /// <summary>
        /// Discovers all command types from loaded plugin assemblies
        /// </summary>
        /// <returns>Collection of command types from plugins</returns>
        public static IEnumerable<Type> DiscoverCommandTypes()
        {
            var commandTypes = new List<Type>();

            foreach (var assembly in LoadedPluginAssemblies)
            {
                try
                {
                    // Find all non-abstract types that inherit from BaseCommand
                    var types = assembly.GetTypes()
                        .Where(t => typeof(BaseCommand).IsAssignableFrom(t) && !t.IsAbstract);

                    commandTypes.AddRange(types);
                }
                catch (Exception ex)
                {
                    // Log the error but continue with other assemblies
                    Debug.Log($"Error discovering command types in assembly {assembly.FullName}: {ex.Message}");
                }
            }

            return commandTypes;
        }

        /// <summary>
        /// Discovers all language extension types from loaded plugin assemblies
        /// </summary>
        /// <returns>Collection of language extension types from plugins</returns>
        public static IEnumerable<Type> DiscoverLanguageExtensionTypes()
        {
            var extensionTypes = new List<Type>();

            foreach (var assembly in LoadedPluginAssemblies)
            {
                try
                {
                    // Find all non-abstract types that inherit from BaseLanguageExtension
                    var types = assembly.GetTypes()
                        .Where(t => typeof(BaseTypeExtension).IsAssignableFrom(t) && !t.IsAbstract);

                    extensionTypes.AddRange(types);
                }
                catch (Exception ex)
                {
                    // Log the error but continue with other assemblies
                    Debug.Log($"Error discovering language extension types in assembly {assembly.FullName}: {ex.Message}");
                }
            }

            return extensionTypes;
        }

        /// <summary>
        /// Gets metadata about all loaded plugin assemblies
        /// </summary>
        /// <returns>List of plugin metadata</returns>
        public static List<PluginMetadata> GetLoadedPluginMetadata()
        {
            var metadata = new List<PluginMetadata>();

            foreach (var assembly in LoadedPluginAssemblies)
            {
                try
                {
                    var linterCount = assembly.GetTypes()
                        .Count(t => typeof(BaseLintRule).IsAssignableFrom(t) && !t.IsAbstract);

                    var stylerCount = assembly.GetTypes()
                        .Count(t => typeof(BaseStyler).IsAssignableFrom(t) && !t.IsAbstract);

                    var refactorCount = assembly.GetTypes()
                        .Count(t => typeof(Refactors.BaseRefactor).IsAssignableFrom(t) &&
                               !t.IsAbstract);

                    var tooltipProviderCount = assembly.GetTypes()
                        .Count(t => typeof(BaseTooltipProvider).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface);

                    var commandCount = assembly.GetTypes()
                        .Count(t => typeof(BaseCommand).IsAssignableFrom(t) && !t.IsAbstract);

                    var languageExtensionCount = assembly.GetTypes()
                        .Count(t => typeof(BaseTypeExtension).IsAssignableFrom(t) && !t.IsAbstract);

                    var plugin = new PluginMetadata
                    {
                        AssemblyName = assembly.GetName().Name ?? "Unknown",
                        Version = assembly.GetName().Version?.ToString() ?? "Unknown",
                        FilePath = assembly.Location,
                        LinterCount = linterCount,
                        StylerCount = stylerCount,
                        RefactorCount = refactorCount,
                        TooltipProviderCount = tooltipProviderCount,
                        CommandCount = commandCount,
                        LanguageExtensionCount = languageExtensionCount
                    };

                    metadata.Add(plugin);
                }
                catch (Exception ex)
                {
                    // Log the error but continue with other assemblies
                    Debug.Log($"Error getting metadata for assembly {assembly.FullName}: {ex.Message}");
                }
            }

            return metadata;
        }
    }

    /// <summary>
    /// Represents metadata about a loaded plugin
    /// </summary>
    public class PluginMetadata
    {
        public string AssemblyName { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string FilePath { get; set; } = string.Empty;
        public int LinterCount { get; set; }
        public int StylerCount { get; set; }
        public int RefactorCount { get; set; }
        public int TooltipProviderCount { get; set; }
        public int CommandCount { get; set; }
        public int LanguageExtensionCount { get; set; }

        public override string ToString()
        {
            return $"{AssemblyName} v{Version} ({LinterCount} linters, {StylerCount} stylers, {RefactorCount} refactors, {TooltipProviderCount} tooltip providers, {CommandCount} commands, {LanguageExtensionCount} language extensions)";
        }
    }
}
