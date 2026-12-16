using AppRefiner.Plugins;

namespace AppRefiner.CodeAssist
{
    /// <summary>Code assist's settings, in its plugin settings file (<see cref="PluginSettings"/>).</summary>
    public static class CodeAssistSettings
    {
        private static PluginSettings? store;

        /// <summary>The store; <see cref="CodeAssistPlugin.Initialize"/> sets it, anything earlier (the harness) gets the file directly.</summary>
        public static PluginSettings Store
        {
            get => store ??= PluginSettings.ForPlugin(CodeAssistPlugin.PluginName);
            set => store = value;
        }

        /// <summary>The <see cref="CodingAgent"/> a session opens its folder in, by name.</summary>
        public static string Agent
        {
            get => Store.GetString(nameof(Agent), nameof(CodingAgent.ClaudeCode));
            set => Store.Set(nameof(Agent), value);
        }

        public static string CustomCommand
        {
            get => Store.GetString(nameof(CustomCommand));
            set => Store.Set(nameof(CustomCommand), value);
        }

        public static bool LoadReferences
        {
            get => Store.GetBool(nameof(LoadReferences));
            set => Store.Set(nameof(LoadReferences), value);
        }

        public static bool Mcp
        {
            get => Store.GetBool(nameof(Mcp), true);
            set => Store.Set(nameof(Mcp), value);
        }

        public static bool DiffFullFile
        {
            get => Store.GetBool(nameof(DiffFullFile));
            set => Store.Set(nameof(DiffFullFile), value);
        }

        public static int DiffContext
        {
            get => Store.GetInt(nameof(DiffContext), 10);
            set => Store.Set(nameof(DiffContext), value);
        }

        /// <summary>The tablespace chosen per database for new tables (<see cref="Managed.RecordTablespaces"/>'s format).</summary>
        public static string Tablespaces
        {
            get => Store.GetString(nameof(Tablespaces));
            set => Store.Set(nameof(Tablespaces), value);
        }
    }
}
