using AppRefiner.Plugins;

namespace AppRefiner.CodeAssist
{
    /// <summary>
    /// Code assist as AppRefiner sees it: its settings panel, reading saves back into the session folders, and closing the
    /// sessions of an App Designer that exited. Its commands and the applied-change styler are discovered on their own.
    /// </summary>
    public sealed class CodeAssistPlugin : IAppRefinerPlugin
    {
        public const string PluginName = "Code Assist";

        public string Name => PluginName;

        public void Initialize(IPluginHost host)
        {
            CodeAssistSettings.Store = host.SettingsFor(PluginName);
        }

        public bool HasSettings => true;

        public Control? CreateSettingsPanel() => new CodeAssistSettingsPanel();

        /// <summary>
        /// The window's applied changes are in the database now: read the saved definition back into each session folder of
        /// this App Designer. The applied-change marks stay after a save (ExternalChangeStyler); they go when the session closes.
        /// </summary>
        public void OnDefinitionSaved(DefinitionSaved saved)
        {
            if (saved.AppDesigner == null)
            {
                if (CodeAssistSession.AnyOpen)
                    Debug.Log($"CodeAssist: save of '{saved.Caption}' not read back - its App Designer instance isn't known");
                return;
            }

            var sessions = CodeAssistSession.ForProcess(saved.AppDesigner.ProcessId);
            if (sessions.Count == 0)
            {
                if (CodeAssistSession.AnyOpen)
                    Debug.Log($"CodeAssist: save in App Designer {saved.AppDesigner.ProcessId} not read back - " +
                              $"no session is bound to that instance ({CodeAssistSession.Describe()})");
                return;
            }

            bool peopleCode = saved.Editor.Type == EditorType.PeopleCode;
            if (peopleCode) Debug.Log($"CodeAssist: reading back save of '{saved.Caption}' into {sessions.Count} session(s)");
            string caption = saved.Caption;
            foreach (var session in sessions)
            {
                Task.Run(async () =>
                {
                    try
                    {
                        if (peopleCode) await SaveResync.OnSavedAsync(session, caption);
                        else await SaveResync.OnDefinitionSavedAsync(session, caption);
                    }
                    catch (Exception ex) { Debug.LogException(ex, "CodeAssist: reading back a save failed"); }
                });
            }
        }

        /// <summary>Code assist sessions of that App Designer have nothing to apply changes into any more.</summary>
        public void OnAppDesignerExited(uint processId)
        {
            foreach (var session in CodeAssistSession.ForProcess(processId))
                session.Window?.Close();
        }
    }
}
